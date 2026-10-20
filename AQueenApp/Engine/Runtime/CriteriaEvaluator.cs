using System.Security.Cryptography;
using AQueen.Types.Contracts;

namespace AQueen.App.Engine.Runtime;

// Snapshot of file content hashes under a working directory for a given glob.
// Used to evaluate FileUnchangedCheck: capture at run start, compare later.
internal sealed class FileBaseline
{
    private static readonly EnumerationOptions RecurseWithoutLinks = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false,
    };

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

    public static FileBaseline Capture(string root, string glob)
    {
        var fullRoot = Path.GetFullPath(root);
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);

        if (Directory.Exists(fullRoot))
        {
            foreach (var file in Directory.EnumerateFiles(fullRoot, "*", RecurseWithoutLinks))
            {
                var rel = Path.GetRelativePath(fullRoot, file).Replace('\\', '/');
                // AB#313: skip build/cache output regardless of glob. A src-only
                // edit rebuilds and copies fresh assemblies into tests/**/bin,
                // which "tests/**" matches — without this the baseline would
                // change on every rebuild and FileUnchangedCheck would falsely
                // abort an otherwise-successful run as a tests-modified violation.
                if (rel.Split('/').Any(segment => BuildArtifactDirs.Names.Contains(segment)))
                {
                    continue;
                }
                if (GlobMatcher.Matches(rel, glob))
                {
                    hashes[rel] = HashFile(file);
                }
            }
        }

        return new FileBaseline(hashes);
    }

    public bool HasChanged(string root, string glob)
    {
        var current = Capture(root, glob);
        if (current._hashes.Count != _hashes.Count)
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

// Evaluates a CheckSpec against state the runtime loop has already gathered:
// the last test exit code (cached after each test run) and a file baseline.
// Pure — does not spawn processes itself; the loop runs `dotnet test` once
// and feeds the result here.
internal static class CriteriaEvaluator
{
    public static bool Passes(
        CheckSpec check,
        int? lastTestExitCode,
        FileBaseline testBaseline,
        string workingDir)
    {
        return check switch
        {
            ExitCodeCheck exitCode =>
                lastTestExitCode.HasValue && lastTestExitCode.Value == exitCode.Expected,
            FileUnchangedCheck fileUnchanged =>
                !testBaseline.HasChanged(workingDir, fileUnchanged.Glob),
            _ => false,
        };
    }
}
