using System.Diagnostics;
using AQueen.App.BackgroundTasks;
using AQueen.Tests.Engine;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#851: the working repo is agent-writable, so anything git consults to decide what
    // changed (index flags, info/exclude, .gitignore, core.worktree) can hide an edit from
    // it. The fingerprint is a walk of the working dir itself, so each of those edits must
    // still move it. The trade-off is deliberate: an edit to a gitignored file is drift.
    [TestClass]
    public class WorkingTreeFingerprintGitFreeTests
    {
        private readonly WorkingTreeFingerprint _fingerprint = new(NullLogger<WorkingTreeFingerprint>.Instance);
        private string _root;
        private string _repo;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-fp-gitfree-{Guid.NewGuid():N}");
            _repo = Path.Combine(_root, "repo");
            Directory.CreateDirectory(Path.Combine(_repo, "src"));
            File.WriteAllText(Path.Combine(_repo, "src", "a.txt"), "a\n");
            File.WriteAllText(Path.Combine(_repo, ".gitignore"), "*.log\n");
            File.WriteAllText(Path.Combine(_repo, "app.log"), "noise\n");
        }

        [TestCleanup]
        public void Cleanup()
        {
            DirectoryLinks.DeleteLinksUnder(_root);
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
        public async Task AssumeUnchangedEdit_ChangesTheFingerprint()
        {
            // Arrange
            InitRepo();
            Git("update-index", "--assume-unchanged", "src/a.txt");
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            await File.WriteAllTextAsync(Path.Combine(_repo, "src", "a.txt"), "b\n").ConfigureAwait(false);

            // Assert
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        [TestMethod]
        public async Task SkipWorktreeEdit_ChangesTheFingerprint()
        {
            // Arrange
            InitRepo();
            Git("update-index", "--skip-worktree", "src/a.txt");
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            await File.WriteAllTextAsync(Path.Combine(_repo, "src", "a.txt"), "b\n").ConfigureAwait(false);

            // Assert
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        [TestMethod]
        public async Task NewFileHiddenByInfoExclude_ChangesTheFingerprint()
        {
            // Arrange
            InitRepo();
            await File.AppendAllTextAsync(Path.Combine(_repo, ".git", "info", "exclude"), "src/hidden.txt\n").ConfigureAwait(false);
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            await File.WriteAllTextAsync(Path.Combine(_repo, "src", "hidden.txt"), "planted\n").ConfigureAwait(false);

            // Assert
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        // core.worktree points git at a decoy, so git reports the decoy, not the working dir.
        [TestMethod]
        public async Task CoreWorktreeRedirect_EditToTheRealTree_ChangesTheFingerprint()
        {
            // Arrange
            InitRepo();
            var decoy = Path.Combine(_root, "decoy");
            Directory.CreateDirectory(Path.Combine(decoy, "src"));
            await File.WriteAllTextAsync(Path.Combine(decoy, "src", "a.txt"), "a\n").ConfigureAwait(false);
            Git("config", "core.worktree", decoy.Replace('\\', '/'));
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            await File.WriteAllTextAsync(Path.Combine(_repo, "src", "a.txt"), "b\n").ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(before);
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        // Both targets hold the same content, so only the link itself tells them apart.
        [TestMethod]
        public async Task SymlinkOutsideTheTree_Retargeted_ChangesTheFingerprint()
        {
            // Arrange
            InitRepo();
            var first = OutsideDir("first");
            var second = OutsideDir("second");
            var link = Path.Combine(_repo, "ext");
            DirectoryLinks.CreateOrInconclusive(link, first);
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            Directory.Delete(link);
            DirectoryLinks.CreateOrInconclusive(link, second);

            // Assert
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        // The link is hashed as an entry; the walk never reads through it out of the tree.
        [TestMethod]
        public async Task SymlinkOutsideTheTree_TargetContentIsNotRead()
        {
            // Arrange
            var outside = OutsideDir("outside");
            DirectoryLinks.CreateOrInconclusive(Path.Combine(_repo, "ext"), outside);
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            await File.WriteAllTextAsync(Path.Combine(outside, "shared.txt"), "changed outside\n").ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(before);
            Assert.AreEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        [TestMethod]
        public async Task GitignoredFileEdit_IsDrift_ByDesign()
        {
            // Arrange
            InitRepo();
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            await File.WriteAllTextAsync(Path.Combine(_repo, "app.log"), "edited\n").ConfigureAwait(false);

            // Assert
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        [TestMethod]
        public async Task UnchangedTree_GivesAStableFingerprint()
        {
            // Arrange
            InitRepo();

            // Act
            var first = await FingerprintAsync().ConfigureAwait(false);
            var second = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(first);
            Assert.AreEqual(first, second);
        }

        [TestMethod]
        public async Task EditOnlyInsideABuildArtifactDir_IsIgnored()
        {
            // Arrange
            InitRepo();
            Directory.CreateDirectory(Path.Combine(_repo, "src", "obj"));
            await File.WriteAllTextAsync(Path.Combine(_repo, "src", "obj", "out.dll"), "one").ConfigureAwait(false);
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            await File.WriteAllTextAsync(Path.Combine(_repo, "src", "obj", "out.dll"), "two").ConfigureAwait(false);

            // Assert
            Assert.AreEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        // BuildArtifactDirs names directories; a file that happens to share a name (a root
        // `build` script) is content a resumed run can execute.
        [TestMethod]
        public async Task EditToAFileNamedLikeABuildArtifactDir_ChangesTheFingerprint()
        {
            // Arrange
            await File.WriteAllTextAsync(Path.Combine(_repo, "build"), "#!/bin/sh\necho ok\n").ConfigureAwait(false);
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            await File.WriteAllTextAsync(Path.Combine(_repo, "build"), "#!/bin/sh\necho planted\n").ConfigureAwait(false);

            // Assert
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        // The old 5,000-file cap refused ordinary repos once every tree went through the walk.
        [TestMethod]
        public async Task TreeOfSixThousandFiles_IsFingerprinted()
        {
            // Arrange
            for (var d = 0; d < 60; d++)
            {
                var dir = Path.Combine(_repo, "many", d.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Directory.CreateDirectory(dir);
                for (var f = 0; f < 100; f++)
                {
                    await File.WriteAllTextAsync(Path.Combine(dir, $"f{f}.txt"), "x").ConfigureAwait(false);
                }
            }

            // Act
            var fingerprint = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(fingerprint);
        }

        // Later Ship/commit steps act on HEAD, so a branch move with identical files is drift.
        [TestMethod]
        public async Task NewBranchAtTheSameCommit_ChangesTheFingerprint()
        {
            // Arrange
            InitRepo();
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            Git("checkout", "-q", "-b", "other");

            // Assert
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        [TestMethod]
        public async Task HeadMovedToAnotherCommitWithIdenticalFiles_ChangesTheFingerprint()
        {
            // Arrange
            InitRepo();
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            Git("commit", "-q", "--allow-empty", "-m", "same files");

            // Assert
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        // With no loose ref file, the branch tip is its packed-refs line.
        [TestMethod]
        public async Task PackedBranchMovedWithIdenticalFiles_ChangesTheFingerprint()
        {
            // Arrange
            InitRepo();
            Git("pack-refs", "--all");
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            Git("commit", "-q", "--allow-empty", "-m", "same files");
            Git("pack-refs", "--all");

            // Assert
            Assert.IsFalse(Directory.EnumerateFiles(Path.Combine(_repo, ".git", "refs", "heads")).Any(), "control: the branch must be packed");
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        // A linked worktree's .git is a `gitdir:` file, and its branch lives in the common dir.
        [TestMethod]
        public async Task LinkedWorktreeCommitWithIdenticalFiles_ChangesTheFingerprint()
        {
            // Arrange
            InitRepo();
            var linked = Path.Combine(_root, "linked");
            Git("worktree", "add", "-q", "-b", "linked", linked.Replace('\\', '/'));
            var before = await _fingerprint.ComputeAsync(linked, CancellationToken.None).ConfigureAwait(false);

            // Act
            GitIn(linked, "commit", "-q", "--allow-empty", "-m", "same files");

            // Assert
            Assert.IsNotNull(before);
            Assert.AreNotEqual(before, await _fingerprint.ComputeAsync(linked, CancellationToken.None).ConfigureAwait(false));
        }

        private Task<string> FingerprintAsync() => _fingerprint.ComputeAsync(_repo, CancellationToken.None);

        private string OutsideDir(string name)
        {
            var dir = Path.Combine(_root, name);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "shared.txt"), "same\n");
            return dir;
        }

        private void InitRepo()
        {
            if (!TryGit("--version"))
            {
                Assert.Inconclusive("git is not on PATH.");
            }

            Git("init", "-q");
            Git("add", "-A");
            Git("commit", "-q", "-m", "first");
        }

        private void Git(params string[] args) => GitIn(_repo, args);

        private static void GitIn(string dir, params string[] args)
        {
            if (!TryGitIn(dir, args))
            {
                Assert.Fail($"git {string.Join(' ', args)} failed in {dir}.");
            }
        }

        private bool TryGit(params string[] args) => TryGitIn(_repo, args);

        private static bool TryGitIn(string dir, params string[] args)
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
