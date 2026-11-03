using AQueen.App.Business.Project;
using AQueen.App.Business.Run;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.App.DependencyInjection;
using AQueen.Tests.Business.Run;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.Project
{
    // AB#826: GET /api/projects is bounded by Projects:MaxListed — non-archived projects
    // first, each group most recently created first — and archived ones are filtered by the
    // store. The SQLite query is covered by EfProjectStoreSqliteTests.
    [TestClass]
    public class ProjectListingTests
    {
        private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

        private InMemoryRunIndex _index;
        private InMemoryProjectStore _store;

        [TestInitialize]
        public void Setup()
        {
            _index = new InMemoryRunIndex(TimeProvider.System);
            _store = new InMemoryProjectStore(new SteppingClock(Start), _index);
        }

        [TestMethod]
        public async Task GetProjectsAsync_MoreProjectsThanTheCap_ReturnsTheMostRecentByName()
        {
            // Arrange
            Add("Charlie");
            Add("Bravo");
            Add("Alpha");
            var facade = FacadeWith(maxListed: 2);

            // Act
            var result = await facade.GetProjectsAsync(includeArchived: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            CollectionAssert.AreEqual(new[] { "Alpha", "Bravo" }, result.Value.Select(p => p.Name).ToArray());
        }

        [TestMethod]
        public async Task GetProjectsAsync_IncludeArchivedOverTheCap_KeepsNonArchivedBeforeNewerArchived()
        {
            // Arrange — the non-archived project is the oldest.
            Add("Alpha");
            _store.Archive(Add("Bravo").ProjectId);
            _store.Archive(Add("Charlie").ProjectId);
            var facade = FacadeWith(maxListed: 2);

            // Act
            var result = await facade.GetProjectsAsync(includeArchived: true).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            CollectionAssert.AreEqual(new[] { "Alpha", "Charlie" }, result.Value.Select(p => p.Name).ToArray());
        }

        [TestMethod]
        public async Task GetProjectsAsync_WithoutArchived_LeavesArchivedOutOfTheCap()
        {
            // Arrange — two newer archived projects would fill a cap of 2.
            Add("Alpha");
            _store.Archive(Add("Bravo").ProjectId);
            _store.Archive(Add("Charlie").ProjectId);
            var facade = FacadeWith(maxListed: 2);

            // Act
            var result = await facade.GetProjectsAsync(includeArchived: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            CollectionAssert.AreEqual(new[] { "Alpha" }, result.Value.Select(p => p.Name).ToArray());
        }

        [TestMethod]
        public async Task GetProjectsAsync_CappedListing_KeepsTaskStatsOfListedProjects()
        {
            // Arrange — a folder-only run in Bravo's folder, where an archived older project sat.
            var old = Add("Old", "bravo");
            _store.Archive(old.ProjectId);
            Add("Bravo", "bravo");
            _index.Register("g", Dir("bravo"));
            var facade = FacadeWith(maxListed: 1);

            // Act
            var result = await facade.GetProjectsAsync(includeArchived: true).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual(1, result.Value.Count);
            Assert.AreEqual("Bravo", result.Value[0].Name);
            Assert.AreEqual(1, result.Value[0].ActiveTaskCount);
        }

        [TestMethod]
        [DataRow(null, ProjectsOptions.DefaultMaxListed, DisplayName = "Projects:MaxListed unset")]
        [DataRow("7", 7, DisplayName = "Projects:MaxListed configured")]
        public void AddConfigurations_ProjectsSection_BindsMaxListed(string configured, int expected)
        {
            // Arrange
            var settings = configured is null ? [] : new Dictionary<string, string> { ["Projects:MaxListed"] = configured };
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var services = new ServiceCollection();
            services.AddConfigurations(configuration);
            using var provider = services.BuildServiceProvider();

            // Act
            var options = provider.GetRequiredService<IOptions<ProjectsOptions>>().Value;

            // Assert
            Assert.AreEqual(expected, options.MaxListed);
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(-1)]
        public void Validate_MaxListedBelowOne_NamesTheSetting(int maxListed)
        {
            // Act
            var error = ProjectsOptions.Validate(new ProjectsOptions { MaxListed = maxListed });

            // Assert
            Assert.IsNotNull(error);
            StringAssert.Contains(error, "Projects:MaxListed");
        }

        private ProjectFacade FacadeWith(int maxListed)
            => new(
                _store, _index, StubWorkingDirPolicy.Unconfigured, new UncommittedChangesProbe(NullLogger<UncommittedChangesProbe>.Instance),
                new ProjectLifecycleGate(), Options.Create(new ProjectsOptions { MaxListed = maxListed }), NullLogger<ProjectFacade>.Instance);

        private ProjectRecord Add(string name, string folder = null)
        {
            var dir = Dir(folder ?? name.ToLowerInvariant());
            var write = _store.Create(new ProjectDraft(name, dir, StubWorkingDirPolicy.Unconfigured.ResolveRealPath(dir), null, RunMode.Governed));
            Assert.AreEqual(ProjectWriteStatus.Saved, write.Status);
            return write.Project;
        }

        private static string Dir(string name) => Path.Combine(Path.GetTempPath(), "aqueen-listing-tests", name);

        private sealed class SteppingClock(DateTimeOffset start) : TimeProvider
        {
            private DateTimeOffset _now = start;

            public override DateTimeOffset GetUtcNow()
            {
                _now = _now.AddMinutes(1);
                return _now;
            }
        }
    }
}
