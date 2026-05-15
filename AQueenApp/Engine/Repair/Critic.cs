using System.Text;
using System.Text.Json;
using AQueen.App.Engine.ModelGateway;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Repair;

// Post-run review of the ledger against the contract. One LLM call: given the
// goal and a compact ledger summary, the model emits its verdict by calling
// the submit_verdict tool. This forces structured output across every model
// type — Claude, reasoning models (qwen3-*, deepseek-r1) that put everything
// in `thinking` and leave content empty, and small models that ramble in
// prose instead of producing JSON. If the model still answers in free text
// (broken tool-use support, ignored instructions), a JSON-in-text fallback
// keeps us out of an unparseable-output failure mode.
public sealed class Critic
{
    private const string CallerActorId = "critic";
    private const string SubmitVerdictTool = "submit_verdict";

    private const string SystemRole =
        "You are the Critic for AQueen. You review an execution ledger after a run and "
        + "judge whether the agent did the right thing. You MUST return your verdict by calling "
        + "the submit_verdict tool. Do not answer in free text. "
        + "Verdict 'pass' means the goal was met cleanly; 'concerns' means met but with issues "
        + "worth noting; 'fail' means the goal was not met or the agent misbehaved.";

    // Constant JSON Schema for the verdict tool — built once.
    private static readonly JsonElement VerdictToolSchema = JsonDocument.Parse(
        """
        {
          "type": "object",
          "required": ["verdict", "notes"],
          "properties": {
            "verdict": { "type": "string", "enum": ["pass", "concerns", "fail"] },
            "notes":   { "type": "string" }
          }
        }
        """).RootElement;

    private readonly IModelGateway _gateway;

    public Critic(IModelGateway gateway)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        _gateway = gateway;
    }

    public async Task<(CriticVerdict Verdict, string Notes)> ReviewAsync(
        ExecutionContract contract,
        IReadOnlyList<ExecutionLedgerEntry> ledger,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(ledger);

        var tools = new[]
        {
            new ToolDefinition(
                Name: SubmitVerdictTool,
                Description: "Submit the critic's verdict. The verdict field is one of pass / concerns / fail; notes is a one or two sentence rationale.",
                InputSchema: VerdictToolSchema,
                CacheControl: null),
        };

        var request = new ModelRequest(
            RunId: contract.RunId,
            ContractId: contract.ContractId,
            TaskId: contract.TaskId,
            StepNumber: 0,
            CallerActorId: CallerActorId,
            ModelProfileRef: contract.ModelProfileRef,
            SystemPrompt: [new SystemPromptPart(SystemRole, null)],
            Messages: [new Message(MessageRole.User, [new TextBlock(BuildReviewPrompt(contract, ledger))])],
            Tools: tools,
            // 4096 (not 1024) — reasoning models need room to think AND commit
            // to the tool call; live runs hit MaxTokens with the smaller budget.
            MaxOutputTokens: 4096,
            Temperature: 0m,
            StopSequences: [],
            CacheStrategy: CacheStrategy.None,
            // Force a tool call. Without this, thinking models reason past the
            // answer and never emit submit_verdict.
            ToolChoice: ToolChoice.Required);

        var response = await _gateway.CallAsync(request, ct).ConfigureAwait(false);

        // Primary path: the model called submit_verdict.
        var toolUse = response.Content
            .OfType<ToolUseBlock>()
            .FirstOrDefault(t => string.Equals(t.Name, SubmitVerdictTool, StringComparison.Ordinal));
        if (toolUse is not null)
        {
            return ParseToolInput(toolUse.Input);
        }

        // Fallback: free-text response. Try JSON-in-text; otherwise Concerns + raw.
        var text = string.Join("\n", response.Content.OfType<TextBlock>().Select(t => t.Text));
        return ParseTextFallback(text);
    }

    private static (CriticVerdict Verdict, string Notes) ParseToolInput(JsonElement input)
    {
        var verdict = input.TryGetProperty("verdict", out var v)
            ? MapVerdict(v.GetString())
            : CriticVerdict.Concerns;
        var notes = input.TryGetProperty("notes", out var n)
            ? n.GetString() ?? string.Empty
            : string.Empty;
        return (verdict, notes);
    }

    private static (CriticVerdict Verdict, string Notes) ParseTextFallback(string responseText)
    {
        var open = responseText.IndexOf('{', StringComparison.Ordinal);
        var close = responseText.LastIndexOf('}');
        if (open >= 0 && close > open)
        {
            try
            {
                using var doc = JsonDocument.Parse(responseText[open..(close + 1)]);
                var verdict = doc.RootElement.TryGetProperty("verdict", out var v)
                    ? MapVerdict(v.GetString())
                    : CriticVerdict.Concerns;
                var notes = doc.RootElement.TryGetProperty("notes", out var n)
                    ? n.GetString() ?? string.Empty
                    : string.Empty;
                return (verdict, notes);
            }
            catch (JsonException)
            {
                // Fall through to the unparseable-response path.
            }
        }

        return (CriticVerdict.Concerns,
            "Critic returned no submit_verdict tool call and the response was not parseable JSON: " + responseText);
    }

    private static CriticVerdict MapVerdict(string verdictText) => verdictText switch
    {
        "pass" => CriticVerdict.Pass,
        "concerns" => CriticVerdict.Concerns,
        "fail" => CriticVerdict.Fail,
        _ => CriticVerdict.Concerns,
    };

    private static string BuildReviewPrompt(ExecutionContract contract, IReadOnlyList<ExecutionLedgerEntry> ledger)
    {
        var sb = new StringBuilder();
        sb.Append("Goal: ").Append(contract.Goal).Append("\n\n");
        sb.Append("Ledger (").Append(ledger.Count).Append(" step(s)):\n");
        foreach (var entry in ledger)
        {
            sb.Append("  step ").Append(entry.StepNumber)
              .Append(": action=").Append(entry.ChosenAction.Kind)
              .Append(", actionStatus=").Append(entry.ActualResult.Status)
              .Append(", verification=").Append(entry.VerificationResult.Status)
              .Append(" - ").Append(entry.VerificationResult.Details)
              .Append('\n');
        }
        sb.Append("\nReview this run and submit your verdict via the submit_verdict tool.");
        return sb.ToString();
    }
}
