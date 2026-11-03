using System.Linq;
using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Dto;
using AQueen.Messages;
using AQueen.Tests.TestBase;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.Run
{
    [TestClass]
    public class RunListingTests
    {
        private string _workingDir;
        private string _runsRoot;
        private RunQueue _queue;
        private InMemoryRunIndex _index;
        private RunFacade _facade;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-wd-{Guid.NewGuid():N}");
            DotNetFolders.Seed(Directory.CreateDirectory(_workingDir).FullName);
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-runs-{Guid.NewGuid():N}");

            _queue = new RunQueue();
            _index = new InMemoryRunIndex(TimeProvider.System);
            _facade = new RunFacade(
                _index, _queue, new RunStore(_runsRoot), new RunCancellationRegistry(_index), new StubRunInputAwaiter(), StubWorkingDirPolicy.Unconfigured,
                new InMemoryProjectStore(TimeProvider.System), AQueen.Tests.TestBase.PhaseRecorders.For(new RunStore(_runsRoot)),
                AQueen.Tests.TestBase.PauseServices.For(_index), NullLogger<RunFacade>.Instance);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task GetRunsAsync_ReturnsAllRegisteredRuns()
        {
            var first = await _facade.StartRunAsync(new RunRequestDto
            {
                Goal = "first goal",
                WorkingDir = _workingDir,
            }).ConfigureAwait(false);

            var second = await _facade.StartRunAsync(new RunRequestDto
            {
                Goal = "second goal",
                WorkingDir = _workingDir,
            }).ConfigureAwait(false);

            Assert.IsTrue(first.IsSuccess, "Expected the first run to register.");
            Assert.IsTrue(second.IsSuccess, "Expected the second run to register.");

            var result = await _facade.GetRunsAsync().ConfigureAwait(false);

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(2, result.Value.Count);

            var ids = result.Value.Select(r => r.RunId).ToList();
            CollectionAssert.Contains(ids, first.Value.RunId);
            CollectionAssert.Contains(ids, second.Value.RunId);
        }
    }
}
