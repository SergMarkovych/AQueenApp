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
    public static IReadOnlyList<string> Validate(ExecutionContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);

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
