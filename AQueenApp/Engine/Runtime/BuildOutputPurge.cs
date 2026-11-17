using System.ComponentModel;
using System.Runtime.InteropServices;

namespace AQueen.App.Engine.Runtime;

// AB#861: MSBuild imports obj/<project>.*.props / .targets, a no-op restore keeps a planted
// obj/<project>.nuget.g.targets, an incremental build keeps a newer planted bin/ assembly,
// and (AB#879) recompiles an obj/<cfg>/<tfm>/*.AssemblyInfo.cs it does not regenerate and
// keeps a same-size, same-time bin/ swap. So build output a run could have planted is
// deleted and the next build regenerates what it needs. Files under a bin/ or obj/
// directory are deleted; a link there is deleted itself, never followed, so its target
// survives; nothing outside the root is entered. Best-effort, never throws: each entry
// that could not be listed or deleted is returned.
// AB#887: a directory is listed, then entered later by path, so it (or one between it and
// the root) could be swapped for a link in between and the listing would follow it out of
// the tree. Right before each directory is entered, its attributes and those of every
// directory up to the root are read again, and its full path must still be under the root;
// otherwise it is not entered and a failure says why (the resume is refused). This narrows
// the window, it does not close it: handle-relative traversal would.
//   - ClaudeCliDelegate: only what the delegate's run added or changed (Rules.KeepFile /
//     KeepLink keep the rest).
//   - RunPauseService on resume (Everything): every bin/ and obj/ directory, whole, build/
//     and dist/ included (AB#887: a NUKE build/_build project has its own obj/). The
//     BuildArtifactDirs.NotPurged directories (.git, node_modules, .venv, the IDE and tool
//     caches) are not entered: their bin/ directories are not .NET build output. Before it
//     runs, TrackedOutputRefusalAsync refuses when a bin/ or obj/ it would clear holds a file
//     git tracks (AB#887): that is source, and deleting it loses work.
internal static class BuildOutputPurge
{
    // KeepFile(relative, fullPath): leave this file (never a link). KeepLink(relative): leave
    // this directory link at or under bin/ or obj/. Whole: also remove the bin/ and obj/
    // directories themselves, and skip the BuildArtifactDirs.NotPurged directories.
    internal sealed record Rules(Func<string, string, bool> KeepFile, Func<string, bool> KeepLink, bool Whole);

    [StructLayout(LayoutKind.Auto)]
    internal readonly record struct Failure(string RelativePath, string Message, bool Listing);

    internal static readonly Rules Everything = new((_, _) => false, _ => false, Whole: true);

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // beforeDescend: a test seam, called with each directory below the root right before it is
    // checked and entered.
    public static List<Failure> Purge(string root, Rules rules, Action<string> beforeDescend = null)
    {
        var failures = new List<Failure>();
        string rootFull;
        try
        {
            rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        }
        catch (Exception ex) when (IsIoFailure(ex))
        {
            failures.Add(new Failure(root, ex.Message, Listing: true));
            return failures;
        }

        var outputDirs = new List<(string Path, string Relative)>();
        var pending = new Stack<(string Dir, string Prefix, bool InOutput)>();
        pending.Push((root, string.Empty, false));
        while (pending.Count > 0)
        {
            var (dir, prefix, inOutput) = pending.Pop();
            if (prefix.Length > 0)
            {
                beforeDescend?.Invoke(dir);
                if (DescentRefusal(rootFull, dir) is { } refusal)
                {
                    failures.Add(new Failure(prefix, refusal, Listing: true));
                    continue;
                }
            }

            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = [.. new DirectoryInfo(dir).EnumerateFileSystemInfos()];
            }
            catch (Exception ex) when (IsIoFailure(ex))
            {
                if (inOutput)
                {
                    failures.Add(new Failure(prefix, ex.Message, Listing: true));
                }

                continue;
            }

            foreach (var entry in entries)
            {
                var rel = prefix.Length == 0 ? entry.Name : prefix + "/" + entry.Name;
                var isLink = entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
                if (entry is DirectoryInfo directory)
                {
                    var output = inOutput || IsBuildOutputDirName(entry.Name);
                    if (isLink)
                    {
                        if (output && !rules.KeepLink(rel))
                        {
                            TryDelete(() => directory.Delete(), rel, failures);
                        }

                        continue;
                    }

                    if (string.Equals(entry.Name, ".git", StringComparison.OrdinalIgnoreCase)
                        || (rules.Whole && !output && BuildArtifactDirs.NotPurged.Contains(entry.Name)))
                    {
                        continue;
                    }

                    if (rules.Whole && output)
                    {
                        outputDirs.Add((entry.FullName, rel));
                    }

                    pending.Push((entry.FullName, rel, output));
                    continue;
                }

                if (inOutput && (isLink || !rules.KeepFile(rel, entry.FullName)))
                {
                    TryDelete(entry.Delete, rel, failures);
                }
            }
        }

        // Deepest first, so each is empty by its turn; one left non-empty by a failed delete
        // is not reported again.
        foreach (var (path, rel) in outputDirs.OrderByDescending(d => d.Relative.Length))
        {
            if (!failures.Exists(f => string.Equals(f.RelativePath, rel, StringComparison.Ordinal) || f.RelativePath.StartsWith(rel + "/", StringComparison.Ordinal)))
            {
                TryDelete(() => Directory.Delete(path), rel, failures);
            }
        }

        return failures;
    }

    // Null when dir may be entered: its full path is under the root, and neither it nor any
    // directory between it and the root is a link or other reparse point now. A directory
    // that is gone is left to the listing, which fails on it as before.
    private static string DescentRefusal(string rootFull, string dir)
    {
        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        }
        catch (Exception ex) when (IsIoFailure(ex))
        {
            return $"its path could not be checked ({ex.Message}), so it was not entered";
        }

        if (!full.StartsWith(rootFull + Path.DirectorySeparatorChar, PathComparison))
        {
            return "its path is no longer under the working tree, so it was not entered";
        }

        for (var path = full; path.Length > rootFull.Length; path = Path.GetDirectoryName(path))
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception ex) when (IsIoFailure(ex))
            {
                return $"it could not be checked for a link ({ex.Message}), so it was not entered";
            }

            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return string.Equals(path, full, PathComparison)
                    ? "it became a link after it was listed, so it was not entered"
                    : $"{Path.GetRelativePath(rootFull, path).Replace(Path.DirectorySeparatorChar, '/')} above it became a link after it was listed, so it was not entered";
            }
        }

        return null;
    }

    internal static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(30);

    // AB#887: null when Purge(Everything) would delete no file git tracks, when the root does
    // not exist (nothing to delete, as Purge finds), or when it is not in a git repo (no .git at
    // or above it); else the refusal in owner words. The tracked
    // files come from one read-only `git ls-files` through HostGit (repo config cannot run
    // anything); a repo git cannot list refuses too, since it cannot be shown safe.
    internal static async Task<string> TrackedOutputRefusalAsync(IProcessLauncher launcher, string root, CancellationToken ct)
    {
        if (!Directory.Exists(root) || !IsInGitRepo(root))
        {
            return null;
        }

        string listed;
        try
        {
            listed = await HostGit.RunAsync(launcher, root, ["ls-files", "-z", "--cached", "--", "."], GitTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException)
        {
            listed = null;
        }

        if (listed is null)
        {
            return "git could not list the files it tracks, so bin/ and obj/ cannot be cleared without risking them; resume refused";
        }

        var first = FirstInPurgedOutput(listed.Split('\0', StringSplitOptions.RemoveEmptyEntries));
        return first is null
            ? null
            : $"bin/ or obj/ holds files tracked by git ({first}); resume refused, rename the folder or untrack the files";
    }

    // The first relative path (`/`-separated) Purge(Everything) would delete: one with a bin/
    // or obj/ directory on it before any .git or NotPurged directory.
    internal static string FirstInPurgedOutput(IEnumerable<string> relativePaths)
        => relativePaths.FirstOrDefault(IsInPurgedOutput);

    private static bool IsInPurgedOutput(string relative)
    {
        var segments = relative.Split('/');
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (IsBuildOutputDirName(segments[i]))
            {
                return true;
            }

            if (BuildArtifactDirs.NotPurged.Contains(segments[i]))
            {
                return false;
            }
        }

        return false;
    }

    private static bool IsInGitRepo(string root)
    {
        for (var dir = root; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            var dotGit = Path.Combine(dir, ".git");
            if (Directory.Exists(dotGit) || File.Exists(dotGit))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsBuildOutputDirName(string name)
        => string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "obj", StringComparison.OrdinalIgnoreCase);

    private static void TryDelete(Action delete, string rel, List<Failure> failures)
    {
        try
        {
            delete();
        }
        catch (Exception ex) when (IsIoFailure(ex))
        {
            failures.Add(new Failure(rel, ex.Message, Listing: false));
        }
    }

    private static bool IsIoFailure(Exception ex)
        => ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}
