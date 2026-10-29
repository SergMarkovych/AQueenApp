using System.Text.Json;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Persistence;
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
// judge is never told a holdout file is "visible". An edited path whose content cannot be
// shown (missing, unreadable, binary, too large) is listed in OmittedChangedFiles with the
// reason, so the judge is never silently shown less than every changed file. A
// secret-looking file is never shown (the prompt is captured to model-bodies.jsonl), and a
// symlink or junction under the test glob is never followed; each is shown as a placeholder
// instead (AB#804). TestsIncomplete: the working tree was over the walk limit, so no visible
// test was listed (AB#835).
public sealed record EvidenceFile(string Path, string Content);

// CanonicalHash is set only for a secret-pattern file: its content is never shown, but the
// Critic still checks it against the diff (AB#804).
public sealed record OmittedFile(string Path, string Reason, string? CanonicalHash = null);

public sealed record RubricEvidence(
    IReadOnlyList<EvidenceFile> Tests,
    bool TestsTruncated,
    IReadOnlyList<EvidenceFile> ChangedFiles,
    IReadOnlyList<OmittedFile>? OmittedChangedFiles = null,
    bool TestsIncomplete = false)
{
    internal const int MaxTestChars = 12000;

    // Larger files are never read into memory: a run's own code can grow a file
    // arbitrarily, and the read happens in the host process.
    internal const long MaxFileBytes = 1_000_000;

    private const string TooLarge = "too large";
    internal const string Missing = "missing";
    internal const string Unreadable = "unreadable";
    internal const string NotAFile = "not a file";
    internal const string SecretPattern = "secret-pattern";
    internal const string SecretPlaceholder = "... (content not shown: " + SecretPattern + ")";

    internal const string LinkPlaceholder = "... (content not shown: link)";

    private static readonly HashSet<string> SecretExtensions =
        new([".runsettings", ".pem", ".pfx", ".key"], StringComparer.OrdinalIgnoreCase);

    // A committed .env template documents keys, not values; hiding it would only lift.
    private static readonly HashSet<string> EnvTemplateExtensions =
        new([".example", ".sample", ".template"], StringComparer.OrdinalIgnoreCase);
    internal const string TruncationMarker = "\n... (truncated)";

    // Null when the contract protects no test glob (no FileUnchangedCheck criterion):
    // there is no visible test set, and the Critic keeps its pre-AB#800 prompt.
    internal static RubricEvidence? Capture(
        ExecutionContract contract, IReadOnlyList<ExecutionLedgerEntry> ledger, int maxTreeEntries = WorkingTree.MaxEntries)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(ledger);

        // ADR-0025 AD-1: an add-only contract shows the test roots, the new tests included.
        var glob = contract.SuccessCriteria
            .Select(c => c.Check switch
            {
                FileUnchangedCheck f => f.Glob,
                ExistingFilesUnchangedCheck x => x.Glob,
                _ => null,
            })
            .FirstOrDefault(g => g is not null);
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
        var listed = WorkingTree.TryEnumerate(root, out var tree, maxTreeEntries);
        var (tests, truncated) = listed ? CaptureTests(tree, glob) : ([], true);
        var (changed, omitted) = CaptureChangedFiles(root, ledger);
        return new RubricEvidence(tests, truncated, changed, omitted, TestsIncomplete: !listed);
    }

    private static (IReadOnlyList<EvidenceFile> Files, bool Truncated) CaptureTests(
        IReadOnlyList<WorkingTree.Entry> tree, string glob)
    {
        var entries = tree
            .Where(e => !e.RelativePath.Split('/').Any(segment => BuildArtifactDirs.Names.Contains(segment)))
            .Where(e => e.LinkTarget is null
                ? GlobMatcher.Matches(e.RelativePath, glob)
                : WorkingTree.LinkCouldHideMatch(e.RelativePath, glob))
            .OrderBy(e => e.RelativePath, StringComparer.Ordinal)
            .ToList();

        var files = new List<EvidenceFile>();
        var budget = MaxTestChars;
        var truncated = false;
        for (var i = 0; i < entries.Count; i++)
        {
            if (budget <= 0)
            {
                return (files, true);
            }

            var path = entries[i].RelativePath;
            if (entries[i].LinkTarget is not null)
            {
                files.Add(new EvidenceFile(path, LinkPlaceholder));
                continue;
            }
            if (IsSecretLooking(path))
            {
                files.Add(new EvidenceFile(path, SecretPlaceholder));
                continue;
            }

            var (text, omittedReason) = TryReadText(entries[i].FullPath!);
            if (text is null)
            {
                // A test file too large to show is content the judge is not seeing; a
                // binary or unreadable one is not test source.
                truncated |= string.Equals(omittedReason, TooLarge, StringComparison.Ordinal);
                continue;
            }

            if (text.Length > budget)
            {
                files.Add(new EvidenceFile(path, text[..budget] + TruncationMarker));
                return (files, true);
            }
            budget -= text.Length;
            files.Add(new EvidenceFile(path, text));
        }
        return (files, truncated);
    }

    // First-touch ledger order. A path that does not stay inside the working dir (the edit
    // handlers' containment check, reparse points resolved) is skipped: the dispatcher never
    // lets such an edit reach Ok, so this is defence in depth.
    private static (IReadOnlyList<EvidenceFile> Files, IReadOnlyList<OmittedFile> Omitted) CaptureChangedFiles(
        string root, IReadOnlyList<ExecutionLedgerEntry> ledger)
    {
        // Keyed on the resolved path: "./src/A.cs", "src/A.cs" and (on Windows) "SRC/a.cs"
        // are one file and must be shown, and charged to the budget, once.
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var files = new List<EvidenceFile>();
        var omitted = new List<OmittedFile>();
        foreach (var entry in ledger)
        {
            if (entry.ChosenAction.Kind is not (ActionKind.EditFile or ActionKind.ReplaceInFile or ActionKind.CreateFile)
                || entry.ActualResult.Status != ActionResultStatus.Ok
                || entry.ChosenAction.Input.ValueKind != JsonValueKind.Object
                || !entry.ChosenAction.Input.TryGetProperty("path", out var pathElement)
                || pathElement.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            if (!FileEditing.TryEnsureContained(root, pathElement.GetString()!, out var full, out _)
                || !seen.Add(full))
            {
                continue;
            }

            var rel = Path.GetRelativePath(root, full).Replace('\\', '/');
            var (text, omittedReason) = TryReadText(full);
            if (IsSecretLooking(rel) && omittedReason != Unreadable)
            {
                omitted.Add(new OmittedFile(rel, SecretPattern,
                    text is null ? null : LedgerDiffSnapshotter.HashContent(FileEditing.Canonicalize(text))));
            }
            else if (text is not null)
            {
                files.Add(new EvidenceFile(rel, text));
            }
            else
            {
                omitted.Add(new OmittedFile(rel, omittedReason!));
            }
        }
        return (files, omitted);
    }

    private static bool IsSecretLooking(string relativePath)
    {
        var name = Path.GetFileName(relativePath);
        return (name.StartsWith(".env", StringComparison.OrdinalIgnoreCase)
                && !EnvTemplateExtensions.Contains(Path.GetExtension(name)))
            || (name.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase)
                && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            || SecretExtensions.Contains(Path.GetExtension(name));
    }

    // The text, or null plus the reason the judge cannot be shown the file.
    private static (string? Text, string? OmittedReason) TryReadText(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return (null, Directory.Exists(path) ? NotAFile : Missing);
            }
            if (info.Length > MaxFileBytes)
            {
                return (null, TooLarge);
            }
            var text = File.ReadAllText(path);
            return text.Contains('\0', StringComparison.Ordinal) ? (null, "binary") : (text, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, Unreadable);
        }
    }
}
