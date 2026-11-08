using System.Diagnostics;
using AQueen.App.BackgroundTasks;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Messages;
using AQueen.Tests.Engine;
using AQueen.Tests.TestBase;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#879: compiled build output survives a no-op or incremental build (an
    // obj/<cfg>/<tfm>/*.AssemblyInfo.cs is recompiled without being regenerated; a bin/ dll
    // swapped with the same size and time is used as is), and the fingerprint does not hash
    // it. So a resume deletes every bin/ and obj/ under the working tree once the fingerprint
    // matches, before the run is queued to build anything; a delete that fails refuses it.
    [TestClass]
    public class ResumeBuildOutputPurgeTests
    {
        private string _root;
        private string _repo;
        private InMemoryRunIndex _index;
        private RunPauseService _pauses;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-purge-{Guid.NewGuid():N}");
            _repo = Path.Combine(_root, "repo");
            Write("src/A/A.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write("src/A/obj/Debug/net10.0/A.AssemblyInfo.cs", "[assembly: System.Reflection.AssemblyTitle(\"A\")]");
            Write("src/A/obj/A.csproj.nuget.g.targets", "<Project />");
            Write("src/A/bin/Debug/net10.0/A.dll", "MZ-original");
            Write("node_modules/pkg/bin/cli.js", "console.log('ok')");
            _index = new InMemoryRunIndex(TimeProvider.System);
            _pauses = PauseServices.For(
                _index,
                runStore: new RunStore(Path.Combine(_root, "runs")),
                fingerprint: new WorkingTreeFingerprint(NullLogger<WorkingTreeFingerprint>.Instance));
        }

        [TestCleanup]
        public void Cleanup()
        {
            _pauses.Dispose();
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

        // The critic's repro: a generated AssemblyInfo.cs planted while paused would be
        // compiled by the resumed run's first build.
        [TestMethod]
        public async Task AssemblyInfoEditedWhilePaused_ObjIsGoneBeforeTheFirstBuild()
        {
            // Arrange
            var runId = await PausedRunAsync().ConfigureAwait(false);
            Write("src/A/obj/Debug/net10.0/A.AssemblyInfo.cs", "[assembly: System.Reflection.AssemblyTitle(\"planted\")] class Planted {}");

            // Act
            var result = await _pauses.ResumeAsync(runId, "go", CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunResumeStatus.Resumed, result.Status, result.Message);
            Assert.AreEqual(RunStatus.Pending, _index.Get(runId).Status, "queued, nothing built yet");
            Assert.IsFalse(Directory.Exists(InRepo("src/A/obj")));
            Assert.IsTrue(File.Exists(InRepo("src/A/A.csproj")));
        }

        [TestMethod]
        public async Task BinDllSwappedWithTheSameSizeAndTime_BinIsGoneAfterTheResume()
        {
            // Arrange
            var runId = await PausedRunAsync().ConfigureAwait(false);
            var dll = InRepo("src/A/bin/Debug/net10.0/A.dll");
            var stamp = File.GetLastWriteTimeUtc(dll);
            Write("src/A/bin/Debug/net10.0/A.dll", "MZ-planted!");
            File.SetLastWriteTimeUtc(dll, stamp);

            // Act
            var result = await _pauses.ResumeAsync(runId, "go", CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunResumeStatus.Resumed, result.Status, result.Message);
            Assert.IsFalse(Directory.Exists(InRepo("src/A/bin")));
            Assert.IsTrue(File.Exists(InRepo("node_modules/pkg/bin/cli.js")), "node_modules is not build output this clears");
        }

        // The startup scan finishes an interrupted resume through the same gate.
        [TestMethod]
        public async Task InterruptedResumeFinished_ClearsBuildOutputToo()
        {
            // Arrange
            var runId = await PausedRunAsync().ConfigureAwait(false);

            // Act
            var result = await _pauses.FinishInterruptedResumeAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunResumeStatus.Resumed, result.Status, result.Message);
            Assert.IsFalse(Directory.Exists(InRepo("src/A/obj")));
            Assert.IsFalse(Directory.Exists(InRepo("src/A/bin")));
        }

        [TestMethod]
        public async Task LockedFileInObj_RefusesTheResume_AndTheRunStaysPaused()
        {
            // Arrange
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("only Windows keeps an open file from being deleted.");
            }

            var runId = await PausedRunAsync().ConfigureAwait(false);
            RunResumeResult result;
            using (new FileStream(InRepo("src/A/obj/Debug/net10.0/A.AssemblyInfo.cs"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                // Act
                result = await _pauses.ResumeAsync(runId, "go", CancellationToken.None).ConfigureAwait(false);
            }

            // Assert
            Assert.AreEqual(RunResumeStatus.WorkingTreeChanged, result.Status);
            StringAssert.Contains(result.Message, "build output could not be cleared (src/A/obj/Debug/net10.0/A.AssemblyInfo.cs:");
            StringAssert.Contains(result.Message, "resume refused");
            Assert.AreEqual(RunStatus.Paused, _index.Get(runId).Status);
        }

        [TestMethod]
        public async Task ObjJunctionToOutside_OnlyTheLinkIsRemoved()
        {
            // Arrange
            var outside = Path.Combine(_root, "outside-obj");
            Directory.CreateDirectory(outside);
            await File.WriteAllTextAsync(Path.Combine(outside, "keep.txt"), "not ours").ConfigureAwait(false);
            Directory.CreateDirectory(InRepo("src/B"));
            DirectoryLinks.CreateOrInconclusive(InRepo("src/B/obj"), outside);
            var runId = await PausedRunAsync().ConfigureAwait(false);

            // Act
            var result = await _pauses.ResumeAsync(runId, "go", CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunResumeStatus.Resumed, result.Status, result.Message);
            Assert.IsFalse(Directory.Exists(InRepo("src/B/obj")), "the link is removed");
            Assert.IsTrue(File.Exists(Path.Combine(outside, "keep.txt")), "its target is untouched");
        }

        // AB#887: a NUKE build project lives under build/_build; a planted
        // obj/*.nuget.g.targets there would be imported by the resumed run's first build.
        [TestMethod]
        [DataRow("build/_build")]
        [DataRow("dist/tools/Gen")]
        public async Task ProjectUnderBuildOrDist_ItsBinAndObjAreGoneAfterTheResume(string project)
        {
            // Arrange
            Write(project + "/Proj.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write(project + "/obj/Proj.csproj.nuget.g.targets", "<Project />");
            Write(project + "/bin/Debug/Proj.dll", "MZ-original");
            var runId = await PausedRunAsync().ConfigureAwait(false);
            Write(project + "/obj/Proj.csproj.nuget.g.targets", "<Project><Import Project=\"planted.targets\" /></Project>");

            // Act
            var result = await _pauses.ResumeAsync(runId, "go", CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunResumeStatus.Resumed, result.Status, result.Message);
            Assert.IsFalse(Directory.Exists(InRepo(project + "/obj")));
            Assert.IsFalse(Directory.Exists(InRepo(project + "/bin")));
            Assert.IsTrue(File.Exists(InRepo(project + "/Proj.csproj")));
            Assert.IsTrue(File.Exists(InRepo("node_modules/pkg/bin/cli.js")), "node_modules is still not entered");
        }

        // A package's bin/ under node_modules or a Python venv is not .NET build output.
        [TestMethod]
        [DataRow("node_modules/pkg/bin/cli.js")]
        [DataRow(".venv/Lib/site-packages/pkg/bin/tool.exe")]
        [DataRow(".venv/bin/python")]
        [DataRow(".vs/x/bin/keep.dll")]
        [DataRow(".vscode/bin/keep.dll")]
        [DataRow(".idea/obj/keep.dll")]
        [DataRow(".cache/tool/bin/keep.dll")]
        [DataRow(".next/obj/keep.dll")]
        [DataRow("src/__pycache__/bin/keep.dll")]
        [DataRow(".pytest_cache/bin/keep.dll")]
        public async Task PackageBinOutsideABuildTree_IsKeptByTheResume(string relative)
        {
            // Arrange
            Write(relative, "keep");
            var runId = await PausedRunAsync().ConfigureAwait(false);

            // Act
            var result = await _pauses.ResumeAsync(runId, "go", CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunResumeStatus.Resumed, result.Status, result.Message);
            Assert.IsTrue(File.Exists(InRepo(relative)));
        }

        // A bin/ or obj/ git tracks is source, not output the purge may delete: the resume is
        // refused before anything is deleted, and the file survives.
        [TestMethod]
        [DataRow("build/bin/sign.ps1")]
        [DataRow("src/A/obj/keep.props")]
        public async Task TrackedFileUnderBinOrObj_RefusesTheResume_AndTheFileSurvives(string tracked)
        {
            // Arrange
            Write(tracked, "Write-Host signed");
            InitRepo(tracked);
            var runId = await PausedRunAsync().ConfigureAwait(false);

            // Act
            var result = await _pauses.ResumeAsync(runId, "go", CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunResumeStatus.WorkingTreeChanged, result.Status, result.Message);
            StringAssert.Contains(result.Message, $"bin/ or obj/ holds files tracked by git ({tracked}); resume refused, rename the folder or untrack the files");
            Assert.IsTrue(File.Exists(InRepo(tracked)));
            Assert.IsTrue(File.Exists(InRepo("src/A/obj/A.csproj.nuget.g.targets")), "nothing is deleted before the refusal");
            Assert.AreEqual(RunStatus.Paused, _index.Get(runId).Status);
        }

        [TestMethod]
        public async Task UntrackedObjUnderBuildInARepo_IsPurged()
        {
            // Arrange
            Write("build/_build/_build.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write("build/_build/obj/_build.csproj.nuget.g.targets", "<Project />");
            InitRepo("build/_build/_build.csproj", "src/A/A.csproj", "node_modules/pkg/bin/cli.js");
            var runId = await PausedRunAsync().ConfigureAwait(false);

            // Act
            var result = await _pauses.ResumeAsync(runId, "go", CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunResumeStatus.Resumed, result.Status, result.Message);
            Assert.IsFalse(Directory.Exists(InRepo("build/_build/obj")));
            Assert.IsFalse(Directory.Exists(InRepo("src/A/obj")));
            Assert.IsTrue(File.Exists(InRepo("build/_build/_build.csproj")));
        }

        // A working dir that is gone has no bin/ or obj/ to lose, even inside a repo: the guard
        // must not refuse because git cannot start there.
        [TestMethod]
        public async Task MissingWorkingDirInsideARepo_IsNotRefusedByTheTrackedGuard()
        {
            // Arrange
            InitRepo("src/A/A.csproj");

            // Act
            var refusal = await BuildOutputPurge.TrackedOutputRefusalAsync(
                    ProcessLauncher.Shared, InRepo("gone"), CancellationToken.None)
                .ConfigureAwait(false);

            // Assert
            Assert.IsNull(refusal);
        }

        // A repo with only the given paths committed (forced: an ignore file never hides one).
        private void InitRepo(params string[] committed)
        {
            if (!TryGit("--version"))
            {
                Assert.Inconclusive("git is not on PATH.");
            }

            Git("init", "-q");
            foreach (var path in committed)
            {
                Git("add", "-f", "--", path);
            }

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
            foreach (var arg in (string[])["-c", "user.email=test@example.invalid", "-c", "user.name=test", "-c", "commit.gpgsign=false", .. args])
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

        private async Task<string> PausedRunAsync()
        {
            var runId = _index.Register("goal", _repo).RunId;
            _index.MarkRunning(runId);
            Assert.IsTrue(await _pauses.PauseAsync(runId, 1, "which db?", CancellationToken.None).ConfigureAwait(false));
            Assert.IsNotNull(_index.Get(runId).Pause.Fingerprint, "control: the tree must fingerprint at the pause");
            return runId;
        }

        private string InRepo(string relative) => Path.Combine(_repo, relative.Replace('/', Path.DirectorySeparatorChar));

        private void Write(string relative, string content)
        {
            var path = InRepo(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, content);
        }
    }
}
