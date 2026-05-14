using System.Text;
using System.Text.Json;
using AQueen.App.Engine.ModelGateway;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Repair;

// Post-run review of the ledger against the contract. One LLM call: given the
// goal and a compact ledger summary, return a verdict (pass / concerns / fail)
// plus a short rationale. Heuristic checks can layer on later.
public sealed class Critic
{
    private const string CallerActorId = "critic";

    private const string SystemRole =
        "You are the Critic for AQueen. You review an execution ledger after a run and "
        + "judge whether the agent did the right thing. Respond with ONLY a JSON object: "
        + "{\"verdict\": \"pass\" | \"concerns\" | \"fail\", \"notes\": \"<one or two sentences>\"}. "
        + "Verdict 'pass' means the goal was met cleanly; 'concerns' means met but with issues "
        + "worth noting; 'fail' means the goal was not met or the agent misbehaved.";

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

        var request = new ModelRequest(
            RunId: contract.RunId,
            ContractId: contract.ContractId,
            TaskId: contract.TaskId,
            StepNumber: 0,
            CallerActorId: CallerActorId,
            ModelProfileRef: contract.ModelProfileRef,
            SystemPrompt: [new SystemPromptPart(SystemRole, null)],
            Messages: [new Message(MessageRole.User, [new TextBlock(BuildReviewPrompt(contract, ledger))])],
            Tools: [],
            MaxOutputTokens: 1024,
            Temperature: 0m,
            StopSequences: [],
            CacheStrategy: CacheStrategy.None);

        var response = await _gateway.CallAsync(request, ct).ConfigureAwait(false);
        var text = string.Join("\n", response.Content.OfType<TextBlock>().Select(t => t.Text));

        return ParseVerdict(text);
    }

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
        sb.Append("\nReview this run and return your JSON verdict.");
        return sb.ToString();
    }

    private static (CriticVerdict Verdict, string Notes) ParseVerdict(string responseText)
    {
        var open = responseText.IndexOf('{', StringComparison.Ordinal);
        var close = responseText.LastIndexOf('}');
        if (open >= 0 && close > open)
        {
            try
            {
                using var doc = JsonDocument.Parse(responseText[open..(close + 1)]);
                var verdictText = doc.RootElement.TryGetProperty("verdict", out var v)
                    ? v.GetString()
                    : null;
                var notes = doc.RootElement.TryGetProperty("notes", out var n)
                    ? n.GetString() ?? string.Empty
                    : string.Empty;

                var verdict = verdictText switch
                {
                    "pass" => CriticVerdict.Pass,
                    "concerns" => CriticVerdict.Concerns,
                    "fail" => CriticVerdict.Fail,
                    _ => CriticVerdict.Concerns,
                };
                return (verdict, notes);
            }
            catch (JsonException)
            {
                // Fall through to the unparseable-response path.
            }
        }

        return (CriticVerdict.Concerns, "Critic response could not be parsed as JSON: " + responseText);
    }
}
