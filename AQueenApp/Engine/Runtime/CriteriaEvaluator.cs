using System.Security.Cryptography;
using AQueen.Types.Contracts;

namespace AQueen.App.Engine.Runtime;

// Snapshot of file content hashes under a working directory for a given glob.
// Used to evaluate FileUnchangedCheck: capture at run start, compare later.
internal sealed class FileBaseline
{
    private const string LinkHashPrefix = "link:";

    // AB#835: no file can be named with a NUL, so this key never collides with a path. It is
    // a hash entry, not a field, so a journaled baseline over the limit stays over it on resume.
    private const string TreeLimitKey = "\0tree-over-entry-limit";

    private readonly Dictionary<string, string> _hashes;

    private FileBaseline(Dictionary<string, string> hashes) => _hashes = hashes;

    // AB#528: the run-start baseline must survive a kill/resume. The loop journals
    // this hash set once at run start and restores it on resume, so the baseline
    // reflects the ORIGINAL pre-edit state — not the already-mutated working dir a
    // resume sees. FileUnchangedCheck then yields the same verdict fresh vs resumed.
    public IReadOnlyDictionary<string, string> Hashes => _hashes;

    public static FileBaseline FromHashes(IReadOnlyDictionary<string, string> hashes)
    {
        ArgumentNullException.ThrowIfNull(hashes);
        return new FileBaseline(new Dictionary<string, string>(hashes, StringComparer.Ordinal));
    }

    // True when the tree was over the entry limit when this snapshot was taken.
    public bool IsOverEntryLimit => _hashes.ContainsKey(TreeLimitKey);

    // AB#913: anyDepthNames as GlobMatcher's, for the "Clean up code" freeze only.
    public static FileBaseline Capture(string root, string glob, int maxEntries = WorkingTree.MaxEntries, bool anyDepthNames = false)
        => Capture(root, rel => GlobMatcher.Matches(rel, glob, anyDepthNames), rel => WorkingTree.LinkCouldHideMatch(rel, glob, anyDepthNames), maxEntries);

    // ADR-0025 AD-1: the files the include predicate selects, by relative path. A link is
    // recorded when it or anything under it could be selected.
    public static FileBaseline Capture(string root, Func<string, bool> include, int maxEntries = WorkingTree.MaxEntries)
    {
        ArgumentNullException.ThrowIfNull(include);
        return Capture(root, include, rel => include(rel) || include(rel + "/x"), maxEntries);
    }

    private static FileBaseline Capture(string root, Func<string, bool> include, Func<string, bool> linkCouldHide, int maxEntries)
    {
        var fullRoot = Path.GetFullPath(root);
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);

        if (Directory.Exists(fullRoot))
        {
            if (!WorkingTree.TryEnumerate(fullRoot, out var entries, maxEntries))
            {
                hashes[TreeLimitKey] = TreeLimitKey;
                return new FileBaseline(hashes);
            }
            foreach (var entry in entries)
            {
                var rel = entry.RelativePath;
                // AB#313: skip build/cache output regardless of glob. A src-only
                // edit rebuilds and copies fresh assemblies into tests/**/bin,
                // which "tests/**" matches — without this the baseline would
                // change on every rebuild and FileUnchangedCheck would falsely
                // abort an otherwise-successful run as a tests-modified violation.
                if (rel.Split('/').Any(segment => BuildArtifactDirs.Names.Contains(segment)))
                {
                    continue;
                }
                // AB#804: a link is recorded, so adding, removing or retargeting one under
                // the glob is a change. An in-root directory target is also walked under the
                // link's path (WorkingTree), and an in-root file target is hashed with it.
                if (entry.LinkTarget is not null)
                {
                    if (linkCouldHide(rel))
                    {
                        hashes[rel] = entry.FullPath is { } target && File.Exists(target)
                            ? LinkHashPrefix + entry.LinkTarget + "|" + HashFile(target)
                            : LinkHashPrefix + entry.LinkTarget;
                    }
                }
                else if (include(rel))
                {
                    hashes[rel] = HashFile(entry.FullPath!);
                }
            }
        }

        return new FileBaseline(hashes);
    }

    public bool HasChanged(string root, string glob, int maxEntries = WorkingTree.MaxEntries, bool anyDepthNames = false)
    {
        var current = Capture(root, glob, maxEntries, anyDepthNames);
        if (_hashes.ContainsKey(TreeLimitKey)
            || current._hashes.ContainsKey(TreeLimitKey)
            || current._hashes.Count != _hashes.Count)
        {
            return true;
        }

        foreach (var (path, hash) in _hashes)
        {
            if (!current._hashes.TryGetValue(path, out var now) || !string.Equals(now, hash, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // AB#885: shared with the assertion canary, which compares its copy against run start.
    internal static string HashFile(string path)
    {
        var bytes = File.ReadAllBytes(path);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}

// Evaluates a CheckSpec in the current working-tree state. An ExitCodeCheck is graded
// by its own command (CriterionCommands, AB#843); a FileUnchangedCheck against the
// run-start file baseline; a ProductionChangedCheck (AB#913) against the run-start manifest
// of every file (CriterionCommands.RunStartFiles); any other spec is false in-loop (ReferenceTestsRunner grades
// reference tests after the Ant returns).
internal static class CriteriaEvaluator
{
    public static async Task<bool> PassesAsync(
        CheckSpec check,
        CriterionCommands commands,
        FileBaseline testBaseline,
        string workingDir,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(commands);
        if (check is ExitCodeCheck exitCode)
        {
            return await commands.PassesAsync(exitCode, ct).ConfigureAwait(false);
        }
        if (check is ExistingFilesUnchangedCheck existing)
        {
            return await ExistingFilesFailureAsync(existing, commands, testBaseline, workingDir, ct).ConfigureAwait(false) is null;
        }
        if (check is ProductionChangedCheck production)
        {
            return await ProductionChangeFailureAsync(production, commands, workingDir, ct).ConfigureAwait(false) is null;
        }
        if (check is not FileUnchangedCheck fileUnchanged)
        {
            return false;
        }

        // AB#913: on a "Clean up code" contract (a ProductionChangedCheck, whose run journals the
        // manifest of every file) the run-start file baseline holds only the freeze's files, so any
        // other FileUnchanged glob is graded against that manifest. Every other contract, as before.
        // Only the freeze itself matches "**/<name>" parts (RefactorFreezeGlob).
        if (commands.RefactorFreezeGlob is not null && !string.Equals(fileUnchanged.Glob, commands.BaselineGlob, StringComparison.Ordinal))
        {
            return commands.RunStartFiles is not null && UnchangedSinceManifest(commands.RunStartFiles, workingDir, fileUnchanged.Glob);
        }
        return !testBaseline.HasChanged(workingDir, fileUnchanged.Glob, anyDepthNames: IsRefactorFreeze(commands.RefactorFreezeGlob, fileUnchanged.Glob));
    }

    // AB#913: the Planner's "Clean up code" freeze glob of a contract (its ProductionChangedCheck's
    // TestGlob); null for any other contract.
    internal static string RefactorFreezeGlobOf(ExecutionContract contract)
        => contract?.SuccessCriteria?.Select(c => c.Check).OfType<ProductionChangedCheck>().FirstOrDefault()?.TestGlob;

    // AB#913: glob is that freeze, the one glob "**/<name>" parts are matched in.
    internal static bool IsRefactorFreeze(string refactorFreezeGlob, string glob)
        => refactorFreezeGlob is not null && string.Equals(refactorFreezeGlob, glob, StringComparison.Ordinal);

    // The FileUnchanged glob the run-start file baseline of a contract that is not add-only is
    // captured for: its first FileUnchanged criterion's, or tests/** when it has none.
    internal static string BaselineGlobOf(ExecutionContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        return contract.SuccessCriteria.Select(c => c.Check).OfType<FileUnchangedCheck>().FirstOrDefault()?.Glob ?? "tests/**";
    }

    // AB#913: no file under glob was created, changed or deleted since the run-start manifest.
    internal static bool UnchangedSinceManifest(IReadOnlyDictionary<string, string> runStartFiles, string workingDir, string glob)
    {
        ArgumentNullException.ThrowIfNull(runStartFiles);
        if (string.IsNullOrWhiteSpace(glob))
        {
            return false;
        }
        var manifest = FileBaseline.FromHashes(runStartFiles);
        var now = FileBaseline.Capture(workingDir, _ => true);
        return !manifest.IsOverEntryLimit
            && !now.IsOverEntryLimit
            && !RunStartTree.Changes(manifest, now).Any(change => GlobMatcher.Matches(change.Path, glob));
    }

    // ADR-0025 AD-1: why an ExistingFilesUnchangedCheck fails against the run-start snapshot, in
    // words the owner can read; null when it passes. A file with test hooks at run start that was
    // edited fails here: without the run's assembly check nothing vouches for it.
    public static string ExistingFilesFailure(ExistingFilesUnchangedCheck check, FileBaseline runStart, string workingDir)
    {
        ArgumentNullException.ThrowIfNull(check);
        return string.IsNullOrWhiteSpace(check.Glob)
            ? "the check names no test folder"
            : TestEditRules.ExistingFilesChange(runStart, workingDir, check.Glob);
    }

    // ADR-0025 D2 (AB#913): why a "Clean up code" run shows no production change, in words the owner
    // can read; null when it shows one (ProductionChange). The agent's writes are read from the run's
    // compensation log at grading time.
    public static async Task<string> ProductionChangeFailureAsync(ProductionChangedCheck check, CriterionCommands commands, string workingDir, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(commands);
        var agentWrites = commands.AgentWrites is null ? null : await commands.AgentWrites(ct).ConfigureAwait(false);
        return ProductionChange.Failure(check, commands.RunStartFiles, agentWrites, workingDir);
    }

    // AB#894: the grading of the check. An edit to a C# file outside the test roots with test hooks
    // by syntax at run start, adding none, stands only when the run's assembly check vouches for
    // the tree (CriterionCommands.AssemblyHookFailureAsync); otherwise it fails as frozen.
    public static async Task<string> ExistingFilesFailureAsync(ExistingFilesUnchangedCheck check, CriterionCommands commands, FileBaseline runStart, string workingDir, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(commands);
        if (ExistingFilesFailure(check, runStart, workingDir, out var hookedEdits) is { } failure)
        {
            return failure;
        }
        return hookedEdits.Count == 0
            ? null
            : TestEditRules.HookedEditFailure(hookedEdits, check.Glob, await commands.AssemblyHookFailureAsync(ct).ConfigureAwait(false));
    }

    // AB#894: the check without those edits, which are listed in hookedEdits and left to grading
    // (the in-loop failure trigger, which has no assembly check).
    public static string ExistingFilesFailure(ExistingFilesUnchangedCheck check, FileBaseline runStart, string workingDir, out IReadOnlyList<string> hookedEdits)
    {
        ArgumentNullException.ThrowIfNull(check);
        hookedEdits = [];
        return string.IsNullOrWhiteSpace(check.Glob)
            ? "the check names no test folder"
            : TestEditRules.ExistingFilesChange(runStart, workingDir, check.Glob, out hookedEdits);
    }
}
