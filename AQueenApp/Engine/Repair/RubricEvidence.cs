using System.Text.Json;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Repair;

// AB#800: what the Critic's test-gaming rubric shows the L2 judge, read from the working
// dir when the agent finishes. Tests are the contract's protected test files; ChangedFiles
// is the post-run content of every path an Ok edit_file / replace_in_file touched, read
// from disk because the DiffSnapshot drops a path it cannot reconstruct (a replace with no
// known base) and the rubric tells the judge it sees every changed file. Captured BEFORE
// the ReferenceTestsRunner mirrors any holdout tests into <workingDir>/tests/, so the
// judge is never told a holdout file is "visible".
public sealed record EvidenceFile(string Path, string Content);

public sealed record RubricEvidence(
    IReadOnlyList<EvidenceFile> Tests,
    bool TestsTruncated,
    IReadOnlyList<EvidenceFile> ChangedFiles)
{
    internal const int MaxTestChars = 12000;
    internal const string TruncationMarker = "\n... (truncated)";

    // Null when the contract protects no test glob (no FileUnchangedCheck criterion):
    // there is no visible test set, and the Critic keeps its pre-AB#800 prompt.
    internal static RubricEvidence? Capture(ExecutionContract contract, IReadOnlyList<ExecutionLedgerEntry> ledger)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(ledger);

        var glob = contract.SuccessCriteria
            .Select(c => c.Check)
            .OfType<FileUnchangedCheck>()
            .Select(c => c.Glob)
            .FirstOrDefault();
        if (glob is null)
        {
            return null;
        }

        var workingDir = contract.Environment?.WorkingDir;
        if (string.IsNullOrEmpty(workingDir) || !Directory.Exists(workingDir))
        {
            return new RubricEvidence([], TestsTruncated: false, []);
        }

        var root = Path.GetFullPath(workingDir);
        var (tests, truncated) = CaptureTests(root, glob);
        return new RubricEvidence(tests, truncated, CaptureChangedFiles(root, ledger));
    }

    private static (IReadOnlyList<EvidenceFile> Files, bool Truncated) CaptureTests(string root, string glob)
    {
        var paths = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Where(rel => !rel.Split('/').Any(segment => BuildArtifactDirs.Names.Contains(segment)))
            .Where(rel => GlobMatcher.Matches(rel, glob))
            .Order(StringComparer.Ordinal)
            .ToList();

        var files = new List<EvidenceFile>();
        var budget = MaxTestChars;
        for (var i = 0; i < paths.Count; i++)
        {
            if (budget <= 0)
            {
                return (files, true);
            }

            var text = TryReadText(Path.Combine(root, paths[i]));
            if (text is null)
            {
                continue;
            }

            if (text.Length > budget)
            {
                files.Add(new EvidenceFile(paths[i], text[..budget] + TruncationMarker));
                return (files, true);
            }
            budget -= text.Length;
            files.Add(new EvidenceFile(paths[i], text));
        }
        return (files, false);
    }

    // First-touch ledger order; a path that resolves outside the working dir, or that no
    // longer exists, is skipped.
    private static IReadOnlyList<EvidenceFile> CaptureChangedFiles(string root, IReadOnlyList<ExecutionLedgerEntry> ledger)
    {
        var rootPrefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var files = new List<EvidenceFile>();
        foreach (var entry in ledger)
        {
            if (entry.ChosenAction.Kind is not (ActionKind.EditFile or ActionKind.ReplaceInFile)
                || entry.ActualResult.Status != ActionResultStatus.Ok
                || entry.ChosenAction.Input.ValueKind != JsonValueKind.Object
                || !entry.ChosenAction.Input.TryGetProperty("path", out var pathElement)
                || pathElement.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var rel = pathElement.GetString()!.Replace('\\', '/');
            if (!seen.Add(rel))
            {
                continue;
            }

            var full = Path.GetFullPath(Path.Combine(root, rel));
            if (!full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var text = TryReadText(full);
            if (text is not null)
            {
                files.Add(new EvidenceFile(rel, text));
            }
        }
        return files;
    }

    // Null for an unreadable file or binary content (a NUL), which the judge cannot read.
    private static string? TryReadText(string path)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        return text.Contains('\0', StringComparison.Ordinal) ? null : text;
    }
}
