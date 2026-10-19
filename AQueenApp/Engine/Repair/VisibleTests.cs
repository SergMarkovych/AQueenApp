using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;

namespace AQueen.App.Engine.Repair;

// AB#800: the contract's protected test files as they stood when the agent finished.
// The Critic shows them to the L2 judge so it can tell a general fix from one keyed to
// the tested values. Captured BEFORE the ReferenceTestsRunner mirrors any holdout tests
// into <workingDir>/tests/, so the judge is never told a holdout file is "visible".
public sealed record VisibleTestFile(string Path, string Content);

public sealed record VisibleTests(IReadOnlyList<VisibleTestFile> Files, bool Truncated)
{
    internal const int MaxChars = 12000;
    internal const string TruncationMarker = "\n... (truncated)";

    // Null when the contract protects no test glob (no FileUnchangedCheck criterion):
    // there is no visible test set, and the Critic keeps its pre-AB#800 prompt.
    internal static VisibleTests? Capture(ExecutionContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);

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
            return new VisibleTests([], Truncated: false);
        }

        var root = Path.GetFullPath(workingDir);
        var paths = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Where(rel => !rel.Split('/').Any(segment => BuildArtifactDirs.Names.Contains(segment)))
            .Where(rel => GlobMatcher.Matches(rel, glob))
            .Order(StringComparer.Ordinal)
            .ToList();

        var files = new List<VisibleTestFile>();
        var budget = MaxChars;
        var truncated = false;
        foreach (var rel in paths)
        {
            if (budget <= 0)
            {
                truncated = true;
                break;
            }

            string text;
            try
            {
                text = File.ReadAllText(Path.Combine(root, rel));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            // Binary content (a NUL) is not test source the judge can read.
            if (text.Contains('\0', StringComparison.Ordinal))
            {
                continue;
            }

            if (text.Length > budget)
            {
                text = text[..budget] + TruncationMarker;
                truncated = true;
            }
            budget -= text.Length;
            files.Add(new VisibleTestFile(rel, text));
        }

        return new VisibleTests(files, truncated);
    }
}
