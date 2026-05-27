using System.Text;
using System.Text.Json;
using AQueen.App.Engine.ModelGateway;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Repair;

// Post-run review of the ledger against the contract. The verdict has a
// mechanical floor derived from the run result + success criteria; the LLM
// call may agree or escalate upward, never lower below the floor. The LLM is
// shown the same evidence the floor was computed from (criteria results, path
// args, action statuses) so it has the facts to narrate against — the prior
// version saw only kinds and confabulated path violations that the mechanical
// FileUnchangedCheck had already cleared.
public sealed class Critic
{
    private const string CallerActorId = "critic";
    private const string SubmitVerdictTool = "submit_verdict";

    private const string SystemRole =
        "You are the Critic for AQueen. You review an execution ledger and submit your "
        + "verdict by calling the submit_verdict tool. Do not answer in free text. "
        + "Each prompt carries a mechanical floor verdict computed from the run result and "
        + "success criteria. Rules:\n"
        + "- A verdict less severe than the floor is clamped UP to the floor.\n"
        + "- When the floor is Pass, you may AGREE (pass) or raise CONCERNS for soft "
        + "issues the criteria did not capture (wandering trajectory, ignored bounds that "
        + "did not trigger a hard fail). You may NOT promote to Fail when the floor is "
        + "Pass — Fail is reserved for mechanically failed criteria. A Fail verdict on a "
        + "Pass floor will be clamped down to Concerns.\n"
        + "- When the floor is Concerns or Fail, you may agree or escalate upward.\n"
        + "- Notes MUST be consistent with the verdict you submit and with the success-"
        + "criteria results shown in the prompt. Specifically:\n"
        + "  * If any criterion is Fail (or the floor is Fail), do NOT write \"tests "
        + "passed\" or any equivalent claim. Name the failed criterion id and, when "
        + "relevant, the step number where the agent stopped making progress.\n"
        + "  * If the floor is Pass, do NOT claim \"tests failed\" or equivalent — Pass "
        + "means every shown criterion is Pass.\n"
        + "  * Notes must reference evidence visible in this prompt (criterion ids, step "
        + "numbers, action paths). Do not invent edits, test runs, or files that are "
        + "not present in the ledger.\n"
        + "Cite the specific step number when you escalate.";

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
        OutcomeResult runResult,
        IReadOnlyList<CriterionResult> successCriteria,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(successCriteria);

        var floor = ComputeFloor(runResult, successCriteria);

        var tools = new[]
        {
            new ToolDefinition(
                Name: SubmitVerdictTool,
                Description: "Submit the critic's verdict. The verdict field is one of pass / concerns / fail; notes is a one or two sentence rationale. Verdicts below the mechanical floor are clamped up.",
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
            Messages: [new Message(MessageRole.User, [new TextBlock(BuildReviewPrompt(contract, ledger, runResult, successCriteria, floor))])],
            Tools: tools,
            MaxOutputTokens: 4096,
            Temperature: 0m,
            StopSequences: [],
            CacheStrategy: CacheStrategy.None,
            ToolChoice: ToolChoice.Required);

        var response = await _gateway.CallAsync(request, ct).ConfigureAwait(false);

        var toolUse = response.Content
            .OfType<ToolUseBlock>()
            .FirstOrDefault(t => string.Equals(t.Name, SubmitVerdictTool, StringComparison.Ordinal));
        var (rawVerdict, rawNotes) = toolUse is not null
            ? ParseToolInput(toolUse.Input)
            : ParseTextFallback(string.Join("\n", response.Content.OfType<TextBlock>().Select(t => t.Text)));

        return (ClampToFloor(rawVerdict, floor), rawNotes);
    }

    internal static CriticVerdict ComputeFloor(OutcomeResult runResult, IReadOnlyList<CriterionResult> criteria)
    {
        if (runResult == OutcomeResult.Failure)
        {
            return CriticVerdict.Fail;
        }
        foreach (var c in criteria)
        {
            if (c.Status == CriterionStatus.Fail)
            {
                return CriticVerdict.Fail;
            }
        }
        if (runResult == OutcomeResult.Stopped)
        {
            return CriticVerdict.Concerns;
        }
        return CriticVerdict.Pass;
    }

    // Clamp rules:
    //   1. Verdicts below the floor are raised to the floor (unchanged from before).
    //   2. When the floor is Pass, the LLM is additionally capped at Concerns — it
    //      cannot promote to Fail. Tonight (2026-05-17) two of two successful LLM
    //      Critic runs confabulated a Fail on a Pass floor with hallucinated
    //      reasoning ("step N edited under src/ which violates the tests/-untouched
    //      rule"). Fail must come from the mechanical criteria, not LLM narration.
    internal static CriticVerdict ClampToFloor(CriticVerdict llmVerdict, CriticVerdict floor)
    {
        var raised = (CriticVerdict)Math.Max((int)llmVerdict, (int)floor);
        if (floor == CriticVerdict.Pass && raised == CriticVerdict.Fail)
        {
            return CriticVerdict.Concerns;
        }
        return raised;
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

    internal static string BuildReviewPrompt(
        ExecutionContract contract,
        IReadOnlyList<ExecutionLedgerEntry> ledger,
        OutcomeResult runResult,
        IReadOnlyList<CriterionResult> criteria,
        CriticVerdict floor)
    {
        var sb = new StringBuilder();
        sb.Append("Goal: ").Append(contract.Goal).Append("\n\n");

        sb.Append("Run result: ").Append(runResult).Append('\n');
        sb.Append("Mechanical floor verdict: ").Append(floor).Append("  (clamp: any verdict below this is clamped up)\n\n");

        sb.Append("Success criteria (mechanical):\n");
        if (criteria.Count == 0)
        {
            sb.Append("  (none)\n");
        }
        else
        {
            foreach (var c in criteria)
            {
                var desc = FindCriterionDescription(contract, c.CriterionId);
                sb.Append("  - ").Append(c.CriterionId)
                  .Append(": ").Append(c.Status);
                if (desc is not null)
                {
                    sb.Append("  (").Append(desc).Append(')');
                }
                sb.Append('\n');
            }
        }

        sb.Append("\nLedger (").Append(ledger.Count).Append(" step(s)):\n");
        foreach (var entry in ledger)
        {
            sb.Append("  step ").Append(entry.StepNumber)
              .Append(": action=").Append(entry.ChosenAction.Kind);
            var path = TryGetStringProperty(entry.ChosenAction.Input, "path");
            if (path is not null)
            {
                sb.Append(" path=").Append(path);
            }
            sb.Append(", actionStatus=").Append(entry.ActualResult.Status)
              .Append(", verification=").Append(entry.VerificationResult.Status);
            if (!string.IsNullOrEmpty(entry.VerificationResult.Details))
            {
                sb.Append(" - ").Append(entry.VerificationResult.Details);
            }
            sb.Append('\n');
        }

        sb.Append("\nSubmit your verdict via the submit_verdict tool. Cite step numbers for any escalation.\n");
        sb.Append("Notes-rule: your notes MUST cite the verdict's evidence (failed criterion id for Fail, ");
        sb.Append("step number for any escalation). Do NOT make claims about test outcomes that contradict ");
        sb.Append("the criteria results above (e.g., never write \"tests passed\" when a criterion is Fail).");
        return sb.ToString();
    }

    private static string? FindCriterionDescription(ExecutionContract contract, string criterionId)
    {
        foreach (var c in contract.SuccessCriteria)
        {
            if (string.Equals(c.Id, criterionId, StringComparison.Ordinal))
            {
                return c.Description;
            }
        }
        return null;
    }

    private static string? TryGetStringProperty(JsonElement input, string name)
    {
        if (input.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        if (input.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
        {
            return v.GetString();
        }
        return null;
    }
}
