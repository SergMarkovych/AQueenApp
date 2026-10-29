using System.Diagnostics;
using AQueen.App.Business.Project;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.Project
{
    // AB#857: the New task dialog warns when the project's folder has uncommitted changes.
    // The probe runs real git in a temp repo. AB#850: the folder is agent-writable, so the
    // probe must not run a program its .git/config names; each planted payload writes a
    // marker, and plain `git status` is the control that proves the payload was armed.
    [TestClass]
    public class UncommittedChangesProbeTests
    {
        private readonly UncommittedChangesProbe _probe = new(NullLogger<UncommittedChangesProbe>.Instance);
        private string _root;
        private string _repo;
        private string _payloads;
        private string _marker;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-dirty-{Guid.NewGuid():N}");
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
        public async Task CleanRepo_HasNoUncommittedChanges()
        {
            // Arrange
            InitRepo(_repo);

            // Act
            var dirty = await ProbeAsync().ConfigureAwait(false);

            // Assert
            Assert.IsFalse(dirty);
        }

        [TestMethod]
        public async Task ModifiedTrackedFile_HasUncommittedChanges()
        {
            // Arrange
            InitRepo(_repo);
            await File.WriteAllTextAsync(Path.Combine(_repo, "src", "a.txt"), "changed\n").ConfigureAwait(false);

            // Act
            var dirty = await ProbeAsync().ConfigureAwait(false);

            // Assert
            Assert.IsTrue(dirty);
        }

        [TestMethod]
        public async Task UntrackedFile_HasUncommittedChanges()
        {
            // Arrange
            InitRepo(_repo);
            await File.WriteAllTextAsync(Path.Combine(_repo, "src", "new.txt"), "new\n").ConfigureAwait(false);

            // Act
            var dirty = await ProbeAsync().ConfigureAwait(false);

            // Assert
            Assert.IsTrue(dirty);
        }

        [TestMethod]
        public async Task FolderOutsideAnyGitWorkTree_IsUnknown()
        {
            // Act — _repo was never initialised, and the temp root is not inside a repo.
            var dirty = await ProbeAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNull(dirty);
        }

        [TestMethod]
        public async Task PlantedFsmonitor_ProbeDoesNotRunIt()
        {
            // Arrange
            InitRepo(_repo);
            Git(_repo, "config", "core.fsmonitor", Payload("fsmonitor", passThroughStdin: false, exitCode: 1));

            // Act
            var dirty = await ProbeAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(dirty);
            Assert.IsFalse(File.Exists(_marker), "the planted core.fsmonitor ran as the host");
            AssertPlainGitStatusRunsPayload();
        }

        [TestMethod]
        public async Task PlantedHooksPath_ProbeDoesNotRunIt()
        {
            // Arrange
            InitRepo(_repo);
            var hooks = Path.Combine(_payloads, "hooks");
            Directory.CreateDirectory(hooks);
            File.Move(Payload("post-index-change", passThroughStdin: false, exitCode: 0), Path.Combine(hooks, "post-index-change"));
            Git(_repo, "config", "core.hooksPath", ShellPath(hooks));
            MakeStatDirty(Path.Combine(_repo, "src", "a.txt"));

            // Act
            var dirty = await ProbeAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(dirty);
            Assert.IsFalse(File.Exists(_marker), "a hook under the planted core.hooksPath ran as the host");
            AssertPlainGitStatusRunsPayload();
        }

        [TestMethod]
        public async Task PlantedCleanFilter_ProbeDoesNotRunIt()
        {
            // Arrange
            await File.WriteAllTextAsync(Path.Combine(_repo, ".gitattributes"), "*.txt filter=evil\n").ConfigureAwait(false);
            InitRepo(_repo);
            Git(_repo, "config", "filter.evil.clean", Payload("filter", passThroughStdin: true, exitCode: 0));
            MakeStatDirty(Path.Combine(_repo, "src", "a.txt"));

            // Act
            var dirty = await ProbeAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(dirty);
            Assert.IsFalse(File.Exists(_marker), "the planted filter.evil.clean ran as the host");
            AssertPlainGitStatusRunsPayload();
        }

        private Task<bool?> ProbeAsync() => _probe.HasUncommittedChangesAsync(_repo, CancellationToken.None);

        // Control: the same tree under an unhardened `git status` does run the payload.
        private void AssertPlainGitStatusRunsPayload()
        {
            TryGit(_repo, "status", "--porcelain");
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

        private static void InitRepo(string dir)
        {
            if (!TryGit(dir, "--version"))
            {
                Assert.Inconclusive("git is not on PATH.");
            }

            Git(dir, "init", "-q");
            Git(dir, "add", "-A");
            Git(dir, "commit", "-q", "-m", "first");
        }

        private static void Git(string dir, params string[] args)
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
