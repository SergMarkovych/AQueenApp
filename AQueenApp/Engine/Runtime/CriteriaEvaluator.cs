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

    public static FileBaseline Capture(string root, string glob, int maxEntries = WorkingTree.MaxEntries)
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
                    if (WorkingTree.LinkCouldHideMatch(rel, glob))
                    {
                        hashes[rel] = entry.FullPath is { } target && File.Exists(target)
                            ? LinkHashPrefix + entry.LinkTarget + "|" + HashFile(target)
                            : LinkHashPrefix + entry.LinkTarget;
                    }
                }
                else if (GlobMatcher.Matches(rel, glob))
                {
                    hashes[rel] = HashFile(entry.FullPath!);
                }
            }
        }

        return new FileBaseline(hashes);
    }

    public bool HasChanged(string root, string glob, int maxEntries = WorkingTree.MaxEntries)
    {
        var current = Capture(root, glob, maxEntries);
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

    private static string HashFile(string path)
    {
        var bytes = File.ReadAllBytes(path);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}

// Evaluates a CheckSpec in the current working-tree state. An ExitCodeCheck is graded
// by its own command (CriterionCommands, AB#843); a FileUnchangedCheck against the
// run-start file baseline; any other spec is false in-loop (ReferenceTestsRunner grades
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

        return check is FileUnchangedCheck fileUnchanged
            && !testBaseline.HasChanged(workingDir, fileUnchanged.Glob);
    }
}
