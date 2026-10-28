using System.Diagnostics;
using AQueen.App.BackgroundTasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // ADR-0021 D3: the fingerprint a resume compares against. It must move on every change
    // a resumed run could trip over (an edit to a clean or an already-dirty file, a new or
    // ignored file) and stay put when nothing changed. AB#851: git is never asked, so an ignored
    // file is part of it and a commit that leaves every file as it was is not.
    [TestClass]
    public class WorkingTreeFingerprintTests
    {
        private readonly WorkingTreeFingerprint _fingerprint = new(NullLogger<WorkingTreeFingerprint>.Instance);
        private string _dir;

        [TestInitialize]
        public void Setup()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"aqueen-fp-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_dir, "src"));
            File.WriteAllText(Path.Combine(_dir, "src", "a.cs"), "class A {}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(_dir, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }

        [TestMethod]
        public async Task OutsideGit_UnchangedTree_SameFingerprint_AndAnEditChangesIt()
        {
            // Arrange
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            var unchanged = await FingerprintAsync().ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(_dir, "src", "a.cs"), "class A { int x; }").ConfigureAwait(false);
            var edited = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(before);
            Assert.AreEqual(before, unchanged);
            Assert.AreNotEqual(before, edited);
        }

        // SHOULD-FIX 1: the fingerprint is bounded. Past its file-count or byte cap it gives
        // up (null), which refuses a resume, instead of hashing an unbounded tree.
        [TestMethod]
        public async Task OutsideGit_MoreFilesThanTheCap_IsNotFingerprinted()
        {
            // Arrange
            var capped = new WorkingTreeFingerprint(NullLogger<WorkingTreeFingerprint>.Instance) { MaxFiles = 2 };
            await File.WriteAllTextAsync(Path.Combine(_dir, "src", "b.cs"), "b").ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(_dir, "src", "c.cs"), "c").ConfigureAwait(false);

            // Act + Assert
            Assert.IsNull(await capped.ComputeAsync(_dir, CancellationToken.None).ConfigureAwait(false));
        }

        [TestMethod]
        public async Task MoreBytesThanTheCap_IsNotFingerprinted()
        {
            // Arrange
            var capped = new WorkingTreeFingerprint(NullLogger<WorkingTreeFingerprint>.Instance) { MaxBytes = 16 };
            await File.WriteAllTextAsync(Path.Combine(_dir, "src", "big.log"), new string('x', 64)).ConfigureAwait(false);

            // Act + Assert
            Assert.IsNull(await capped.ComputeAsync(_dir, CancellationToken.None).ConfigureAwait(false));
        }

        [TestMethod]
        public async Task InGit_MoreChangedFilesThanTheCap_IsNotFingerprinted()
        {
            // Arrange
            InitRepo();
            var capped = new WorkingTreeFingerprint(NullLogger<WorkingTreeFingerprint>.Instance) { MaxFiles = 1 };
            await File.WriteAllTextAsync(Path.Combine(_dir, "src", "b.cs"), "b").ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(_dir, "src", "c.cs"), "c").ConfigureAwait(false);

            // Act + Assert
            Assert.IsNull(await capped.ComputeAsync(_dir, CancellationToken.None).ConfigureAwait(false));
        }

        [TestMethod]
        public async Task ACancelledFingerprint_Throws()
        {
            // Arrange
            using var cts = new CancellationTokenSource();
            await cts.CancelAsync().ConfigureAwait(false);

            // Act + Assert
            await Assert.ThrowsAsync<OperationCanceledException>(() => _fingerprint.ComputeAsync(_dir, cts.Token)).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task OutsideGit_BuildOutputIsIgnored()
        {
            // Arrange
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            Directory.CreateDirectory(Path.Combine(_dir, "bin"));
            await File.WriteAllTextAsync(Path.Combine(_dir, "bin", "out.dll"), "binary").ConfigureAwait(false);

            // Assert
            Assert.AreEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        [TestMethod]
        public async Task InGit_EveryKindOfChangeMovesIt_IncludingAnIgnoredFile_ButNotACommit()
        {
            // Arrange
            InitRepo();
            var clean = await FingerprintAsync().ConfigureAwait(false);

            // Act + Assert — each change is observed against the state before it.
            Assert.AreEqual(clean, await FingerprintAsync().ConfigureAwait(false), "nothing changed");

            await File.WriteAllTextAsync(Path.Combine(_dir, "ignored.log"), "noise").ConfigureAwait(false);
            var ignored = await FingerprintAsync().ConfigureAwait(false);
            Assert.AreNotEqual(clean, ignored, "a new gitignored file is drift by design");

            await File.WriteAllTextAsync(Path.Combine(_dir, "src", "a.cs"), "class A { int x; }").ConfigureAwait(false);
            var dirty = await FingerprintAsync().ConfigureAwait(false);
            Assert.AreNotEqual(ignored, dirty, "an edit to a tracked file");

            await File.WriteAllTextAsync(Path.Combine(_dir, "src", "a.cs"), "class A { int y; }").ConfigureAwait(false);
            var dirtier = await FingerprintAsync().ConfigureAwait(false);
            Assert.AreNotEqual(dirty, dirtier, "a second edit to an already-dirty file");

            await File.WriteAllTextAsync(Path.Combine(_dir, "src", "b.cs"), "class B {}").ConfigureAwait(false);
            var untracked = await FingerprintAsync().ConfigureAwait(false);
            Assert.AreNotEqual(dirtier, untracked, "a new untracked file");

            Git("add", "-A");
            Git("commit", "-q", "-m", "second");
            Assert.AreEqual(untracked, await FingerprintAsync().ConfigureAwait(false), "a commit leaves every file as it was");
        }

        private Task<string> FingerprintAsync() => _fingerprint.ComputeAsync(_dir, CancellationToken.None);

        private void InitRepo()
        {
            if (!TryGit("--version"))
            {
                Assert.Inconclusive("git is not on PATH.");
            }

            Git("init", "-q");
            File.WriteAllText(Path.Combine(_dir, ".gitignore"), "*.log\n");
            Git("add", "-A");
            Git("commit", "-q", "-m", "first");
        }

        private void Git(params string[] args)
        {
            if (!TryGit(args))
            {
                Assert.Fail($"git {string.Join(' ', args)} failed.");
            }
        }

        private bool TryGit(params string[] args)
        {
            var psi = new ProcessStartInfo("git") { WorkingDirectory = _dir, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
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
