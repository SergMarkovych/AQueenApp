using System.ComponentModel;
using System.Diagnostics;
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

    // In a git work tree: HEAD, plus every path `git status` reports under the working dir
    // (staged, unstaged, untracked; ignored files are not part of it) with a hash of its
    // current content, so a second edit to an already-dirty file still changes it. Outside
    // git: every file WorkingTree walks (build output skipped) with a hash of its content.
    // Gitignored files are outside the fingerprint, so a change to one never refuses a resume.
    //
    // Bounded: the work runs while a resume holds the pause gate and inside the inbox loop,
    // so past MaxFiles paths or MaxBytes of content to hash it gives up and returns null
    // (the tree is too large to verify, which refuses the resume). Cancellation is honoured.
    // Singleton: stateless.
    public sealed class WorkingTreeFingerprint(ILogger<WorkingTreeFingerprint> logger) : IWorkingTreeFingerprint
    {
        internal static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(30);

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
                return await GitFingerprintAsync(workingDir, budget, ct).ConfigureAwait(false)
                    ?? await TreeFingerprintAsync(workingDir, budget, ct).ConfigureAwait(false);
            }
            catch (TreeTooLargeException ex)
            {
                logger.LogWarning("The working tree of {WorkingDir} is too large to fingerprint: {Reason}.", workingDir, ex.Message);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
            {
                logger.LogWarning(ex, "The working tree of {WorkingDir} could not be fingerprinted.", workingDir);
                return null;
            }
        }

        // Null when the dir is not inside a git work tree with a commit (or git is missing).
        private static async Task<string> GitFingerprintAsync(string workingDir, Budget budget, CancellationToken ct)
        {
            var revParse = await RunGitAsync(workingDir, ["rev-parse", "--show-toplevel", "--verify", "HEAD"], ct).ConfigureAwait(false);
            if (revParse is null)
            {
                return null;
            }

            var lines = revParse.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (lines.Length != 2)
            {
                return null;
            }

            var (topLevel, head) = (lines[0], lines[1]);
            var status = await RunGitAsync(
                    workingDir,
                    ["--no-optional-locks", "status", "--porcelain=v1", "-z", "--untracked-files=all", "--", "."],
                    ct)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException("git status failed in a git work tree.");

            var text = new StringBuilder("git\n").Append(head).Append('\n');
            var records = status.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < records.Length; i++)
            {
                var record = records[i];
                text.Append(record).Append('\n');
                if (record.Length > 3)
                {
                    text.Append(await ContentHashAsync(Path.Combine(topLevel, record[3..]), budget, ct).ConfigureAwait(false)).Append('\n');
                }

                // A rename or copy is followed by its source path, which is not a record.
                if (record.Length > 1 && (record[0] is 'R' or 'C' || record[1] is 'R' or 'C'))
                {
                    i++;
                }
            }

            return Sha256(text.ToString());
        }

        private static async Task<string> TreeFingerprintAsync(string workingDir, Budget budget, CancellationToken ct)
        {
            // The walk stops one entry past the cap, so an oversized tree is never listed in full.
            if (!WorkingTree.TryEnumerate(workingDir, out var entries, budget.MaxFiles))
            {
                throw new TreeTooLargeException($"more than {budget.MaxFiles} files");
            }

            var text = new StringBuilder("tree\n");
            foreach (var entry in entries.OrderBy(e => e.RelativePath, StringComparer.Ordinal))
            {
                text.Append(entry.RelativePath).Append('\n');
                text.Append(entry.LinkTarget is { } target
                        ? "link:" + target
                        : await ContentHashAsync(entry.FullPath, budget, ct).ConfigureAwait(false))
                    .Append('\n');
            }

            return Sha256(text.ToString());
        }

        // Each hashed file spends one of the file budget and its length of the byte budget,
        // checked before it is read.
        private static async Task<string> ContentHashAsync(string path, Budget budget, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            budget.Spend(path is not null && File.Exists(path) ? new FileInfo(path).Length : 0);
            if (path is null || !File.Exists(path))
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
                    throw new TreeTooLargeException($"more than {maxFiles} changed files");
                }

                _bytes += bytes;
                if (_bytes > maxBytes)
                {
                    throw new TreeTooLargeException($"more than {maxBytes / (1024 * 1024)} MB of changed content");
                }
            }
        }

        private sealed class TreeTooLargeException(string message) : Exception(message);

        private static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        // Stdout of a git command that exited 0, else null. No shell; the host's secrets are
        // scrubbed from git's environment as for every child the runtime starts.
        private static async Task<string> RunGitAsync(string workingDir, string[] arguments, CancellationToken ct)
        {
            var psi = new ProcessStartInfo("git")
            {
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            foreach (var argument in arguments)
            {
                psi.ArgumentList.Add(argument);
            }

            ChildEnvironment.Scrub(psi.Environment);
            psi.Environment["GIT_OPTIONAL_LOCKS"] = "0";

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(GitTimeout);
            using var process = new Process { StartInfo = psi };
            try
            {
                process.Start();
            }
            catch (Win32Exception)
            {
                return null;
            }

            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                var output = await stdout.ConfigureAwait(false);
                await stderr.ConfigureAwait(false);
                return process.ExitCode == 0 ? output : null;
            }
            catch (OperationCanceledException)
            {
                Kill(process);
                if (ct.IsCancellationRequested)
                {
                    throw;
                }

                throw new InvalidOperationException($"git {arguments[0]} did not finish within {GitTimeout}.");
            }
        }

        private static void Kill(Process process)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // It exited meanwhile.
            }
        }
    }
}
