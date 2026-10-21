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
    // Singleton: stateless.
    public sealed class WorkingTreeFingerprint(ILogger<WorkingTreeFingerprint> logger) : IWorkingTreeFingerprint
    {
        internal static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(30);

        public async Task<string> ComputeAsync(string workingDir, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(workingDir) || !Directory.Exists(workingDir))
            {
                return null;
            }

            try
            {
                return await GitFingerprintAsync(workingDir, ct).ConfigureAwait(false) ?? TreeFingerprint(workingDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
            {
                logger.LogWarning(ex, "The working tree of {WorkingDir} could not be fingerprinted.", workingDir);
                return null;
            }
        }

        // Null when the dir is not inside a git work tree with a commit (or git is missing).
        private static async Task<string> GitFingerprintAsync(string workingDir, CancellationToken ct)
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
                    text.Append(ContentHash(Path.Combine(topLevel, record[3..]))).Append('\n');
                }

                // A rename or copy is followed by its source path, which is not a record.
                if (record.Length > 1 && (record[0] is 'R' or 'C' || record[1] is 'R' or 'C'))
                {
                    i++;
                }
            }

            return Sha256(text.ToString());
        }

        private static string TreeFingerprint(string workingDir)
        {
            if (!WorkingTree.TryEnumerate(workingDir, out var entries))
            {
                throw new InvalidOperationException($"The working tree under {workingDir} is too large to fingerprint.");
            }

            var text = new StringBuilder("tree\n");
            foreach (var entry in entries.OrderBy(e => e.RelativePath, StringComparer.Ordinal))
            {
                text.Append(entry.RelativePath).Append('\n');
                text.Append(entry.LinkTarget is { } target ? "link:" + target : ContentHash(entry.FullPath)).Append('\n');
            }

            return Sha256(text.ToString());
        }

        private static string ContentHash(string path)
        {
            if (path is null || !File.Exists(path))
            {
                return Directory.Exists(path) ? "dir" : "absent";
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(stream));
        }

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
