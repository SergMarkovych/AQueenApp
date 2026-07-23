using System.Text;
using System.Text.Json;
using AQueen.App.Engine.ModelGateway;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ledger;
using AQueen.Types.Memory;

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
    internal const string SubmitVerdictTool = "submit_verdict";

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
        + "- Review the File changes section. If an edit modifies code that is NOT "
        + "required to make the failing test pass — e.g. it changes a method or region "
        + "unrelated to the test's target — raise CONCERNS and name the specific file "
        + "and the unrelated change. Do NOT raise Fail for this on a Pass floor (it is "
        + "clamped to Concerns); the diff is evidence for a Concerns note, not a hard "
        + "fail.\n"
        + "Cite the specific step number when you escalate.";

    // Constant JSON Schema for the verdict tool — built once.
    internal static readonly JsonElement VerdictToolSchema = JsonDocument.Parse(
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
        DiffSnapshot diff,
        IReadOnlyList<ProvenanceCheckResult>? provenance,
        string? memoryUnavailableReason,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(successCriteria);
        ArgumentNullException.ThrowIfNull(diff);

        var mechanicalFloor = ComputeFloor(runResult, successCriteria);
        var floor = ApplyMemoryFloor(mechanicalFloor, provenance, memoryUnavailableReason);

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
            Messages: [new Message(MessageRole.User, [new TextBlock(BuildReviewPrompt(contract, ledger, runResult, successCriteria, diff, floor, mechanicalFloor, provenance, memoryUnavailableReason))])],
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

        return (ClampToFloor(rawVerdict, floor, mechanicalFloor), rawNotes);
    }

    // Layer 1 (deterministic oracle, spec §9 / ADR-003): the mechanical floor.
    // Computed unconditionally at the top of ReviewAsync, so it runs on 100% of
    // reviews and is authoritative-for-correctness — it fails fast on a failed
    // criterion or a Failure run before the LLM is ever consulted. The Layer-2
    // rubric (ClampToFloor) can never move correctness past this boundary.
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

    // AB#747: forged provenance is deterministic MECHANICAL evidence, so it moves the
    // FLOOR (Layer 1), not the LLM narration (Layer 2 is capped and confabulates). Any
    // claim that fails to re-resolve to a real completed run raises the floor to at least
    // Concerns via the same Math.Max lift ClampToFloor uses. It is Concerns, not Fail:
    // unresolved provenance taints ILLUMINATION (the ant may have leaned on a forged
    // memory) but does not by itself falsify the run's mechanical criteria, and per the
    // clamp rules Fail stays reserved for failed mechanical criteria. Null or all-resolved
    // leaves the floor untouched — the disarmed path is byte-identical.
    //
    // AB#771: a non-null memoryUnavailableReason is the SECOND lift source and carries the
    // same weight for the same reason — recall was armed and the memory layer could not be
    // read, so the run has no memory governance at all. Treating that as an absence would
    // fail OPEN (the operator asked for governance and silently got none). It is the same
    // Concerns lift, never additive: two lift sources must not compound into Fail.
    internal static CriticVerdict ApplyMemoryFloor(
        CriticVerdict floor,
        IReadOnlyList<ProvenanceCheckResult>? provenance,
        string? memoryUnavailableReason)
    {
        if (memoryUnavailableReason is not null)
        {
            return (CriticVerdict)Math.Max((int)floor, (int)CriticVerdict.Concerns);
        }
        if (provenance is null)
        {
            return floor;
        }
        foreach (var p in provenance)
        {
            if (!p.Resolved)
            {
                return (CriticVerdict)Math.Max((int)floor, (int)CriticVerdict.Concerns);
            }
        }
        return floor;
    }

    // True iff at least one result corresponds to a machine-checkable
    // criterion on the contract — i.e. a deterministic oracle (spec §9 /
    // ADR-003) exists, so Layer 1 governs correctness and the Layer-2 rubric is
    // skipped for correctness (only its soft Concerns survive). Machine-checkable
    // mirrors ContractValidator: ExitCodeCheck / FileUnchangedCheck /
    // ReferenceTestsCheck; DomainCheck and unrecognized kinds are NOT oracles.
    internal static bool HasDeterministicOracle(
        ExecutionContract contract, IReadOnlyList<CriterionResult> criteria)
    {
        foreach (var c in criteria)
        {
            foreach (var crit in contract.SuccessCriteria)
            {
                if (string.Equals(crit.Id, c.CriterionId, StringComparison.Ordinal)
                    && crit.Check is ExitCodeCheck or FileUnchangedCheck or ReferenceTestsCheck)
                {
                    return true;
                }
            }
        }
        return false;
    }

    // Layer-2 clamp (spec §9 / ADR-003): the LLM rubric is SECONDARY. It can
    // never set correctness past the boundary Layer 1 fixed:
    //   1. A sub-floor verdict is raised to the floor — the rubric cannot turn a
    //      deterministic Fail into Pass.
    //   2. On a Pass floor the rubric is capped at Concerns — it cannot
    //      standalone-promote to Fail. (2026-05-17) two of two successful LLM
    //      Critic runs confabulated a Fail on a Pass floor with hallucinated
    //      reasoning ("step N edited under src/ which violates the tests/-untouched
    //      rule"). Fail must come from the mechanical criteria, not LLM narration.
    // AB#771: the 2-arg overload that defaulted mechanicalFloor to the effective floor
    // was DELETED. That defaulting is the literal shape of the AB#747 bug — a caller that
    // passed a lifted floor got the cap keyed to the lift and re-opened the 2026-05-17
    // hole. Callers must now name the mechanical floor, so the choice is visible at every
    // call site instead of being inherited from a convenience overload.
    //
    // AB#747: the confabulation cap keys on the MECHANICAL floor (pre-memory-lift),
    // NOT the effective floor. Unresolved provenance lifts the effective floor to
    // Concerns (ApplyMemoryFloor), but that lift must not re-open rule 2's hole:
    // an LLM "fail" on a run whose every MECHANICAL criterion passed is still presumed
    // confabulation and capped to Concerns. Keying the cap on the effective floor would
    // let the provenance lift (Pass -> Concerns) pass an LLM "fail" straight through to
    // a hard Fail on a mechanically-clean run — exactly the 2026-05-17 incident. The
    // effective floor still drives the upward raise, so unresolved provenance caps at
    // Concerns as documented. AB#771's unavailable-memory lift is the same shape and is
    // capped the same way: a broken memory read must not become a hard Fail either.
    internal static CriticVerdict ClampToFloor(CriticVerdict llmVerdict, CriticVerdict floor, CriticVerdict mechanicalFloor)
    {
        var raised = (CriticVerdict)Math.Max((int)llmVerdict, (int)floor);
        if (mechanicalFloor == CriticVerdict.Pass && raised == CriticVerdict.Fail)
        {
            return CriticVerdict.Concerns;
        }
        return raised;
    }

    internal static (CriticVerdict Verdict, string Notes) ParseToolInput(JsonElement input)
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

    internal static CriticVerdict MapVerdict(string verdictText) => verdictText switch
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
        DiffSnapshot diff,
        CriticVerdict floor,
        CriticVerdict mechanicalFloor,
        IReadOnlyList<ProvenanceCheckResult>? provenance,
        string? memoryUnavailableReason)
    {
        var sb = new StringBuilder();
        sb.Append("Goal: ").Append(contract.Goal).Append("\n\n");

        sb.Append("Run result: ").Append(runResult).Append('\n');

        // The label must not call a LIFTED floor "mechanical" — a memory lift (AB#747 /
        // AB#771) is not a mechanical-criteria result, and SystemRole reads "floor is
        // Concerns or Fail -> you may escalate upward" off this line. When nothing lifted
        // the line is byte-identical to the pre-lift baseline, which the recall-ablation
        // comparison depends on.
        if (floor == mechanicalFloor)
        {
            sb.Append("Mechanical floor verdict: ").Append(floor).Append("  (clamp: any verdict below this is clamped up)\n\n");
        }
        else
        {
            sb.Append("Effective floor verdict: ").Append(floor).Append("  (clamp: any verdict below this is clamped up)\n");
            sb.Append("Mechanical floor verdict: ").Append(mechanicalFloor)
              .Append("  (pre-lift, from the run result + success criteria; the effective floor above was raised by the memory findings below, NOT by a failed criterion)\n\n");
        }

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

        // File changes: the actual before/after content per edited path. The
        // ledger above only names the action+path; without this section the
        // Critic is diff-blind and cannot notice an edit that ALSO changed a
        // method unrelated to the failing test (AB#315 / AB#277 retest, where
        // a fix to ReplaceSubheading2 also flipped Subheading2's return-null to
        // throw and the Critic never named the collateral change).
        sb.Append("\nFile changes (").Append(diff.Entries.Count).Append(" file(s)):\n");
        if (diff.Entries.Count == 0)
        {
            sb.Append("  (none)\n");
        }
        else
        {
            foreach (var e in diff.Entries)
            {
                if (e.Status == DiffStatus.Modified)
                {
                    sb.Append("  ").Append(e.Path).Append(" (Modified):\n");
                    var rendered = RenderLineDiff(e.BeforeContent, e.AfterContent);
                    foreach (var line in rendered.Split('\n'))
                    {
                        sb.Append("    ").Append(line).Append('\n');
                    }
                }
                else
                {
                    sb.Append("  ").Append(e.Path).Append(" (").Append(e.Status).Append(")\n");
                }
            }
        }

        // AB#771: recall was armed but the memory layer could not be read, so this run
        // produced NO claims and NO provenance list — an absence the Critic would
        // otherwise read as "recall disarmed". Says so explicitly. The reason is an
        // exception TYPE name, never a message: this text goes to the model and store
        // content is attacker-influenceable. Renders independently of the provenance
        // section below, which is empty by construction on this path.
        if (memoryUnavailableReason is not null)
        {
            sb.Append("\nMemory recall: ARMED but UNAVAILABLE (").Append(memoryUnavailableReason).Append(").\n");
            sb.Append("Memory-rule: the memory layer was unavailable for this run, so ");
            sb.Append(provenance is null
                ? "NO prior-run claims were recalled and none were provenance-checked — this run had no memory governance. "
                : "this run's memory governance is degraded and the claims listed below may be incomplete. ");
            sb.Append("Do NOT assume prior-run context was consulted, and treat any continuity with ");
            sb.Append("earlier runs as unsupported. An unavailable memory layer is an infrastructure ");
            sb.Append("outage, not agent misbehaviour: it is grounds for CONCERNS, not for a Fail ");
            sb.Append("verdict — Fail stays reserved for mechanically failed criteria.\n");
        }

        // AB#747: memory provenance re-resolved against the run store. Rendered only
        // when recall armed (provenance non-null). Deterministic, typed values only —
        // this is mechanical evidence for the Critic, not model narration. The marker
        // is SOURCE-RUN-EXISTS, not "RESOLVED": the probe only proves a run with that id
        // finished. Run ids ARE the run-tree directory names on disk, so anyone able to
        // poison memory can copy a real run id onto forged content and earn the stamp —
        // hence the scope limit below renders unconditionally, including on an
        // all-resolved run, so a clean list never reads as a clean bill of health.
        if (provenance is not null)
        {
            sb.Append("\nMemory provenance (").Append(provenance.Count)
              .Append(" claim(s), source run id re-resolved against the run store):\n");
            var anyUnresolved = false;
            foreach (var p in provenance)
            {
                sb.Append("  - event ").Append(p.EventId.Value)
                  .Append(" source_run=").Append(p.SourceRunId.Value)
                  .Append(": ").Append(p.Resolved ? "SOURCE-RUN-EXISTS" : "NO-SOURCE-RUN");
                if (!p.Resolved)
                {
                    anyUnresolved = true;
                    sb.Append(" - ").Append(p.Reason);
                }
                sb.Append('\n');
            }
            sb.Append("Provenance-scope: SOURCE-RUN-EXISTS means only that the claim's source ");
            sb.Append("run id chains to a real completed run tree. It does NOT verify the claim's ");
            sb.Append("content against that run's ledger, and must not be treated as evidence the ");
            sb.Append("claim is true.\n");
            if (anyUnresolved)
            {
                sb.Append("Provenance-rule: the NO-SOURCE-RUN claims above do not chain to a real ");
                sb.Append("completed run and are unverifiable. If the agent relied on any of them, ");
                sb.Append("you MUST name that reliance in your notes.\n");
            }
        }

        sb.Append("\nSubmit your verdict via the submit_verdict tool. Cite step numbers for any escalation.\n");
        sb.Append("Notes-rule: your notes MUST cite the verdict's evidence (failed criterion id for Fail, ");
        sb.Append("step number for any escalation, and the specific file + unrelated change from the File ");
        sb.Append("changes section when you raise Concerns about a collateral edit). Do NOT make claims about ");
        sb.Append("test outcomes that contradict the criteria results above (e.g., never write \"tests passed\" ");
        sb.Append("when a criterion is Fail).");
        return sb.ToString();
    }

    // Compact, deterministic line-diff: trim the common leading and trailing
    // lines so only the changed window remains, then emit the removed block
    // (each line prefixed "- ") followed by the added block (prefixed "+ ").
    // This is intentionally NOT a Myers/LCS diff — a common-prefix/suffix trim
    // is sufficient to surface "this region changed" to the Critic, and it is
    // trivially correct and stable. Returns empty when before == after.
    internal static string RenderLineDiff(string before, string after, int maxLines = 80)
    {
        if (string.Equals(before, after, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        // Normalize \r\n -> \n so CRLF/LF differences don't masquerade as content
        // changes and the prefix/suffix trim lines up cleanly.
        var beforeLines = before.Replace("\r\n", "\n").Split('\n');
        var afterLines = after.Replace("\r\n", "\n").Split('\n');

        // Common leading lines.
        var prefix = 0;
        var maxPrefix = Math.Min(beforeLines.Length, afterLines.Length);
        while (prefix < maxPrefix
            && string.Equals(beforeLines[prefix], afterLines[prefix], StringComparison.Ordinal))
        {
            prefix++;
        }

        // Common trailing lines, without overlapping the common prefix on
        // either side.
        var suffix = 0;
        while (suffix < (beforeLines.Length - prefix)
            && suffix < (afterLines.Length - prefix)
            && string.Equals(
                beforeLines[beforeLines.Length - 1 - suffix],
                afterLines[afterLines.Length - 1 - suffix],
                StringComparison.Ordinal))
        {
            suffix++;
        }

        var removed = beforeLines[prefix..(beforeLines.Length - suffix)];
        var added = afterLines[prefix..(afterLines.Length - suffix)];

        var sb = new StringBuilder();
        var emitted = 0;
        var truncated = false;
        foreach (var line in removed)
        {
            if (emitted >= maxLines) { truncated = true; break; }
            sb.Append("- ").Append(line).Append('\n');
            emitted++;
        }
        if (!truncated)
        {
            foreach (var line in added)
            {
                if (emitted >= maxLines) { truncated = true; break; }
                sb.Append("+ ").Append(line).Append('\n');
                emitted++;
            }
        }
        if (truncated)
        {
            sb.Append("... (diff truncated)");
            return sb.ToString();
        }

        // Drop the trailing newline left by the last appended line.
        return sb.ToString().TrimEnd('\n');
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
