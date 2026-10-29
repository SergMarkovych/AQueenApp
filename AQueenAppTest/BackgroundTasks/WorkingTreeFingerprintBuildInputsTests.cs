using System.Diagnostics;
using AQueen.App.BackgroundTasks;
using AQueen.Tests.Engine;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#879: two ways run code could change what a resumed run executes while the
    // fingerprint stays put.
    //   - MSBuild imports the restore output in obj/ (x.csproj.nuget.g.targets and the
    //     like), which the walk skips with the rest of the build output.
    //   - Repo config can point git at hooks, includes, attributes or excludes outside
    //     what the fingerprint hashes.
    // Restore files are hashed; a config pointer outside the hashed set refuses the resume.
    [TestClass]
    public class WorkingTreeFingerprintBuildInputsTests
    {
        private const string Head = "ref: refs/heads/main\n";

        private readonly WorkingTreeFingerprint _fingerprint = new(NullLogger<WorkingTreeFingerprint>.Instance);
        private string _root;
        private string _repo;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-fp-build-{Guid.NewGuid():N}");
            _repo = Path.Combine(_root, "repo");
            Directory.CreateDirectory(Path.Combine(_repo, "src", "A"));
            File.WriteAllText(Path.Combine(_repo, "src", "A", "A.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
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

        // The planted-target repro: a no-op restore keeps the file, so the next run_tests
        // executes whatever was written into it while paused.
        [TestMethod]
        public async Task NuGetTargetsInObjEditedWhilePaused_ChangesTheFingerprint()
        {
            // Arrange
            var targets = Path.Combine(_repo, "src", "A", "obj", "A.csproj.nuget.g.targets");
            Write(targets, "<Project />");
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            Write(targets, "<Project><Target Name=\"Planted\" BeforeTargets=\"Build\" /></Project>");

            // Assert
            Assert.IsNotNull(before);
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        [TestMethod]
        [DataRow("src/A/obj/A.csproj.nuget.g.props")]
        [DataRow("src/A/obj/project.assets.json")]
        [DataRow("src/A/obj/A.csproj.nuget.dgspec.json")]
        [DataRow("src/A/obj/project.nuget.cache")]
        [DataRow("src/A/obj/A.csproj.EntityFrameworkCore.targets")]
        [DataRow("src/A/obj/Custom.props")]
        [DataRow("src/A/obj/Debug/net10.0/A.g.targets")]
        [DataRow("obj/Root.csproj.nuget.g.targets")]
        public async Task RestoreImportInObjEdited_ChangesTheFingerprint(string relative)
        {
            // Arrange
            var path = InRepo(relative);
            Write(path, "one");
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            Write(path, "two");

            // Assert
            Assert.IsNotNull(before);
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        // The rest of obj/ and all of bin/ stay outside: a build rewrites them every time.
        [TestMethod]
        [DataRow("src/A/obj/Debug/net10.0/A.dll")]
        [DataRow("src/A/obj/A.AssemblyInfo.cs")]
        [DataRow("src/A/obj/Debug/net10.0/Nested.targets")]
        [DataRow("src/A/bin/Debug/A.csproj.nuget.g.targets")]
        public async Task ObjFileThatIsNotARestoreImport_EditDoesNotChangeTheFingerprint(string relative)
        {
            // Arrange
            var path = InRepo(relative);
            Write(path, "one");
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            Write(path, "two");

            // Assert
            Assert.IsNotNull(before);
            Assert.AreEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        // MSBuild follows an obj link wherever it goes, and the walk would not.
        [TestMethod]
        public async Task ObjDirectoryThatIsALinkOutOfTheTree_RefusesTheResume()
        {
            // Arrange
            var outside = Path.Combine(_root, "elsewhere-obj");
            Directory.CreateDirectory(outside);
            Write(Path.Combine(outside, "A.csproj.nuget.g.targets"), "<Project />");
            DirectoryLinks.CreateOrInconclusive(Path.Combine(_repo, "src", "A", "obj"), outside);

            // Act
            var fingerprint = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNull(fingerprint);
        }

        // The hooksPath repro: set before the pause, a hook dropped in obj/hooks while paused
        // would run on the next commit.
        [TestMethod]
        public async Task HooksPathIntoObj_RefusesTheResume()
        {
            // Arrange
            InitRepo();
            Git("config", "core.hooksPath", "obj/hooks");

            // Act
            var fingerprint = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNull(fingerprint);
        }

        [TestMethod]
        public async Task HooksPathInsideTheTree_IsAllowed_AndAHookEditMovesIt()
        {
            // Arrange
            FakeGitDir("[core]\n\thooksPath = .husky\n");
            var hook = InRepo(".husky/pre-commit");
            Write(hook, "#!/bin/sh\nexit 0\n");
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            Write(hook, "#!/bin/sh\necho planted\n");

            // Assert
            Assert.IsNotNull(before);
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        [TestMethod]
        public async Task IncludePathToTemp_RefusesTheResume()
        {
            // Arrange
            var include = Path.Combine(Path.GetTempPath(), $"aqueen-879-{Guid.NewGuid():N}.gitconfig").Replace('\\', '/');
            FakeGitDir($"[include]\n\tpath = {include}\n");

            // Act
            var fingerprint = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNull(fingerprint);
        }

        [TestMethod]
        [DataRow("[core\n\thooksPath = .husky\n")]
        [DataRow("[core]\n\thooks path = .husky\n")]
        [DataRow("[core]\n\thooksPath = \".husky\n")]
        [DataRow("[core]\n\thooksPath = .hu\\sky\n")]
        [DataRow("[includeIf \"gitdir:x]\n\tpath = a\n")]
        [DataRow("hooksPath = .husky\n")]
        [DataRow("[core]\n\t1hooksPath = .husky\n")]
        public async Task MalformedConfig_RefusesTheResume(string config)
        {
            // Arrange
            FakeGitDir(config);

            // Act
            var fingerprint = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNull(fingerprint);
        }

        // {temp} is the temp dir. Every pointer here resolves outside the walked tree and the
        // hashed part of the git dir.
        [TestMethod]
        [DataRow("[core]\n\thooksPath = obj/hooks\n")]
        [DataRow("[CORE]\n\tHOOKSPATH = src/A/OBJ/hooks ; a comment\n")]
        [DataRow("[core]\n\thooksPath = \"node_modules/.hooks\"\n")]
        [DataRow("[core]\n\thooksPath = ../outside-hooks\n")]
        [DataRow("[core]\n\thooksPath = .git/logs/hooks\n")]
        [DataRow("[core] hooksPath = {temp}\n")]
        [DataRow("[core]\n\tattributesFile = bin/attributes\n")]
        [DataRow("[core]\n\texcludesFile = ~/.gitignore_global\n")]
        [DataRow("[include]\n\tpath = ../obj/x.gitconfig\n")]
        [DataRow("[include]\n\tpath = ~/x.gitconfig\n")]
        [DataRow("[includeIf \"gitdir:~/work/\"]\n\tpath = {temp}/x.gitconfig\n")]
        [DataRow("[includeIf \"onbranch:main\"]\n\tpath = ../../x.gitconfig\n")]
        [DataRow("[include]\n\tpath\n")]
        [DataRow("[core]\n\thooksPath =\n")]
        public async Task ConfigPointerOutsideTheHashedSet_RefusesTheResume(string config)
        {
            // Arrange
            FakeGitDir(config.Replace("{temp}", Path.TrimEndingDirectorySeparator(Path.GetTempPath()).Replace('\\', '/'), StringComparison.Ordinal));

            // Act
            var fingerprint = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNull(fingerprint);
        }

        [TestMethod]
        [DataRow("[core]\n\thooksPath = .git/hooks\n")]
        [DataRow("[core]\n\thooksPath = .husky # obj/hooks\n")]
        [DataRow("[core]\n\thooksPath = .\n")]
        [DataRow("[core \"x\"]\n\thooksPath = obj/hooks\n")]
        [DataRow("[core]\n\texcludesFile = src/.excludes\n\tattributesFile = \"src/.attr\"\n")]
        [DataRow("[include]\n\tpath = ../shared.gitconfig\n")]
        [DataRow("[include]\n\tpath = extra.gitconfig\n")]
        [DataRow("; comment\n[core]\n\trepositoryformatversion = 0\n\tbare = false\n\tlogallrefupdates\n")]
        public async Task ConfigPointerInsideTheHashedSet_IsFingerprinted(string config)
        {
            // Arrange
            FakeGitDir(config);

            // Act
            var fingerprint = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(fingerprint);
        }

        // An included file inside the tree is hashed like any other file.
        [TestMethod]
        public async Task IncludedFileInsideTheTreeEdited_ChangesTheFingerprint()
        {
            // Arrange
            FakeGitDir("[include]\n\tpath = ../shared.gitconfig\n");
            var shared = InRepo("shared.gitconfig");
            Write(shared, "[user]\n\tname = a\n");
            var before = await FingerprintAsync().ConfigureAwait(false);

            // Act
            Write(shared, "[user]\n\tname = b\n");

            // Assert
            Assert.IsNotNull(before);
            Assert.AreNotEqual(before, await FingerprintAsync().ConfigureAwait(false));
        }

        // The included file is hashed, but what it points git at must be checked too: a
        // hooksPath set there before the pause would run a hook dropped in obj/ while paused.
        [TestMethod]
        public async Task IncludedFileInsideTheTreeSetsHooksPathIntoObj_RefusesTheResume()
        {
            // Arrange
            FakeGitDir("[include]\n\tpath = ../shared.gitconfig\n");
            Write(InRepo("shared.gitconfig"), "[core]\n\thooksPath = obj/hooks\n");

            // Act
            var fingerprint = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNull(fingerprint);
        }

        [TestMethod]
        [DataRow("[include]\n\tpath = more.gitconfig\n")]
        [DataRow("[includeIf \"gitdir:x/\"]\n\tpath = more.gitconfig\n")]
        [DataRow("[core\n")]
        [DataRow("[core]\n\texcludesFile = ~/.gitignore_global\n")]
        public async Task IncludedFileThatIncludesAgainOrPointsOutside_RefusesTheResume(string included)
        {
            // Arrange
            FakeGitDir("[includeIf \"onbranch:main\"]\n\tpath = ../shared.gitconfig\n");
            Write(InRepo("shared.gitconfig"), included);
            Write(InRepo("more.gitconfig"), "[user]\n\tname = a\n");

            // Act
            var fingerprint = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNull(fingerprint);
        }

        [TestMethod]
        public async Task IncludedFileWithPointersInsideTheTree_IsFingerprinted()
        {
            // Arrange
            FakeGitDir("[include]\n\tpath = ../shared.gitconfig\n");
            Write(InRepo("shared.gitconfig"), "[core]\n\thooksPath = .husky\n\texcludesFile = src/.excludes\n");

            // Act
            var fingerprint = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(fingerprint);
        }

        // The owner is told which pointer to fix, in git's spelling of the key.
        [TestMethod]
        [DataRow("[core]\n\thooksPath = obj/hooks\n", "git config points git outside the checked files (core.hooksPath -> obj/hooks)")]
        [DataRow("[CORE]\n\tEXCLUDESFILE = ~/.gitignore_global\n", "git config points git outside the checked files (core.excludesFile -> ~/.gitignore_global)")]
        [DataRow("[includeIf \"onbranch:main\"]\n\tpath = ../../x.gitconfig\n", "git config points git outside the checked files (includeIf.onbranch:main.path -> ../../x.gitconfig)")]
        [DataRow("[core]\n\thooksPath =\n", "git config points git outside the checked files (core.hooksPath -> )")]
        public async Task ConfigPointerRefusal_NamesTheKeyAndValue(string config, string expected)
        {
            // Arrange
            FakeGitDir(config);

            // Act
            var result = await _fingerprint.ComputeWithReasonAsync(_repo, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsNull(result.Value);
            Assert.AreEqual(expected, result.Refusal);
        }

        [TestMethod]
        public async Task NestedIncludeRefusal_NamesTheIncludedFile()
        {
            // Arrange
            FakeGitDir("[include]\n\tpath = ../shared.gitconfig\n");
            var shared = InRepo("shared.gitconfig");
            Write(shared, "[include]\n\tpath = more.gitconfig\n");

            // Act
            var result = await _fingerprint.ComputeWithReasonAsync(_repo, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsNull(result.Value);
            Assert.AreEqual($"git config includes a file from an included one (include.path -> more.gitconfig in {shared})", result.Refusal);
        }

        [TestMethod]
        public async Task MalformedConfigRefusal_NamesTheFile()
        {
            // Arrange
            FakeGitDir("[core\n");

            // Act
            var result = await _fingerprint.ComputeWithReasonAsync(_repo, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsNull(result.Value);
            Assert.AreEqual($"git config cannot be read the way git reads it ({InRepo(".git/config")})", result.Refusal);
        }

        // Size and read failures keep the generic owner text: there is nothing specific to fix.
        [TestMethod]
        public async Task TreePastTheCap_HasNoSpecificRefusal()
        {
            // Arrange
            var capped = new WorkingTreeFingerprint(NullLogger<WorkingTreeFingerprint>.Instance) { MaxFiles = 1 };
            Write(InRepo("src/B/b.cs"), "class B {}");

            // Act
            var result = await capped.ComputeWithReasonAsync(_repo, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsNull(result.Value);
            Assert.IsNull(result.Refusal);
        }

        // git reads config.worktree too once extensions.worktreeConfig is on.
        [TestMethod]
        public async Task WorktreeConfigHooksPathIntoObj_RefusesTheResume()
        {
            // Arrange
            FakeGitDir("[extensions]\n\tworktreeConfig = true\n");
            Write(InRepo(".git/config.worktree"), "[core]\n\thooksPath = obj/hooks\n");

            // Act
            var fingerprint = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNull(fingerprint);
        }

        // A relative hooksPath is relative to the worktree, which core.worktree can move.
        [TestMethod]
        public async Task HooksPathRelativeToARedirectedWorktree_RefusesTheResume()
        {
            // Arrange
            FakeGitDir("[core]\n\tworktree = ../../decoy\n\thooksPath = hooks\n");

            // Act
            var fingerprint = await FingerprintAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNull(fingerprint);
        }

        private Task<string> FingerprintAsync() => _fingerprint.ComputeAsync(_repo, CancellationToken.None);

        private string InRepo(string relative) => Path.Combine(_repo, relative.Replace('/', Path.DirectorySeparatorChar));

        private static void Write(string path, string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, content);
        }

        // A git dir as git leaves it, without running git: HEAD naming an unborn branch, and
        // the config under test.
        private void FakeGitDir(string config)
        {
            Write(InRepo(".git/HEAD"), Head);
            Write(InRepo(".git/config"), config);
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

        private void Git(params string[] args)
        {
            if (!TryGit(args))
            {
                Assert.Fail($"git {string.Join(' ', args)} failed in {_repo}.");
            }
        }

        private bool TryGit(params string[] args)
        {
            var psi = new ProcessStartInfo("git") { WorkingDirectory = _repo, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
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
