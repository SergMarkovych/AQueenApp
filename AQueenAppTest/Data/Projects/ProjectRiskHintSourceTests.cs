using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.Tests.Business.Run;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Data.Projects
{
    // ADR-0023 D2: the owner hint is the default of the project a run was started for.
    [TestClass]
    public class ProjectRiskHintSourceTests
    {
        private InMemoryRunIndex _index;
        private InMemoryProjectStore _store;
        private ProjectRiskHintSource _source;
        private string _projectId;

        [TestInitialize]
        public void Setup()
        {
            _index = new InMemoryRunIndex(TimeProvider.System);
            _store = new InMemoryProjectStore(TimeProvider.System, _index);
            _source = new ProjectRiskHintSource(_index, _store);
            var dir = Path.Combine(Path.GetTempPath(), "aqueen-hint-tests", "alpha");
            _projectId = _store.Create(new ProjectDraft(
                "Alpha", dir, StubWorkingDirPolicy.Unconfigured.ResolveRealPath(dir), null, RunMode.Governed)).Project.ProjectId;
        }

        [TestMethod]
        public void OwnerHintFor_RunForAProjectWithAHint_IsTheHint()
        {
            // Arrange
            _store.SetDefaultRiskHint(_projectId, RiskClass.Low);
            var runId = _index.Register("goal", "wd", projectId: _projectId).RunId;

            // Act
            var hint = _source.OwnerHintFor(Ulid.Parse(runId));

            // Assert
            Assert.AreEqual(RiskClass.Low, hint);
        }

        [TestMethod]
        public void OwnerHintFor_ProjectWithNoHint_IsNull()
        {
            // Arrange
            var runId = _index.Register("goal", "wd", projectId: _projectId).RunId;

            // Act
            var hint = _source.OwnerHintFor(Ulid.Parse(runId));

            // Assert
            Assert.IsNull(hint);
        }

        [TestMethod]
        public void OwnerHintFor_RunWithNoProject_OrUnknownRun_IsNull()
        {
            // Arrange
            _store.SetDefaultRiskHint(_projectId, RiskClass.Low);
            var runId = _index.Register("goal", "wd").RunId;

            // Act
            var noProject = _source.OwnerHintFor(Ulid.Parse(runId));
            var unknown = _source.OwnerHintFor(Ulid.New());

            // Assert
            Assert.IsNull(noProject);
            Assert.IsNull(unknown);
        }
    }
}
