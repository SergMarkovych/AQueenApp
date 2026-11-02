using AQueen.App.Business.Project;
using AQueen.App.Business.Run;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.Tests.Business.Run;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.Project
{
    // AB#821: attribution resolves a project-less run's folder on the filesystem — but
    // never a network folder, which no project can own, so a run list poll does not
    // send SMB traffic per run on a share.
    [TestClass]
    public class RunProjectAttributionTests
    {
        private string _dir;

        [TestInitialize]
        public void Setup() => _dir = Directory.CreateTempSubdirectory("aqueen-attr-").FullName;

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public void ProjectIdOf_RunOnANetworkShare_IsNullWithoutResolvingTheFolder()
        {
            // Arrange — the admin-share spelling of the project's own (local) folder.
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("UNC paths exist only on Windows.");
            }

            var policy = new CountingWorkingDirPolicy();
            var attribution = new RunProjectAttribution([Project(_dir)], policy);
            var shareDir = $@"\\localhost\{char.ToLowerInvariant(_dir[0])}${_dir[2..]}";

            // Act
            var projectId = attribution.ProjectIdOf(Run(shareDir));

            // Assert
            Assert.IsNull(projectId);
            Assert.AreEqual(0, policy.ResolveCalls, "a network folder must not be resolved");
        }

        [TestMethod]
        public void ProjectIdOf_RunsInALocalFolder_ResolvesItOncePerRequest()
        {
            // Arrange — control for the counting double: a local folder is resolved, once.
            var policy = new CountingWorkingDirPolicy();
            var project = Project(_dir);
            var attribution = new RunProjectAttribution([project], policy);

            // Act
            var first = attribution.ProjectIdOf(Run(_dir));
            var second = attribution.ProjectIdOf(Run(_dir));

            // Assert
            Assert.AreEqual(project.ProjectId, first);
            Assert.AreEqual(project.ProjectId, second);
            Assert.AreEqual(1, policy.ResolveCalls);
        }

        private static ProjectRecord Project(string dir) => new()
        {
            ProjectId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1",
            Name = "Alpha",
            WorkingDir = dir,
            NormalizedWorkingDir = StubWorkingDirPolicy.Unconfigured.ResolveRealPath(dir),
            CreatedAt = DateTimeOffset.UnixEpoch,
        };

        private static RunRecord Run(string workingDir) => new()
        {
            RunId = "01HV0M5W2K7Z3PXY7ZB9C0NTR2",
            Goal = "g",
            WorkingDir = workingDir,
            CreatedAt = DateTimeOffset.UnixEpoch,
        };

        // The real (unconfigured) policy, counting ResolveRealPath calls.
        private sealed class CountingWorkingDirPolicy : IWorkingDirPolicy
        {
            public int ResolveCalls { get; private set; }

            public bool IsEnforced => StubWorkingDirPolicy.Unconfigured.IsEnforced;

            public IReadOnlyList<string> AllowedRoots => StubWorkingDirPolicy.Unconfigured.AllowedRoots;

            public WorkingDirVerdict Evaluate(string workingDir) => StubWorkingDirPolicy.Unconfigured.Evaluate(workingDir);

            public bool IsAllowed(string workingDir) => StubWorkingDirPolicy.Unconfigured.IsAllowed(workingDir);

            public string ResolveRealPath(string workingDir)
            {
                ResolveCalls++;
                return StubWorkingDirPolicy.Unconfigured.ResolveRealPath(workingDir);
            }

            public RunsRootOverlap EvaluateRunsRootOverlap(string workingDir) => StubWorkingDirPolicy.Unconfigured.EvaluateRunsRootOverlap(workingDir);

            public string RunsRoot => StubWorkingDirPolicy.Unconfigured.RunsRoot;
        }
    }
}
