using AQueen.Types.Enums;

namespace AQueen.Types.Contracts;

// Load-time invariants on ExecutionContract that go beyond what the JSON
// schema can express. Phase 1 of ADR-0010 enforces the sandbox-leak rule
// for ReferenceTestsCheck: the Source path MUST resolve outside the
// contract's EnvironmentSpec.WorkingDir, otherwise the agent could
// enumerate the hidden test set via list_files and short-circuit the
// reference-test truth source.
//
// Validator returns a list of violations rather than throwing; callers
// decide whether to fail-fast or collect.
public static class ContractValidator
{
    public static IReadOnlyList<string> Validate(
        ExecutionContract contract,
        IReadOnlyDictionary<ActionKind, ActionCapability> capabilities)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(capabilities);

        var violations = new List<string>();
        var workingDir = contract.Environment?.WorkingDir;

        foreach (var rule in contract.VerificationRules)
        {
            if (rule.Check is ReferenceTestsCheck rt)
            {
                ValidateReferenceTests(rt.Source, workingDir, $"verificationRules[{rule.Id}]", violations);
            }
        }

        foreach (var crit in contract.SuccessCriteria)
        {
            if (crit.Check is ReferenceTestsCheck rt)
            {
                ValidateReferenceTests(rt.Source, workingDir, $"successCriteria[{crit.Id}]", violations);
            }
        }

        // Spec-smell gate, mirroring tools/contract/validate_contract.py:47-54
        // (the canonical reference validator) and MAST FM-1.x (false-completion
        // failure mode): a contract that declares success criteria but makes
        // NONE of them machine-checkable can never be mechanically verified, so
        // a "success" is unfalsifiable. Block execution. Machine-checkable =
        // ExitCodeCheck / FileUnchangedCheck / ExistingFilesUnchangedCheck / ProductionChangedCheck / ReferenceTestsCheck; DomainCheck
        // (and any unrecognized CheckSpec) is not. Empty SuccessCriteria does
        // NOT trigger this (matches the reference rule `if crits and not machine`).
        var fullHasMachineCheckable = contract.SuccessCriteria.Any(c =>
            c.Check is ExitCodeCheck or FileUnchangedCheck or ExistingFilesUnchangedCheck or ProductionChangedCheck or ReferenceTestsCheck);
        if (contract.SuccessCriteria.Count > 0 && !fullHasMachineCheckable)
        {
            violations.Add(
                "successCriteria: no criterion is machine-checkable "
                + "(all are domainCheck/unrecognized) — spec-smell, execution blocked");
        }

        // AB#749 producer-visible-target gate: holdout criteria are withheld from
        // the producer (anti reward-hacking), so a contract whose ONLY machine-
        // checkable criteria are holdout leaves the producer nothing falsifiable to
        // work toward. Require at least one PRODUCER-VISIBLE machine-checkable
        // criterion. Complements (does not duplicate) the full-set spec-smell rule
        // above: only fires when the full set HAS a machine-checkable criterion but
        // all such criteria are holdout — the case the spec-smell rule cannot see.
        var visibleHasMachineCheckable = contract.ProducerVisibleCriteria().Any(c =>
            c.Check is ExitCodeCheck or FileUnchangedCheck or ExistingFilesUnchangedCheck or ProductionChangedCheck or ReferenceTestsCheck);
        if (fullHasMachineCheckable && !visibleHasMachineCheckable)
        {
            violations.Add(
                "successCriteria: no PRODUCER-VISIBLE criterion is machine-checkable "
                + "(all machine-checkable criteria are holdout) — the producer has nothing "
                + "falsifiable to work toward, execution blocked");
        }

        if (contract.RepetitionsK < 4)
        {
            violations.Add($"repetitionsK must be >= 4 (was {contract.RepetitionsK})");
        }

        if (contract.ProgressGuard is { } guard && guard.NoProgressLimit < 1)
        {
            violations.Add($"progressGuard.noProgressLimit must be >= 1 (was {guard.NoProgressLimit})");
        }

        if (contract.RiskClass == RiskClass.Blocked)
        {
            violations.Add("riskClass is 'blocked' — a blocked-risk contract must not execute, execution blocked");
        }

        if (RuleOfTwo.IsViolated(contract, capabilities, out var ruleOfTwo))
        {
            violations.Add($"rule of two: {ruleOfTwo}, execution blocked");
        }

        if (string.IsNullOrWhiteSpace(contract.SchemaVersion))
        {
            violations.Add("schemaVersion must be non-empty");
        }

        return violations;
    }

    private static void ValidateReferenceTests(string? source, string? workingDir, string locator, List<string> violations)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            violations.Add($"{locator}: referenceTests.source is empty");
            return;
        }
        if (string.IsNullOrWhiteSpace(workingDir))
        {
            violations.Add($"{locator}: cannot validate referenceTests.source — contract has no environment.workingDir");
            return;
        }
        if (IsPathInside(source, workingDir))
        {
            violations.Add($"{locator}: referenceTests.source ('{source}') must be OUTSIDE environment.workingDir ('{workingDir}') — sandbox-leak invariant per ADR-0010");
        }
    }

    // Canonical .NET path-containment test: canonicalize both, append a
    // separator so `/tmp/working` doesn't match `/tmp/working-test`,
    // case-insensitive compare (Windows is case-insensitive; on case-
    // sensitive filesystems the OrdinalIgnoreCase is a superset of Ordinal).
    public static bool IsPathInside(string candidate, string baseDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidate);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDir);

        var fullBase = Path.GetFullPath(baseDir);
        var fullCandidate = Path.GetFullPath(candidate);
        var sep = Path.DirectorySeparatorChar.ToString();
        if (!fullBase.EndsWith(sep, StringComparison.Ordinal))
        {
            fullBase += sep;
        }
        if (!fullCandidate.EndsWith(sep, StringComparison.Ordinal))
        {
            fullCandidate += sep;
        }
        return fullCandidate.StartsWith(fullBase, StringComparison.OrdinalIgnoreCase);
    }
}
