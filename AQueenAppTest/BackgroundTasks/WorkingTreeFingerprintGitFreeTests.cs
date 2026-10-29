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
    // The git dir's own files (HEAD, refs, packed-refs, reftable, index) are hashed too, and
    // a link out of the tree, into build output or anywhere in the git dir refuses.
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

        // A link out of the tree, or into build output the walk skips, hides content the
        // fingerprint never reads, so the tree cannot be verified.
        [TestMethod]
        public async Task DirectoryLinkOutsideTheTree_RefusesTheResume()
        {
            // Arrange
            var outside = OutsideDir("lib");
            DirectoryLinks.CreateOrInconclusive(Path.Combine(_repo, "src", "Lib"), outside);

            // Act
            var fingerprint = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNull(fingerprint);
        }

        [TestMethod]
        public async Task FileLinkIntoBuildOutput_RefusesTheResume()
        {
            // Arrange
            Directory.CreateDirectory(Path.Combine(_repo, "bin"));
            await File.WriteAllTextAsync(Path.Combine(_repo, "bin", "Foo.cs"), "class Foo {}").ConfigureAwait(false);
            try
            {
                File.CreateSymbolicLink(Path.Combine(_repo, "Foo.cs"), Path.Combine(_repo, "bin", "Foo.cs"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                Assert.Inconclusive($"file symlink could not be created here: {ex.GetType().Name}");
            }

            // Act
            var fingerprint = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNull(fingerprint);
        }

        [TestMethod]
        public async Task DirectoryLinkIntoBuildOutput_RefusesTheResume()
        {
            // Arrange
            Directory.CreateDirectory(Path.Combine(_repo, "obj"));
            DirectoryLinks.CreateOrInconclusive(Path.Combine(_repo, "src", "gen"), Path.Combine(_repo, "obj"));

            // Act
            var fingerprint = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNull(fingerprint);
        }

        // A link that stays inside the walked tree is recorded, and its target is hashed
        // at its own path, so an edit through it still moves the fingerprint.
        [TestMethod]
        public async Task DirectoryLinkInsideTheTree_IsFingerprinted_AndAnEditThroughItMovesIt()
        {
            // Arrange
            DirectoryLinks.CreateOrInconclusive(Path.Combine(_repo, "alias"), Path.Combine(_repo, "src"));
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            await File.WriteAllTextAsync(Path.Combine(_repo, "alias", "a.txt"), "b\n").ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(before);
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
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

        // An unreadable HEAD is not a fixed marker: the ref it names could then move unseen.
        [TestMethod]
        public async Task UnreadableHead_ThenBranchMoved_RefusesTheResume()
        {
            // Arrange
            InitRepo();
            var refPath = Path.Combine(_repo, ".git", BranchRef().Replace('/', Path.DirectorySeparatorChar));
            var first = await File.ReadAllTextAsync(refPath).ConfigureAwait(false);
            Git("commit", "-q", "--allow-empty", "-m", "second");
            var second = await File.ReadAllTextAsync(refPath).ConfigureAwait(false);
            await File.WriteAllTextAsync(refPath, first).ConfigureAwait(false);
            string after;
            using (new FileStream(Path.Combine(_repo, ".git", "HEAD"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                _ = await FingerprintAsync().ConfigureAwait(false);

                // Act
                await File.WriteAllTextAsync(refPath, second).ConfigureAwait(false);
                after = await FingerprintAsync().ConfigureAwait(false);
            }

            // Assert
            Assert.IsNull(after);
        }

        // A reader that takes the first matching line misses a second one appended after it.
        [TestMethod]
        public async Task DuplicatePackedRefsLineAppended_ChangesTheFingerprint()
        {
            // Arrange
            InitRepo();
            Git("commit", "-q", "--allow-empty", "-m", "second");
            var other = GitOutput("rev-parse", "HEAD~1");
            Git("pack-refs", "--all");
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            await File.AppendAllTextAsync(Path.Combine(_repo, ".git", "packed-refs"), $"{other} {BranchRef()}\n").ConfigureAwait(false);

            // Assert
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        [TestMethod]
        public async Task ReftableTableSwapped_WithTablesListRestored_ChangesTheFingerprint()
        {
            // Arrange
            if (!TryGit("init", "-q", "--ref-format=reftable"))
            {
                Assert.Inconclusive("the local git cannot create reftable repositories.");
            }

            Git("add", "-A");
            Git("commit", "-q", "-m", "first");
            var reftable = Path.Combine(_repo, ".git", "reftable");
            var list = Path.Combine(reftable, "tables.list");
            Assert.IsTrue(File.Exists(list), "control: the repository must use reftable");
            var listBefore = await File.ReadAllBytesAsync(list).ConfigureAwait(false);
            var firstTable = Path.Combine(reftable, (await File.ReadAllLinesAsync(list).ConfigureAwait(false))[0]);
            var before = await FingerprintAsync().ConfigureAwait(false);
            Git("commit", "-q", "--allow-empty", "-m", "second");
            var newest = Path.Combine(reftable, (await File.ReadAllLinesAsync(list).ConfigureAwait(false))[^1]);
            var swapped = await File.ReadAllBytesAsync(newest).ConfigureAwait(false);

            // Act
            if (File.Exists(firstTable))
            {
                File.SetAttributes(firstTable, FileAttributes.Normal);
            }

            await File.WriteAllBytesAsync(firstTable, swapped).ConfigureAwait(false);
            File.SetAttributes(list, FileAttributes.Normal);
            await File.WriteAllBytesAsync(list, listBefore).ConfigureAwait(false);

            // Assert
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        // The index, not the file, is what a later commit ships.
        [TestMethod]
        public async Task IndexEntryRepointed_UnderSkipWorktree_ChangesTheFingerprint()
        {
            // Arrange
            InitRepo();
            var blob = GitOutput("rev-parse", "HEAD:.gitignore");
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            Git("update-index", "--cacheinfo", $"100644,{blob},src/a.txt");
            Git("update-index", "--skip-worktree", "src/a.txt");

            // Assert
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        [TestMethod]
        public async Task LinkInsideTheGitDir_RefusesTheResume()
        {
            // Arrange
            InitRepo();
            DirectoryLinks.CreateOrInconclusive(Path.Combine(_repo, ".git", "refs", "ext"), OutsideDir("refs-elsewhere"));

            // Act
            var fingerprint = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNull(fingerprint);
        }

        // Another worktree's own state (its HEAD, index, reflog under worktrees/<name>) does
        // not change what this worktree resolves, builds or commits.
        [TestMethod]
        public async Task SiblingWorktreeDetachedCommit_DoesNotChangeTheFingerprint()
        {
            // Arrange
            InitRepo();
            var self = LinkedWorktree("self", "-b", "self");
            var sibling = LinkedWorktree("sibling", "--detach");
            var before = await _fingerprint.ComputeAsync(self, CancellationToken.None).ConfigureAwait(false);

            // Act
            GitIn(sibling, "commit", "-q", "--allow-empty", "-m", "sibling work");

            // Assert
            Assert.IsNotNull(before);
            Assert.AreEqual(before, await _fingerprint.ComputeAsync(self, CancellationToken.None).ConfigureAwait(false));
        }

        // Another worktree's branch is not the one this worktree's HEAD resolves through.
        [TestMethod]
        public async Task SiblingWorktreeCommitOnItsOwnBranch_DoesNotChangeTheFingerprint()
        {
            // Arrange
            InitRepo();
            var self = LinkedWorktree("self", "-b", "self");
            var sibling = LinkedWorktree("sibling", "-b", "sibling");
            var before = await _fingerprint.ComputeAsync(self, CancellationToken.None).ConfigureAwait(false);

            // Act
            GitIn(sibling, "commit", "-q", "--allow-empty", "-m", "sibling work");

            // Assert
            Assert.IsNotNull(before);
            Assert.AreEqual(before, await _fingerprint.ComputeAsync(self, CancellationToken.None).ConfigureAwait(false));
        }

        [TestMethod]
        public async Task SwitchingToAnotherExistingBranchWithIdenticalFiles_ChangesTheFingerprint()
        {
            // Arrange
            InitRepo();
            Git("branch", "other");
            Git("commit", "-q", "--allow-empty", "-m", "same files");
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            Git("checkout", "-q", "other");

            // Assert
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        // HEAD keeps naming the same branch; only the branch's loose ref file moves.
        [TestMethod]
        public async Task ThisWorktreesBranchMoved_ChangesTheFingerprint()
        {
            // Arrange
            InitRepo();
            var self = LinkedWorktree("self", "-b", "self");
            var before = await _fingerprint.ComputeAsync(self, CancellationToken.None).ConfigureAwait(false);

            // Act
            Git("commit", "-q", "--allow-empty", "-m", "elsewhere");
            Git("update-ref", "refs/heads/self", "HEAD");

            // Assert
            Assert.AreNotEqual(before, await _fingerprint.ComputeAsync(self, CancellationToken.None).ConfigureAwait(false));
        }

        // Critic repro: HEAD's branch is itself a symref to a branch that is not hashed, so
        // moving that branch would change what HEAD resolves to without moving the hash.
        [TestMethod]
        public async Task HeadBranchIsASymrefToAnotherBranch_ThatBranchMoved_RefusesTheResume()
        {
            // Arrange
            InitRepo();
            var a = GitOutput("rev-parse", "HEAD");
            Git("commit", "-q", "--allow-empty", "-m", "second");
            var b = GitOutput("rev-parse", "HEAD");
            var refsHeads = Path.Combine(_repo, ".git", "refs", "heads");
            var evil = Path.Combine(refsHeads, "evil");
            await File.WriteAllTextAsync(evil, b + "\n").ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(refsHeads, BranchRef()["refs/heads/".Length..]), "ref: refs/heads/evil\n").ConfigureAwait(false);
            _ = await FingerprintAsync().ConfigureAwait(false);

            // Act
            await File.WriteAllTextAsync(evil, a + "\n").ConfigureAwait(false);

            // Assert
            Assert.IsNull(await FingerprintAsync().ConfigureAwait(false));
        }

        [TestMethod]
        public async Task MalformedHead_RefusesTheResume()
        {
            // Arrange
            InitRepo();
            await File.WriteAllTextAsync(Path.Combine(_repo, ".git", "HEAD"), "ref: refs/heads/../../config\n").ConfigureAwait(false);

            // Act
            var fingerprint = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNull(fingerprint);
        }

        // A fetch writes refs/remotes, FETCH_HEAD, reflogs and objects, none of which this
        // worktree's HEAD resolves through.
        [TestMethod]
        public async Task FetchUpdatingRemoteRefs_DoesNotChangeTheFingerprint()
        {
            // Arrange
            InitRepo();
            var upstream = Path.Combine(_root, "upstream");
            Directory.CreateDirectory(upstream);
            GitIn(upstream, "init", "-q");
            GitIn(upstream, "commit", "-q", "--allow-empty", "-m", "upstream first");
            Git("remote", "add", "upstream", upstream.Replace('\\', '/'));
            Git("fetch", "-q", "upstream");
            var upstreamBranch = (await File.ReadAllTextAsync(Path.Combine(upstream, ".git", "HEAD")).ConfigureAwait(false)).Trim()["ref: refs/heads/".Length..];
            var remoteRef = Path.Combine(_repo, ".git", "refs", "remotes", "upstream", upstreamBranch);
            var remoteBefore = await File.ReadAllTextAsync(remoteRef).ConfigureAwait(false);
            var before = await FingerprintAsync().ConfigureAwait(false);
            GitIn(upstream, "commit", "-q", "--allow-empty", "-m", "upstream second");

            // Act
            Git("fetch", "-q", "upstream");

            // Assert
            Assert.AreNotEqual(remoteBefore, await File.ReadAllTextAsync(remoteRef).ConfigureAwait(false), "control: the fetch must move the remote ref");
            Assert.AreEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        // The common dir's config and hooks are shared, so they shape this worktree too.
        [TestMethod]
        public async Task CommonDirConfigChange_ChangesALinkedWorktreesFingerprint()
        {
            // Arrange
            InitRepo();
            var self = LinkedWorktree("self", "-b", "self");
            var before = await _fingerprint.ComputeAsync(self, CancellationToken.None).ConfigureAwait(false);

            // Act
            Git("config", "core.ab851", "planted");

            // Assert
            Assert.AreNotEqual(before, await _fingerprint.ComputeAsync(self, CancellationToken.None).ConfigureAwait(false));
        }

        [TestMethod]
        public async Task CommonDirHookAdded_ChangesALinkedWorktreesFingerprint()
        {
            // Arrange
            InitRepo();
            var self = LinkedWorktree("self", "-b", "self");
            var before = await _fingerprint.ComputeAsync(self, CancellationToken.None).ConfigureAwait(false);

            // Act
            await File.WriteAllTextAsync(Path.Combine(_repo, ".git", "hooks", "pre-commit"), "#!/bin/sh\nexit 0\n").ConfigureAwait(false);

            // Assert
            Assert.AreNotEqual(before, await _fingerprint.ComputeAsync(self, CancellationToken.None).ConfigureAwait(false));
        }

        private Task<string> FingerprintAsync() => _fingerprint.ComputeAsync(_repo, CancellationToken.None);

        private string LinkedWorktree(string name, params string[] branchArgs)
        {
            var path = Path.Combine(_root, name);
            Git(["worktree", "add", "-q", .. branchArgs, path.Replace('\\', '/')]);
            return path;
        }

        private string BranchRef() => File.ReadAllText(Path.Combine(_repo, ".git", "HEAD")).Trim()["ref: ".Length..];

        private string GitOutput(params string[] args)
        {
            var psi = new ProcessStartInfo("git") { WorkingDirectory = _repo, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            var output = process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.AreEqual(0, process.ExitCode, $"git {string.Join(' ', args)} failed.");
            return output.Trim();
        }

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
