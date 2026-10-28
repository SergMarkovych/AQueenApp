using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Persistence;
using AQueen.Tests.TestBase;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.Run
{
    // ADR-0025 Ship tests: a throwaway git repo and a finished run whose compensation log and
    // ledger record the edits it made, exactly as IdeAnt records them (before-image first,
    // then the write with its reported sha256).
    internal sealed class ShipTestRepo : IDisposable
    {
        public ShipTestRepo()
        {
            Root = Path.Combine(Path.GetTempPath(), $"aqueen-ship-{Guid.NewGuid():N}");
            Repo = Path.Combine(Root, "repo");
            Payloads = Path.Combine(Root, "payloads");
            Marker = Path.Combine(Root, "marker.txt");
            Directory.CreateDirectory(Path.Combine(Repo, "src"));
            Directory.CreateDirectory(Payloads);
        }

        public string Root { get; }

        public string Repo { get; }

        public string Payloads { get; }

        public string Marker { get; }

        public string PathOf(string relative) => Path.Combine(Repo, relative.Replace('/', Path.DirectorySeparatorChar));

        public void Write(string relative, string content) => WriteBytes(relative, Encoding.UTF8.GetBytes(content));

        public void WriteBytes(string relative, byte[] bytes)
        {
            var full = PathOf(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            File.WriteAllBytes(full, bytes);
        }

        public string Read(string relative) => File.ReadAllText(PathOf(relative));

        // git init + one commit of everything written so far, on branch main.
        public void Init()
        {
            if (!TryGit(Repo, "--version"))
            {
                Assert.Inconclusive("git is not on PATH.");
            }

            Git("init", "-q", "-b", "main");
            Git("add", "-A");
            Git("commit", "-q", "-m", "first");
        }

        // A finished run on `index` whose ant applied `edits` (path, new content) in order.
        public async Task<string> FinishedRunAsync(IRunIndex index, RunStore store, string goal, params (string Path, string Content)[] edits)
        {
            ArgumentNullException.ThrowIfNull(index);
            ArgumentNullException.ThrowIfNull(store);
            var record = index.Register(goal, Repo);
            var runId = Ulid.Parse(record.RunId);
            Assert.IsTrue(index.MarkRunning(record.RunId));

            var step = 1;
            foreach (var (path, content) in edits)
            {
                await ApplyEditAsync(store, runId, step++, path, content).ConfigureAwait(false);
            }

            Assert.IsTrue(index.Complete(record.RunId, LedgerEntries.Outcome(runId, AQueen.Types.Enums.OutcomeResult.Success)));
            return record.RunId;
        }

        // kind: EditFile (the default) or CreateFile (AB#867), recorded with that action's input.
        public async Task ApplyEditAsync(RunStore store, Ulid runId, int step, string path, string content, ActionKind kind = ActionKind.EditFile)
        {
            ArgumentNullException.ThrowIfNull(store);
            var full = PathOf(path);
            var existed = File.Exists(full);
            var before = existed ? await File.ReadAllBytesAsync(full).ConfigureAwait(false) : null;
            await store.AppendCompensationAsync(
                new CompensationEntry(runId, step, path, before is null ? null : Convert.ToBase64String(before), existed, DateTimeOffset.UtcNow),
                CancellationToken.None).ConfigureAwait(false);

            var bytes = Encoding.UTF8.GetBytes(content);
            WriteBytes(path, bytes);

            var input = kind == ActionKind.CreateFile
                ? JsonSerializer.SerializeToElement(new JsonObject { ["path"] = path, ["content"] = content })
                : JsonSerializer.SerializeToElement(new JsonObject
                {
                    ["path"] = path,
                    ["oldContent"] = before is null ? string.Empty : Encoding.UTF8.GetString(before),
                    ["newContent"] = content,
                });
            var output = JsonSerializer.SerializeToElement(new JsonObject
            {
                ["bytesWritten"] = bytes.Length,
                ["sha256"] = FileEditing.ContentSha256(bytes),
            });
            var entry = LedgerEntries.For(runId, step) with
            {
                ChosenAction = new AgentAction(kind, input),
                ActualResult = new ActionResult(ActionResultStatus.Ok, output, null, 0),
            };
            await store.AppendLedgerEntryAsync(entry, CancellationToken.None).ConfigureAwait(false);
        }

        // A shell script that appends to the marker; a filter also passes stdin through.
        public string Payload(string name, bool passThroughStdin, int exitCode)
        {
            var path = Path.Combine(Payloads, $"{name}-{Guid.NewGuid():N}.sh");
            var body = $"#!/bin/sh\necho ran >> '{ShellPath(Marker)}'\n" + (passThroughStdin ? "cat\n" : string.Empty) + $"exit {exitCode}\n";
            File.WriteAllText(path, body);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            return ShellPath(path);
        }

        // A hooks directory where every hook Keep or Discard could fire is the payload.
        public string HooksDirectory()
        {
            var hooks = Path.Combine(Payloads, "hooks");
            Directory.CreateDirectory(hooks);
            foreach (var hook in new[] { "pre-commit", "prepare-commit-msg", "commit-msg", "post-commit", "post-checkout", "reference-transaction", "post-index-change" })
            {
                File.Move(Payload(hook, passThroughStdin: false, exitCode: 0), Path.Combine(hooks, hook));
            }

            return ShellPath(hooks);
        }

        public static string ShellPath(string path) => path.Replace('\\', '/');

        public void Git(params string[] args)
        {
            if (!TryGit(Repo, args))
            {
                Assert.Fail($"git {string.Join(' ', args)} failed in {Repo}.");
            }
        }

        // Trailing newline dropped; leading spaces kept (porcelain status starts with one).
        public string GitOut(params string[] args) => RunGit(Repo, args).Output.TrimEnd();

        public bool TryGit(string dir, params string[] args) => RunGit(dir, args).ExitCode == 0;

        // Plain git, as the owner runs it: repo config (hooks, fsmonitor, filters, signing)
        // applies. Only an identity is supplied, since the temp repo has none.
        public static (int ExitCode, string Output) RunGit(string dir, params string[] args)
        {
            var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("user.email=test@example.invalid");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("user.name=test");
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            try
            {
                using var process = Process.Start(psi);
                var output = process.StandardOutput.ReadToEnd();
                process.StandardError.ReadToEnd();
                process.WaitForExit();
                return (process.ExitCode, output);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return (-1, string.Empty);
            }
        }

        public void Dispose()
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort temp cleanup.
            }
        }
    }
}
