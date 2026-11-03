using System.Diagnostics;
using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Project;
using AQueen.App.Business.Run;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.App.DependencyInjection;
using AQueen.App.Engine.Persistence;
using AQueen.Dto;
using AQueen.Tests.TestBase;
using AQueen.Types.Configurations;
using AQueen.Types.Ids;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.Run
{
    // AB#820: a run never works in a folder that is, contains, or sits inside the runs root,
    // where it could edit its own ledger, journal, outcome and audit files. Real paths on both
    // sides (a junction to the records is caught), guard on or off, at run start and project
    // registration. The resumed-drive check is in RunExecutionServiceWorkingDirTests.
    [TestClass]
    public class RunsRootOverlapTests
    {
        private const string Goal = "make the tests pass";

        private string _base;
        private string _repo;
        private string _runsRoot;
        private string _unrelated;
        private readonly List<string> _links = [];

        [TestInitialize]
        public void Setup()
        {
            _base = Directory.CreateTempSubdirectory("aqueen-runsroot-").FullName;
            _repo = Path.Combine(_base, "repo");
            _runsRoot = Path.Combine(_repo, "runs");
            _unrelated = Path.Combine(_base, "unrelated");
            Directory.CreateDirectory(Path.Combine(_runsRoot, "01HV0M5W2K7Z3PXY7ZB9C0NTR1"));
            Directory.CreateDirectory(_unrelated);
        }

        [TestCleanup]
        public void Cleanup()
        {
            // Remove links first: a recursive delete of a tree holding a junction throws.
            foreach (var link in _links)
            {
                try { Directory.Delete(link); } catch (IOException) { }
            }

            try { Directory.Delete(_base, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        [DataRow("runs root", DisplayName = "the runs root itself")]
        [DataRow("repo", DisplayName = "the folder holding the runs root")]
        [DataRow("run folder", DisplayName = "a folder inside runs/<id>")]
        public void EvaluateRunsRootOverlap_FolderOverlappingTheRecords_Overlaps(string which)
        {
            // Setup
            var policy = Policy();

            // Retrieve
            var overlap = policy.EvaluateRunsRootOverlap(Folder(which));

            // Assert
            Assert.AreEqual(RunsRootOverlap.Overlaps, overlap);
        }

        [TestMethod]
        public void EvaluateRunsRootOverlap_RunsRootWithTrailingSeparator_Overlaps()
        {
            // Setup
            var policy = Policy();

            // Retrieve
            var overlap = policy.EvaluateRunsRootOverlap(_runsRoot + Path.DirectorySeparatorChar);

            // Assert
            Assert.AreEqual(RunsRootOverlap.Overlaps, overlap);
        }

        [TestMethod]
        public void EvaluateRunsRootOverlap_JunctionToTheRunsRoot_Overlaps()
        {
            // Setup
            var link = Path.Combine(_unrelated, "records-link");
            CreateDirectoryLinkOrInconclusive(link, _runsRoot);
            var policy = Policy();

            // Retrieve
            var overlap = policy.EvaluateRunsRootOverlap(link);

            // Assert
            Assert.AreEqual(RunsRootOverlap.Overlaps, overlap);
        }

        [TestMethod]
        public void EvaluateRunsRootOverlap_RunsRootReachedThroughAJunction_OverlapsForTheTarget()
        {
            // Setup — the configured root is a link; the real folder behind it is still refused.
            var link = Path.Combine(_unrelated, "runs-link");
            CreateDirectoryLinkOrInconclusive(link, _runsRoot);
            var policy = Policy(link);

            // Retrieve
            var overlap = policy.EvaluateRunsRootOverlap(_repo);

            // Assert
            Assert.AreEqual(RunsRootOverlap.Overlaps, overlap);
        }

        // Runs:Root = <unrelated>\runs-link, a junction to the records elsewhere: the folder
        // holding the link reaches the records through it, so it is refused too.
        [TestMethod]
        public void EvaluateRunsRootOverlap_FolderHoldingALinkedRunsRoot_Overlaps()
        {
            // Setup
            var link = Path.Combine(_unrelated, "runs-link");
            CreateDirectoryLinkOrInconclusive(link, _runsRoot);
            var policy = Policy(link);

            // Retrieve
            var overlap = policy.EvaluateRunsRootOverlap(_unrelated);

            // Assert
            Assert.AreEqual(RunsRootOverlap.Overlaps, overlap);
        }

        [TestMethod]
        [DataRow("unrelated", DisplayName = "an unrelated folder")]
        [DataRow("sibling", DisplayName = "a sibling sharing the name prefix (runs-old)")]
        public void EvaluateRunsRootOverlap_FolderNotOverlapping_Clear(string which)
        {
            // Setup
            var policy = Policy();

            // Retrieve
            var overlap = policy.EvaluateRunsRootOverlap(Folder(which));

            // Assert
            Assert.AreEqual(RunsRootOverlap.Clear, overlap);
        }

        [TestMethod]
        [DataRow("", DisplayName = "a blank folder")]
        [DataRow("   ", DisplayName = "a whitespace folder")]
        public void EvaluateRunsRootOverlap_BlankFolder_Unresolvable(string workingDir)
        {
            // Setup
            var policy = Policy();

            // Retrieve
            var overlap = policy.EvaluateRunsRootOverlap(workingDir);

            // Assert
            Assert.AreEqual(RunsRootOverlap.Unresolvable, overlap);
        }

        [TestMethod]
        public void EvaluateRunsRootOverlap_LinkLoop_Unresolvable()
        {
            // Setup — two links pointing at each other never reach a real folder.
            var first = Path.Combine(_unrelated, "loop-a");
            var second = Path.Combine(_unrelated, "loop-b");
            CreateDirectoryLinkOrInconclusive(first, second);
            CreateDirectoryLinkOrInconclusive(second, first);
            var policy = Policy();

            // Retrieve
            var overlap = policy.EvaluateRunsRootOverlap(first);

            // Assert
            Assert.AreEqual(RunsRootOverlap.Unresolvable, overlap);
        }

        [TestMethod]
        public async Task StartRunAsync_FolderHoldingALinkedRunsRoot_Refused()
        {
            // Setup
            var link = Path.Combine(_unrelated, "runs-link");
            CreateDirectoryLinkOrInconclusive(link, _runsRoot);
            var index = new InMemoryRunIndex(TimeProvider.System);
            var facade = RunFacadeWith(index, Policy(link));

            // Retrieve
            var result = await facade.StartRunAsync(new RunRequestDto { Goal = Goal, WorkingDir = _unrelated }).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.WorkingDirHoldsRunRecords, result.Error.Code);
            Assert.AreEqual(0, index.GetAll().Count, "a refused run must not be registered");
        }

        [TestMethod]
        public async Task StartRunAsync_UnresolvableFolder_RefusedWithItsOwnReason()
        {
            // Setup
            var index = new InMemoryRunIndex(TimeProvider.System);
            var facade = RunFacadeWith(index, new StubWorkingDirPolicy(WorkingDirVerdict.Allowed, RunsRootOverlap.Unresolvable));

            // Retrieve
            var result = await facade.StartRunAsync(new RunRequestDto { Goal = Goal, WorkingDir = _unrelated }).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.WorkingDirUnresolvable, result.Error.Code);
            Assert.AreEqual($"The run's folder {_unrelated} could not be resolved, so the run can't continue.", result.Error.Message);
            Assert.AreEqual(0, index.GetAll().Count, "a refused run must not be registered");
        }

        [TestMethod]
        [DataRow("runs root", DisplayName = "the runs root itself")]
        [DataRow("repo", DisplayName = "the folder holding the runs root")]
        [DataRow("run folder", DisplayName = "a folder inside runs/<id>")]
        public async Task StartRunAsync_GuardOff_FolderOverlappingTheRecords_RefusedAndRegistersNothing(string which)
        {
            // Setup
            var index = new InMemoryRunIndex(TimeProvider.System);
            var facade = RunFacadeWith(index, Policy());

            // Retrieve
            var result = await facade.StartRunAsync(new RunRequestDto { Goal = Goal, WorkingDir = Folder(which) }).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.WorkingDirHoldsRunRecords, result.Error.Code);
            Assert.AreEqual(
                $"This folder contains AQueen's own run records ({_runsRoot}), so a run can't work in it. Choose a different folder, or set Runs:Root outside it.",
                result.Error.Message);
            Assert.AreEqual(0, index.GetAll().Count, "a refused run must not be registered");
        }

        [TestMethod]
        public async Task StartRunAsync_GuardOn_RunsRootInsideAnAllowedRoot_StillRefused()
        {
            // Setup — the allowed root admits the repo; the overlap is refused anyway.
            var index = new InMemoryRunIndex(TimeProvider.System);
            var facade = RunFacadeWith(index, Policy(null, _base));

            // Retrieve
            var result = await facade.StartRunAsync(new RunRequestDto { Goal = Goal, WorkingDir = _repo }).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.WorkingDirHoldsRunRecords, result.Error.Code);
        }

        [TestMethod]
        public async Task StartRunAsync_JunctionToTheRunsRoot_Refused()
        {
            // Setup
            var link = Path.Combine(_unrelated, "records-link");
            CreateDirectoryLinkOrInconclusive(link, _runsRoot);
            var facade = RunFacadeWith(new InMemoryRunIndex(TimeProvider.System), Policy());

            // Retrieve
            var result = await facade.StartRunAsync(new RunRequestDto { Goal = Goal, WorkingDir = link }).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.WorkingDirHoldsRunRecords, result.Error.Code);
        }

        [TestMethod]
        public async Task StartRunAsync_UnrelatedFolder_Accepted()
        {
            // Setup
            var facade = RunFacadeWith(new InMemoryRunIndex(TimeProvider.System), Policy());
            DotNetFolders.Seed(_unrelated);

            // Retrieve
            var result = await facade.StartRunAsync(new RunRequestDto { Goal = Goal, WorkingDir = _unrelated }).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
        }

        [TestMethod]
        public async Task CreateProjectAsync_FolderHoldingTheRunsRoot_Refused()
        {
            // Setup
            var index = new InMemoryRunIndex(TimeProvider.System);
            var store = new InMemoryProjectStore(TimeProvider.System, index);
            var facade = new ProjectFacade(
                store, index, Policy(), new UncommittedChangesProbe(NullLogger<UncommittedChangesProbe>.Instance), new ProjectLifecycleGate(), Options.Create(new ProjectsOptions()), NullLogger<ProjectFacade>.Instance);

            // Retrieve
            var result = await facade.CreateProjectAsync(new ProjectRequestDto { Name = "Self", WorkingDir = _repo }).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.WorkingDirHoldsRunRecords, result.Error.Code);
            Assert.AreEqual(0, store.GetAll().Count, "a refused project must not be saved");
        }

        // Before AB#820 every store was given the relative "runs", which the OS resolves
        // against the host's current directory. The default must name that same folder, so
        // existing records are not orphaned.
        [TestMethod]
        public void DefaultRunsRoot_IsTheFolderTheRelativeRunsResolvedTo()
        {
            // Setup
            var runId = Ulid.Parse("01HV0M5W2K7Z3PXY7ZB9C0NTR1");
            var before = Path.GetFullPath(new RunStore("runs").RunDirectory(runId));

            // Retrieve
            var root = RunsRootPath.Resolve(new RunsRootOptions());

            // Assert
            Assert.AreEqual(WorkingDirPolicy.RealPathOf(Path.Combine(Environment.CurrentDirectory, "runs")), root.Real);
            Assert.AreEqual(WorkingDirPolicy.RealPathOf(before), new RunStore(root.Real).RunDirectory(runId));
        }

        [TestMethod]
        [DataRow(false, DisplayName = "Runs:Root unset")]
        [DataRow(true, DisplayName = "Runs:Root configured")]
        public void RegisteredRunStore_WritesUnderTheOneRunsRoot(bool configured)
        {
            // Setup
            var runId = Ulid.Parse("01HV0M5W2K7Z3PXY7ZB9C0NTR1");
            var settings = configured ? new Dictionary<string, string> { ["Runs:Root"] = _runsRoot } : [];
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddLogging();
            services.AddConfigurations(configuration);
            services.AddApplicationServices();
            services.AddAgentEngine(configuration);
            using var provider = services.BuildServiceProvider();

            // Retrieve
            var runDirectory = provider.GetRequiredService<RunStore>().RunDirectory(runId);
            var policyRoot = provider.GetRequiredService<RunsRootPath>().Real;

            // Assert
            var expectedRoot = configured
                ? WorkingDirPolicy.RealPathOf(_runsRoot)
                : WorkingDirPolicy.RealPathOf(Path.Combine(Environment.CurrentDirectory, "runs"));
            Assert.AreEqual(expectedRoot, policyRoot);
            Assert.AreEqual(Path.Combine(expectedRoot, runId.Value), runDirectory);
        }

        [TestMethod]
        public void RunsRootPath_RelativeConfiguredRoot_Throws()
        {
            // Retrieve
            var ex = Assert.ThrowsExactly<InvalidOperationException>(() => RunsRootPath.Resolve(new RunsRootOptions { Root = "runs" }));

            // Assert
            StringAssert.Contains(ex.Message, "Runs:Root");
        }

        private string Folder(string which) => which switch
        {
            "runs root" => _runsRoot,
            "repo" => _repo,
            "run folder" => Directory.CreateDirectory(Path.Combine(_runsRoot, "01HV0M5W2K7Z3PXY7ZB9C0NTR1", "blobs")).FullName,
            "unrelated" => _unrelated,
            "sibling" => Directory.CreateDirectory(Path.Combine(_repo, "runs-old")).FullName,
            _ => throw new ArgumentOutOfRangeException(nameof(which), which, null),
        };

        private WorkingDirPolicy Policy(string runsRoot = null, params string[] allowedRoots)
            => new(
                Options.Create(new RunWorkspaceOptions { AllowedWorkingRoots = [.. allowedRoots] }),
                RunsRootPath.Resolve(new RunsRootOptions { Root = runsRoot ?? _runsRoot }));

        private RunFacade RunFacadeWith(InMemoryRunIndex index, IWorkingDirPolicy policy)
        {
            var queue = new RunQueue();
            var runStore = new RunStore(_runsRoot);
            return new RunFacade(
                index, queue, runStore, new RunCancellationRegistry(index), new StubRunInputAwaiter(), policy,
                new InMemoryProjectStore(TimeProvider.System), AQueen.Tests.TestBase.PhaseRecorders.For(runStore),
                AQueen.Tests.TestBase.PauseServices.For(index, runStore, queue), NullLogger<RunFacade>.Instance);
        }

        // Symbolic links need Developer Mode/admin on Windows; a directory junction does
        // not, so fall back to `mklink /J`. Inconclusive (never a silent pass) when
        // neither can be created here.
        private void CreateDirectoryLinkOrInconclusive(string link, string target)
        {
            _links.Add(link);
            try
            {
                Directory.CreateSymbolicLink(link, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                if (!OperatingSystem.IsWindows())
                {
                    Assert.Inconclusive($"symlink could not be created here: {ex.GetType().Name}");
                }

                var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var process = Process.Start(psi);
                process.WaitForExit();
            }

            if (new DirectoryInfo(link).LinkTarget is null)
            {
                Assert.Inconclusive("neither a symlink nor a junction could be created here.");
            }
        }
    }
}
