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
    // them) is skipped.
    //
    // AB#851: git is never asked. The working dir is agent-writable, and everything git
    // consults to decide what changed (index flags such as assume-unchanged and
    // skip-worktree, .gitignore, info/exclude, core.worktree and gitdir pointers, a config
    // rewritten between two git calls) can hide an edit from it. So a gitignored file is
    // part of the fingerprint: editing one refuses a resume. A commit that leaves every
    // file as it was does not.
    //
    // Bounded: the work runs while a resume holds the pause gate and inside the inbox loop,
    // so past MaxFiles entries or MaxBytes of content to hash it gives up and returns null
    // (the tree is too large to verify, which refuses the resume). Cancellation is honoured.
    // Singleton: stateless.
    public sealed class WorkingTreeFingerprint(ILogger<WorkingTreeFingerprint> logger) : IWorkingTreeFingerprint
    {
        public const int DefaultMaxFiles = 5_000;

        public const long DefaultMaxBytes = 50L * 1024 * 1024;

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
                return await TreeFingerprintAsync(workingDir, budget, ct).ConfigureAwait(false);
            }
            catch (TreeTooLargeException ex)
            {
                logger.LogWarning("The working tree of {WorkingDir} is too large to fingerprint: {Reason}.", workingDir, ex.Message);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "The working tree of {WorkingDir} could not be fingerprinted.", workingDir);
                return null;
            }
        }

        // NUL separates the fields: no path or link target can contain it, so two trees
        // never serialise to the same text.
        private static async Task<string> TreeFingerprintAsync(string workingDir, Budget budget, CancellationToken ct)
        {
            // The walk stops one entry past the cap, so an oversized tree is never listed in full.
            if (!WorkingTree.TryEnumerate(workingDir, out var entries, budget.MaxFiles))
            {
                throw new TreeTooLargeException($"more than {budget.MaxFiles} files");
            }

            var text = new StringBuilder("tree\0");
            foreach (var entry in entries.OrderBy(e => e.RelativePath, StringComparer.Ordinal))
            {
                text.Append(entry.RelativePath).Append('\0');
                text.Append(entry.LinkTarget is { } target
                        ? "link:" + target
                        : await ContentHashAsync(entry.FullPath, budget, ct).ConfigureAwait(false))
                    .Append('\0');
            }

            return Sha256(text.ToString());
        }

        // Each hashed file spends one of the file budget and its length of the byte budget,
        // checked before it is read.
        private static async Task<string> ContentHashAsync(string path, Budget budget, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var file = new FileInfo(path);
            budget.Spend(file.Exists ? file.Length : 0);
            if (!file.Exists)
            {
                return Directory.Exists(path) ? "dir" : "absent";
            }

            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
            await using (stream.ConfigureAwait(false))
            {
                return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
            }
        }

        private sealed class Budget(int maxFiles, long maxBytes)
        {
            private int _files;
            private long _bytes;

            public int MaxFiles => maxFiles;

            public void Spend(long bytes)
            {
                if (++_files > maxFiles)
                {
                    throw new TreeTooLargeException($"more than {maxFiles} files");
                }

                _bytes += bytes;
                if (_bytes > maxBytes)
                {
                    throw new TreeTooLargeException($"more than {maxBytes / (1024 * 1024)} MB of content");
                }
            }
        }

        private sealed class TreeTooLargeException(string message) : Exception(message);

        private static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
