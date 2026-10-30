using System.Diagnostics;
using AQueen.App.BackgroundTasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#850: the working repo is agent-writable, so its .git/config can name programs
    // git runs (fsmonitor, hooks, filter drivers). Fingerprinting the tree must not run
    // any of them. Each test plants a payload that writes a marker file, fingerprints
    // (AB#851: a git-free walk, so no git runs at all), asserts no marker, then runs plain
    // git status as a control to prove the payload was armed (so a pass is never a dud plant).
    [TestClass]
    public class WorkingTreeFingerprintHostGitTests
    {
        private readonly WorkingTreeFingerprint _fingerprint = new(NullLogger<WorkingTreeFingerprint>.Instance);
        private string _root;
        private string _repo;
        private string _payloads;
        private string _marker;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-hostgit-{Guid.NewGuid():N}");
            _repo = Path.Combine(_root, "repo");
            _payloads = Path.Combine(_root, "payloads");
            _marker = Path.Combine(_root, "marker.txt");
            Directory.CreateDirectory(Path.Combine(_repo, "src"));
            Directory.CreateDirectory(_payloads);
            File.WriteAllText(Path.Combine(_repo, "src", "a.txt"), "a\n");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }

        [TestMethod]
        public async Task PlantedFsmonitor_FingerprintDoesNotRunIt()
        {
            // Arrange
            InitRepo(_repo);
            Git(_repo, "config", "core.fsmonitor", Payload("fsmonitor", passThroughStdin: false, exitCode: 1));

            // Act
            var fingerprint = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(fingerprint);
            Assert.IsFalse(File.Exists(_marker), "the planted core.fsmonitor ran as the host");
            AssertPlainGitStatusRunsPayload(_repo);
        }

        // AB#879: a hooksPath outside the tree refuses the resume, so the hooks sit in the
        // tree, where the fingerprint hashes them and the whole walk runs.
        [TestMethod]
        public async Task PlantedHooksPath_FingerprintDoesNotRunIt()
        {
            // Arrange
            InitRepo(_repo);
            var hooks = Path.Combine(_repo, ".hooks");
            Directory.CreateDirectory(hooks);
            File.Move(Payload("post-index-change", passThroughStdin: false, exitCode: 0), Path.Combine(hooks, "post-index-change"));
            Git(_repo, "config", "core.hooksPath", ShellPath(hooks));
            MakeStatDirty(Path.Combine(_repo, "src", "a.txt"));

            // Act
            var fingerprint = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(fingerprint);
            Assert.IsFalse(File.Exists(_marker), "a hook under the planted core.hooksPath ran as the host");
            AssertPlainGitStatusRunsPayload(_repo);
        }

        // git status hashes a stat-dirty tracked file through its clean (or process)
        // filter, so a planted driver runs even though status never diffs.
        [TestMethod]
        [DataRow("clean")]
        [DataRow("process")]
        public async Task PlantedFilterDriver_FingerprintDoesNotRunIt(string key)
        {
            // Arrange
            await File.WriteAllTextAsync(Path.Combine(_repo, ".gitattributes"), "*.txt filter=evil\n").ConfigureAwait(false);
            InitRepo(_repo);
            Git(_repo, "config", $"filter.evil.{key}", Payload("filter", passThroughStdin: true, exitCode: 0));
            MakeStatDirty(Path.Combine(_repo, "src", "a.txt"));

            // Act
            var fingerprint = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(fingerprint);
            Assert.IsFalse(File.Exists(_marker), $"the planted filter.evil.{key} ran as the host");
            AssertPlainGitStatusRunsPayload(_repo);
        }

        // A submodule is statused by a child git that reads the submodule's own config,
        // whose filter names the host never neutralised.
        [TestMethod]
        public async Task PlantedSubmoduleFilterDriver_FingerprintDoesNotRunIt()
        {
            // Arrange
            var source = Path.Combine(_root, "source");
            Directory.CreateDirectory(source);
            await File.WriteAllTextAsync(Path.Combine(source, ".gitattributes"), "*.txt filter=subevil\n").ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(source, "s.txt"), "s\n").ConfigureAwait(false);
            InitRepo(source);
            InitRepo(_repo);
            Git(_repo, "-c", "protocol.file.allow=always", "submodule", "add", "-q", ShellPath(source), "sub");
            Git(_repo, "commit", "-q", "-m", "submodule");
            var submodule = Path.Combine(_repo, "sub");
            Git(submodule, "config", "filter.subevil.clean", Payload("filter", passThroughStdin: true, exitCode: 0));
            MakeStatDirty(Path.Combine(submodule, "s.txt"));

            // Act
            var fingerprint = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(fingerprint);
            Assert.IsFalse(File.Exists(_marker), "the submodule's planted filter ran as the host");
            AssertPlainGitStatusRunsPayload(_repo);
        }

        private Task<string> FingerprintAsync() => _fingerprint.ComputeAsync(_repo, CancellationToken.None);

        // Control: the same tree under an unhardened `git status` does run the payload.
        private void AssertPlainGitStatusRunsPayload(string repo)
        {
            TryGit(repo, "status", "--porcelain");
            Assert.IsTrue(File.Exists(_marker), "control: the planted payload never runs, so the test proves nothing");
        }

        // A shell script that appends to the marker; a filter also passes stdin through.
        private string Payload(string name, bool passThroughStdin, int exitCode)
        {
            var path = Path.Combine(_payloads, $"{name}-{Guid.NewGuid():N}.sh");
            var body = $"#!/bin/sh\necho ran >> '{ShellPath(_marker)}'\n" + (passThroughStdin ? "cat\n" : string.Empty) + $"exit {exitCode}\n";
            File.WriteAllText(path, body);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            return ShellPath(path);
        }

        private static string ShellPath(string path) => path.Replace('\\', '/');

        // A later mtime than the index records, so status must re-read the file.
        private static void MakeStatDirty(string path)
            => File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));

        private void InitRepo(string dir)
        {
            if (!TryGit(dir, "--version"))
            {
                Assert.Inconclusive("git is not on PATH.");
            }

            Git(dir, "init", "-q");
            Git(dir, "add", "-A");
            Git(dir, "commit", "-q", "-m", "first");
        }

        private void Git(string dir, params string[] args)
        {
            if (!TryGit(dir, args))
            {
                Assert.Fail($"git {string.Join(' ', args)} failed in {dir}.");
            }
        }

        private static bool TryGit(string dir, params string[] args)
        {
            var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("user.email=test@example.invalid");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("user.name=test");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("commit.gpgsign=false");
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            try
            {
                using var process = Process.Start(psi);
                process.StandardOutput.ReadToEnd();
                process.StandardError.ReadToEnd();
                process.WaitForExit();
                return process.ExitCode == 0;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return false;
            }
        }
    }
}
