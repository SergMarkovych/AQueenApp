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
//   - ClaudeCliDelegate: only what the delegate's run added or changed (Rules.KeepFile /
//     KeepLink keep the rest).
//   - RunPauseService on resume (Everything): every bin/ and obj/ directory, whole. The
//     other BuildArtifactDirs (node_modules, .venv, ...) are not entered: their bin/
//     directories are not .NET build output.
internal static class BuildOutputPurge
{
    // KeepFile(relative, fullPath): leave this file (never a link). KeepLink(relative): leave
    // this directory link at or under bin/ or obj/. Whole: also remove the bin/ and obj/
    // directories themselves, and skip the other BuildArtifactDirs.
    internal sealed record Rules(Func<string, string, bool> KeepFile, Func<string, bool> KeepLink, bool Whole);

    [StructLayout(LayoutKind.Auto)]
    internal readonly record struct Failure(string RelativePath, string Message, bool Listing);

    internal static readonly Rules Everything = new((_, _) => false, _ => false, Whole: true);

    public static List<Failure> Purge(string root, Rules rules)
    {
        var failures = new List<Failure>();
        var outputDirs = new List<(string Path, string Relative)>();
        var pending = new Stack<(string Dir, string Prefix, bool InOutput)>();
        pending.Push((root, string.Empty, false));
        while (pending.Count > 0)
        {
            var (dir, prefix, inOutput) = pending.Pop();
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
                        || (rules.Whole && !output && BuildArtifactDirs.Names.Contains(entry.Name)))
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
