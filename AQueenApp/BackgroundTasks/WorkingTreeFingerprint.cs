using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using AQueen.App.Engine.Runtime;
using Microsoft.Extensions.Logging;

namespace AQueen.App.BackgroundTasks
{
    // ADR-0021 D3: what a paused run's working tree looked like, so a resume can refuse a
    // tree that changed meanwhile. Null when the tree could not be read: a caller treats
    // that as unknown, never as a match.
    public interface IWorkingTreeFingerprint
    {
        Task<string> ComputeAsync(string workingDir, CancellationToken ct);
    }

    // Two walks, each entry by relative path in ordinal order with a hash of its content:
    //   - the working dir, as WorkingTree walks it (only BuildArtifactDirs directories, .git
    //     among them, are skipped). A link inside the walked tree is recorded by its target,
    //     whose content is hashed at its own path; a link that leaves the tree, cannot be
    //     resolved, or lands in a skipped directory hides content this never reads, so the
    //     tree cannot be verified.
    //   - every file of the git dir the working dir belongs to, and of its common dir, that
    //     can change what this worktree resolves, builds or commits (GitDirFiles): HEAD,
    //     refs, packed-refs, reftable, index, config, info and hooks, so a branch or HEAD
    //     move or an index rewrite is drift. Object stores are content-addressed (a commit
    //     is built from the hashed tree and index); reflogs, fetch state and other
    //     worktrees' state are left out. Any link in there fails.
    //
    // AB#851: git is never run. The working dir is agent-writable, and everything git
    // consults to decide what changed (index flags such as assume-unchanged and
    // skip-worktree, .gitignore, info/exclude, core.worktree, a config rewritten between
    // two git calls) can hide an edit from it. Its files are hashed, never trusted. So a
    // gitignored file is part of the fingerprint; an empty directory is not.
    //
    // A file that vanished between listing and reading hashes as "absent". Any other
    // failure to read one (a denied read, a sharing violation) returns null, as does a
    // tree past MaxFiles entries or MaxBytes of content: a tree that cannot be verified
    // refuses the resume. Content is streamed through one reused buffer. The work runs
    // while a resume holds the pause gate, so it is bounded; cancellation is honoured.
    // Singleton: stateless.
    public sealed class WorkingTreeFingerprint(ILogger<WorkingTreeFingerprint> logger) : IWorkingTreeFingerprint
    {
        public const int DefaultMaxFiles = 200_000;

        public const long DefaultMaxBytes = 2L * 1024 * 1024 * 1024;

        // A `gitdir:` file and commondir are one line each; they are read to find the walks.
        internal const int MaxPointerBytes = 4 * 1024;

        private const int BufferSize = 81920;

        private const string GitDirPrefix = "gitdir:";

        private const string RefPrefix = "ref:";

        private static readonly FileStreamOptions ReadOptions = new()
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 0,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
        };

        private static readonly EnumerationOptions OneLevel = new()
        {
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.None,
            IgnoreInaccessible = false,
        };

        private static readonly StringComparison PathComparison =
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        internal int MaxFiles { get; init; } = DefaultMaxFiles;

        internal long MaxBytes { get; init; } = DefaultMaxBytes;

        public async Task<string> ComputeAsync(string workingDir, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(workingDir) || !Directory.Exists(workingDir))
            {
                return null;
            }

            ct.ThrowIfCancellationRequested();
            var budget = new Budget(MaxFiles, MaxBytes);
            try
            {
                var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDir));
                return await FingerprintAsync(root, budget, ct).ConfigureAwait(false);
            }
            catch (UnverifiableTreeException ex)
            {
                logger.LogWarning("The working tree of {WorkingDir} cannot be verified: {Reason}; resume refused.", workingDir, ex.Message);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "The working tree of {WorkingDir} could not be read; resume refused.", workingDir);
                return null;
            }
        }

        private static async Task<string> FingerprintAsync(string root, Budget budget, CancellationToken ct)
        {
            // The walk stops one entry past the cap, so an oversized tree is never listed in full.
            if (!WorkingTree.TryEnumerate(root, out var entries, budget.MaxFiles))
            {
                throw new UnverifiableTreeException($"working tree has more than {budget.MaxFiles} files");
            }

            var gitDirs = await FindGitDirsAsync(root, ct).ConfigureAwait(false);

            using var tree = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var file = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                AppendField(tree, "tree");
                foreach (var entry in entries.OrderBy(e => e.RelativePath, StringComparer.Ordinal))
                {
                    AppendField(tree, entry.RelativePath);
                    if (entry.LinkTarget is { } target)
                    {
                        if (!StaysInWalkedTree(root, entry.FullPath))
                        {
                            throw new UnverifiableTreeException($"link {entry.RelativePath} leaves the working tree or points into skipped build output");
                        }

                        AppendField(tree, "link:" + target);
                    }
                    else
                    {
                        AppendField(tree, await ContentHashAsync(entry.FullPath, file, buffer, budget, ct).ConfigureAwait(false));
                    }
                }

                var headRef = gitDirs.Count > 0 ? await HeadRefAsync(gitDirs[0].Dir, ct).ConfigureAwait(false) : null;
                if (headRef is not null)
                {
                    foreach (var (_, dir) in gitDirs)
                    {
                        await RefuseSymbolicLooseRefAsync(Path.Combine(dir, headRef), ct).ConfigureAwait(false);
                    }
                }

                foreach (var (label, dir) in gitDirs)
                {
                    AppendField(tree, label);
                    AppendField(tree, dir);
                    foreach (var (relative, path) in GitDirFiles(dir, headRef, budget))
                    {
                        AppendField(tree, relative);
                        AppendField(tree, await ContentHashAsync(path, file, buffer, budget, ct).ConfigureAwait(false));
                    }
                }

                return Convert.ToHexString(tree.GetHashAndReset());
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        // A link's resolved target (null when outside the root or unresolvable) must lie in
        // the root and under no skipped directory, so the walk hashed whatever it exposes.
        private static bool StaysInWalkedTree(string root, string resolved)
        {
            if (resolved is null)
            {
                return false;
            }

            var segments = Path.GetRelativePath(root, resolved).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var directories = Directory.Exists(resolved) ? segments : segments[..^1];
            return !Array.Exists(directories, BuildArtifactDirs.Names.Contains);
        }

        // Each hashed file spends one of the file budget, and its length must fit the byte
        // budget before it is read; what is actually read is charged as it streams, so a
        // file that grows mid-read still stops at the cap.
        private static async Task<string> ContentHashAsync(string path, IncrementalHash hash, byte[] buffer, Budget budget, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            FileStream stream;
            try
            {
                stream = new FileStream(path, ReadOptions);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                budget.SpendFile(0);
                return "absent";
            }

            await using (stream.ConfigureAwait(false))
            {
                budget.SpendFile(stream.Length);
                int read;
                while ((read = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), ct).ConfigureAwait(false)) > 0)
                {
                    budget.SpendBytes(read);
                    hash.AppendData(buffer, 0, read);
                }
            }

            return Convert.ToHexString(hash.GetHashAndReset());
        }

        // Found as git would, without running it: the nearest .git directory or `gitdir:`
        // file at or above the working dir, then its commondir if it names another dir.
        // Empty when there is none. A pointer that cannot be read or parsed throws.
        private static async Task<IReadOnlyList<(string Label, string Dir)>> FindGitDirsAsync(string root, CancellationToken ct)
        {
            string gitDir = null;
            for (var dir = root; dir is not null && gitDir is null; dir = Path.GetDirectoryName(dir))
            {
                var dotGit = Path.Combine(dir, ".git");
                if (Directory.Exists(dotGit))
                {
                    gitDir = dotGit;
                }
                else if (File.Exists(dotGit))
                {
                    var pointer = (await ReadPointerAsync(dotGit, ct).ConfigureAwait(false)).Trim();
                    gitDir = pointer.StartsWith(GitDirPrefix, StringComparison.Ordinal)
                        ? Resolve(dir, pointer[GitDirPrefix.Length..].Trim())
                        : throw new UnverifiableTreeException($"{dotGit} is not a gitdir file");
                }
            }

            if (gitDir is null)
            {
                return [];
            }

            var commonDirFile = Path.Combine(gitDir, "commondir");
            if (!File.Exists(commonDirFile))
            {
                return [("git", gitDir)];
            }

            var commonDir = Resolve(gitDir, (await ReadPointerAsync(commonDirFile, ct).ConfigureAwait(false)).Trim());
            return string.Equals(commonDir, gitDir, PathComparison)
                ? [("git", gitDir)]
                : [("git", gitDir), ("gitcommon", commonDir)];
        }

        // The ref HEAD names, or null when HEAD is detached. Read only to pick which ref files
        // to hash (HEAD itself is hashed with the rest): an unreadable HEAD, or one that is
        // neither a commit id nor a plain `ref: refs/...` name, throws.
        private static async Task<string> HeadRefAsync(string gitDir, CancellationToken ct)
        {
            var head = (await ReadPointerAsync(Path.Combine(gitDir, "HEAD"), ct).ConfigureAwait(false)).Trim();
            if (head.StartsWith(RefPrefix, StringComparison.Ordinal))
            {
                var name = head[RefPrefix.Length..].Trim();
                var plain = name.StartsWith("refs/", StringComparison.Ordinal)
                    && !name.Contains('\\', StringComparison.Ordinal)
                    && Array.TrueForAll(name.Split('/'), segment => segment.Length > 0 && segment is not "." and not "..");
                return plain ? name : throw new UnverifiableTreeException($"HEAD names an invalid ref: {name}");
            }

            return IsObjectId(head)
                ? null
                : throw new UnverifiableTreeException("HEAD is neither a ref nor a commit id");
        }

        // Only HEAD's own branch file is hashed, so it must hold a commit id: a symref there
        // (`ref: refs/heads/other`) would resolve through a branch the walk skips. Chains are
        // never followed. An absent loose file is fine; packed-refs is hashed whole.
        private static async Task RefuseSymbolicLooseRefAsync(string path, CancellationToken ct)
        {
            if (!File.Exists(path))
            {
                return;
            }

            var content = await ReadPointerAsync(path, ct).ConfigureAwait(false);
            var id = content.EndsWith('\n') ? content[..^1] : content;
            if (!IsObjectId(id))
            {
                throw new UnverifiableTreeException($"the ref HEAD names is not a commit id: {path}");
            }
        }

        private static bool IsObjectId(string value) => value.Length is 40 or 64 && value.All(Uri.IsHexDigit);

        // Every file under a git dir in ordinal order of the relative path, except state that
        // does not change what this worktree resolves, builds or commits:
        //   - worktrees/: other worktrees' own HEAD, index and reflogs (this worktree's entry
        //     is its git dir, walked on its own);
        //   - logs/: reflogs;
        //   - loose refs/heads/ files other than the branch HEAD names (none when detached):
        //     another worktree's branch; packed-refs is hashed whole, so a gc or pack-refs
        //     rewriting it is drift;
        //   - FETCH_HEAD and loose refs/remotes/ (unless HEAD names a remote ref);
        //   - any object store (objects/ beside a HEAD, as in modules/<name>/, or lfs/objects/):
        //     content-addressed, and never one under refs/, where it would be a branch.
        // Directories spend the entry budget too. Any reparse point that is walked fails.
        private static List<(string Relative, string Path)> GitDirFiles(string gitDir, string headRef, Budget budget)
        {
            var files = new List<(string Relative, string Path)>();
            var pending = new Stack<(DirectoryInfo Dir, string Prefix)>();
            var top = new DirectoryInfo(gitDir);
            RefuseReparsePoint(top, gitDir);
            pending.Push((top, string.Empty));
            while (pending.Count > 0)
            {
                var (current, prefix) = pending.Pop();
                foreach (var info in current.EnumerateFileSystemInfos("*", OneLevel))
                {
                    if (IsOutOfScope(info, current, prefix, headRef))
                    {
                        continue;
                    }

                    var relative = prefix.Length == 0 ? info.Name : prefix + "/" + info.Name;
                    RefuseReparsePoint(info, relative);
                    if (info is DirectoryInfo dir)
                    {
                        budget.SpendEntry();
                        pending.Push((dir, relative));
                    }
                    else
                    {
                        files.Add((relative, info.FullName));
                    }
                }
            }

            files.Sort((a, b) => string.CompareOrdinal(a.Relative, b.Relative));
            return files;
        }

        private static bool IsOutOfScope(FileSystemInfo info, DirectoryInfo parent, string prefix, string headRef)
        {
            if (Is(prefix, "refs/heads") || prefix.StartsWith("refs/heads/", PathComparison))
            {
                var relative = prefix + "/" + info.Name;
                return headRef is null || (info is DirectoryInfo
                    ? !headRef.StartsWith(relative + "/", PathComparison)
                    : !Is(relative, headRef));
            }

            if (info is not DirectoryInfo)
            {
                return prefix.Length == 0 && Is(info.Name, "FETCH_HEAD");
            }

            if (prefix.Length == 0 && (Is(info.Name, "worktrees") || Is(info.Name, "logs")))
            {
                return true;
            }

            if (headRef?.StartsWith("refs/remotes/", StringComparison.Ordinal) != true && Is(prefix, "refs") && Is(info.Name, "remotes"))
            {
                return true;
            }

            return Is(info.Name, "objects")
                && !Array.Exists(prefix.Split('/'), segment => Is(segment, "refs"))
                && (File.Exists(Path.Combine(parent.FullName, "HEAD"))
                    || (Is(parent.Name, "lfs") && parent.Parent is { } owner && File.Exists(Path.Combine(owner.FullName, "HEAD"))));
        }

        private static bool Is(string name, string expected) => string.Equals(name, expected, PathComparison);

        private static void RefuseReparsePoint(FileSystemInfo info, string name)
        {
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new UnverifiableTreeException($"the git dir holds a link or reparse point at {name}");
            }
        }

        private static async Task<string> ReadPointerAsync(string path, CancellationToken ct)
        {
            var stream = new FileStream(path, ReadOptions);
            await using (stream.ConfigureAwait(false))
            {
                var bytes = new byte[MaxPointerBytes + 1];
                var total = 0;
                int read;
                while (total < bytes.Length && (read = await stream.ReadAsync(bytes.AsMemory(total), ct).ConfigureAwait(false)) > 0)
                {
                    total += read;
                }

                return total > MaxPointerBytes
                    ? throw new UnverifiableTreeException($"{path} is larger than {MaxPointerBytes} bytes")
                    : Encoding.UTF8.GetString(bytes, 0, total);
            }
        }

        private static string Resolve(string baseDir, string path)
        {
            if (path.Length == 0 || path.Contains('\0', StringComparison.Ordinal))
            {
                throw new UnverifiableTreeException($"an empty or invalid git dir pointer under {baseDir}");
            }

            try
            {
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(baseDir, path)));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new UnverifiableTreeException($"an invalid git dir pointer under {baseDir}");
            }
        }

        // NUL ends each field: no path, link target or marker can contain it, so two trees
        // never feed the hash the same bytes.
        private static void AppendField(IncrementalHash hash, string value)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(value));
            hash.AppendData([0]);
        }

        private sealed class Budget(int maxFiles, long maxBytes)
        {
            private int _entries;
            private long _bytes;

            public int MaxFiles => maxFiles;

            public void SpendEntry()
            {
                if (++_entries > maxFiles)
                {
                    throw new UnverifiableTreeException($"working tree has more than {maxFiles} files");
                }
            }

            public void SpendFile(long length)
            {
                SpendEntry();
                if (_bytes + length > maxBytes)
                {
                    throw new UnverifiableTreeException($"working tree has more than {maxBytes / (1024 * 1024)} MB of content");
                }
            }

            public void SpendBytes(int read)
            {
                _bytes += read;
                if (_bytes > maxBytes)
                {
                    throw new UnverifiableTreeException($"working tree has more than {maxBytes / (1024 * 1024)} MB of content");
                }
            }
        }

        private sealed class UnverifiableTreeException(string message) : Exception(message);
    }
}
