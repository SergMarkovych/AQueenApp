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

    // Every entry WorkingTree walks under the working dir, by relative path in ordinal
    // order, with a hash of its content; a link is recorded by its target and never read
    // through, so nothing outside the dir is hashed. Only BuildArtifactDirs (.git among
    // them) is skipped. Then HEAD: later Ship and commit steps act on it, so a branch or
    // HEAD move over identical files is drift too.
    //
    // AB#851: git is never run. The working dir is agent-writable, and everything git
    // consults to decide what changed (index flags such as assume-unchanged and
    // skip-worktree, .gitignore, info/exclude, core.worktree, a config rewritten between
    // two git calls) can hide an edit from it. So a gitignored file is part of the
    // fingerprint: editing one refuses a resume. HEAD comes from the raw bytes of the git
    // dir's own files, which are hashed and never trusted: rewriting them only moves the
    // fingerprint. An empty directory is not part of it.
    //
    // Bounded: the work runs while a resume holds the pause gate and inside the inbox loop,
    // so past MaxFiles entries or MaxBytes of content to hash it gives up and returns null
    // (the tree is too large to verify, which refuses the resume). Content is streamed
    // through one reused buffer. Cancellation is honoured. Singleton: stateless.
    public sealed class WorkingTreeFingerprint(ILogger<WorkingTreeFingerprint> logger) : IWorkingTreeFingerprint
    {
        public const int DefaultMaxFiles = 200_000;

        public const long DefaultMaxBytes = 2L * 1024 * 1024 * 1024;

        // HEAD, a loose ref, commondir and a gitdir: file are a line each.
        internal const int MaxGitFileBytes = 4 * 1024;

        internal const int MaxReftableListBytes = 64 * 1024;

        internal const int MaxPackedRefsBytes = 16 * 1024 * 1024;

        private const int BufferSize = 81920;

        private const string RefPrefix = "ref:";

        private static readonly FileStreamOptions ReadOptions = new()
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 0,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
        };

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
                return await FingerprintAsync(Path.GetFullPath(workingDir), budget, ct).ConfigureAwait(false);
            }
            catch (TreeTooLargeException ex)
            {
                logger.LogWarning("The working tree of {WorkingDir} is too large to fingerprint: {Reason}; resume refused.", workingDir, ex.Message);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "The working tree of {WorkingDir} could not be fingerprinted; resume refused.", workingDir);
                return null;
            }
        }

        private static async Task<string> FingerprintAsync(string workingDir, Budget budget, CancellationToken ct)
        {
            // The walk stops one entry past the cap, so an oversized tree is never listed in full.
            if (!WorkingTree.TryEnumerate(workingDir, out var entries, budget.MaxFiles))
            {
                throw new TreeTooLargeException($"working tree has more than {budget.MaxFiles} files");
            }

            using var tree = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var file = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                AppendField(tree, "tree");
                foreach (var entry in entries.OrderBy(e => e.RelativePath, StringComparer.Ordinal))
                {
                    AppendField(tree, entry.RelativePath);
                    AppendField(tree, entry.LinkTarget is { } target
                        ? "link:" + target
                        : await ContentHashAsync(entry.FullPath, file, buffer, budget, ct).ConfigureAwait(false));
                }

                AppendField(tree, "head");
                await AppendHeadAsync(tree, workingDir, ct).ConfigureAwait(false);
                return Convert.ToHexString(tree.GetHashAndReset());
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        // Each hashed file spends one of the file budget, and its length must fit the byte
        // budget before it is read; what is actually read is charged as it streams, so a
        // file that grows mid-read still stops at the cap.
        private static async Task<string> ContentHashAsync(string path, IncrementalHash hash, byte[] buffer, Budget budget, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                budget.SpendFile(0);
                return Directory.Exists(path) ? "dir" : "absent";
            }

            budget.SpendFile(info.Length);
            var stream = new FileStream(path, ReadOptions);
            await using (stream.ConfigureAwait(false))
            {
                int read;
                while ((read = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), ct).ConfigureAwait(false)) > 0)
                {
                    budget.SpendBytes(read);
                    hash.AppendData(buffer, 0, read);
                }
            }

            return Convert.ToHexString(hash.GetHashAndReset());
        }

        // The git dir the working dir belongs to, found as git would without running it: the
        // nearest .git directory or `gitdir:` file at or above the working dir. Its HEAD, the
        // ref HEAD names (loose file and packed-refs line) and a reftable's table list are
        // hashed as raw bytes; a file that is missing or unreadable hashes as a fixed marker.
        private static async Task AppendHeadAsync(IncrementalHash tree, string workingDir, CancellationToken ct)
        {
            var gitDir = await FindGitDirAsync(tree, workingDir, ct).ConfigureAwait(false);
            if (gitDir is null)
            {
                AppendField(tree, "nogit");
                return;
            }

            AppendField(tree, gitDir);
            var commonDirFile = await ReadBoundedAsync(Path.Combine(gitDir, "commondir"), MaxGitFileBytes, ct).ConfigureAwait(false);
            AppendBytes(tree, commonDirFile);
            var commonDir = commonDirFile.Bytes is { } common && TryResolve(gitDir, Encoding.UTF8.GetString(common).Trim()) is { } resolved
                ? resolved
                : gitDir;

            var head = await ReadBoundedAsync(Path.Combine(gitDir, "HEAD"), MaxGitFileBytes, ct).ConfigureAwait(false);
            AppendBytes(tree, head);

            var refName = head.Bytes is { } headBytes ? SymbolicRef(Encoding.UTF8.GetString(headBytes)) : null;
            if (refName is not null)
            {
                AppendBytes(tree, await ReadBoundedAsync(Path.Combine(gitDir, refName), MaxGitFileBytes, ct).ConfigureAwait(false));
                if (!string.Equals(commonDir, gitDir, StringComparison.Ordinal))
                {
                    AppendBytes(tree, await ReadBoundedAsync(Path.Combine(commonDir, refName), MaxGitFileBytes, ct).ConfigureAwait(false));
                }

                AppendField(tree, await PackedRefLineAsync(Path.Combine(commonDir, "packed-refs"), refName, ct).ConfigureAwait(false));
            }

            AppendBytes(tree, await ReadBoundedAsync(Path.Combine(commonDir, "reftable", "tables.list"), MaxReftableListBytes, ct).ConfigureAwait(false));
        }

        private static async Task<string> FindGitDirAsync(IncrementalHash tree, string workingDir, CancellationToken ct)
        {
            for (var dir = workingDir; dir is not null; dir = Path.GetDirectoryName(dir))
            {
                var dotGit = Path.Combine(dir, ".git");
                if (Directory.Exists(dotGit))
                {
                    return dotGit;
                }

                if (!File.Exists(dotGit))
                {
                    continue;
                }

                var pointer = await ReadBoundedAsync(dotGit, MaxGitFileBytes, ct).ConfigureAwait(false);
                AppendBytes(tree, pointer);
                var text = pointer.Bytes is { } bytes ? Encoding.UTF8.GetString(bytes).Trim() : string.Empty;
                return text.StartsWith("gitdir:", StringComparison.Ordinal) ? TryResolve(dir, text["gitdir:".Length..].Trim()) : null;
            }

            return null;
        }

        // The ref HEAD names, or null when HEAD is detached or names something that is not a
        // plain path under refs/ (it is hashed either way, never followed out of the git dir).
        private static string SymbolicRef(string head)
        {
            var text = head.Trim();
            if (!text.StartsWith(RefPrefix, StringComparison.Ordinal))
            {
                return null;
            }

            var name = text[RefPrefix.Length..].Trim();
            var valid = name.StartsWith("refs/", StringComparison.Ordinal)
                && !name.Contains('\\', StringComparison.Ordinal)
                && !name.Contains(':', StringComparison.Ordinal)
                && Array.TrueForAll(name.Split('/'), segment => segment.Length > 0 && segment is not "." and not "..");
            return valid ? name : null;
        }

        // "absent" when no line names the ref; over MaxPackedRefsBytes the tree cannot be
        // verified, since a marker there would hide a move of the packed ref.
        private static async Task<string> PackedRefLineAsync(string path, string refName, CancellationToken ct)
        {
            FileStream stream;
            try
            {
                stream = new FileStream(path, ReadOptions);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return "packed:absent";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return "packed:unreadable";
            }

            await using (stream.ConfigureAwait(false))
            {
                if (stream.Length > MaxPackedRefsBytes)
                {
                    throw new TreeTooLargeException($"packed-refs is larger than {MaxPackedRefsBytes} bytes");
                }

                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
                var suffix = " " + refName;
                long read = 0;
                while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                {
                    read += line.Length + 1;
                    if (read > MaxPackedRefsBytes)
                    {
                        throw new TreeTooLargeException($"packed-refs is larger than {MaxPackedRefsBytes} bytes");
                    }

                    if (!line.StartsWith('#') && line.EndsWith(suffix, StringComparison.Ordinal))
                    {
                        return "packed:" + line;
                    }
                }
            }

            return "packed:absent";
        }

        // At most max bytes; a longer file cannot be verified (a marker for it would let
        // everything past the bound change unseen).
        private static async Task<GitFile> ReadBoundedAsync(string path, int max, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var stream = new FileStream(path, ReadOptions);
                await using (stream.ConfigureAwait(false))
                {
                    var bytes = new byte[max + 1];
                    var total = 0;
                    int read;
                    while (total < bytes.Length && (read = await stream.ReadAsync(bytes.AsMemory(total), ct).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                    }

                    if (total > max)
                    {
                        throw new TreeTooLargeException($"{Path.GetFileName(path)} in the git dir is larger than {max} bytes");
                    }

                    return new GitFile(bytes.AsSpan(0, total).ToArray(), null);
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return new GitFile(null, "absent");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new GitFile(null, "unreadable");
            }
        }

        private static string TryResolve(string baseDir, string path)
        {
            if (path.Length == 0 || path.Contains('\0', StringComparison.Ordinal))
            {
                return null;
            }

            try
            {
                return Path.GetFullPath(Path.Combine(baseDir, path));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
        }

        private static void AppendBytes(IncrementalHash hash, GitFile file)
            => AppendField(hash, file.Bytes is { } bytes ? Convert.ToHexString(SHA256.HashData(bytes)) : file.Marker);

        // NUL ends each field: no path, link target or marker can contain it, so two trees
        // never feed the hash the same bytes.
        private static void AppendField(IncrementalHash hash, string value)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(value));
            hash.AppendData([0]);
        }

        private readonly record struct GitFile(byte[] Bytes, string Marker);

        private sealed class Budget(int maxFiles, long maxBytes)
        {
            private int _files;
            private long _bytes;

            public int MaxFiles => maxFiles;

            public void SpendFile(long length)
            {
                if (++_files > maxFiles)
                {
                    throw new TreeTooLargeException($"working tree has more than {maxFiles} files");
                }

                if (_bytes + length > maxBytes)
                {
                    throw new TreeTooLargeException($"working tree has more than {maxBytes / (1024 * 1024)} MB of content");
                }
            }

            public void SpendBytes(int read)
            {
                _bytes += read;
                if (_bytes > maxBytes)
                {
                    throw new TreeTooLargeException($"working tree has more than {maxBytes / (1024 * 1024)} MB of content");
                }
            }
        }

        private sealed class TreeTooLargeException(string message) : Exception(message);
    }
}
