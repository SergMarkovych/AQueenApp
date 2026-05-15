using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Dto;
using AQueen.Messages;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.Run
{
    [TestClass]
    public class RunFacadeTests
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
            Directory.CreateDirectory(_workingDir);
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-runs-{Guid.NewGuid():N}");

            _queue = new RunQueue();
            _index = new InMemoryRunIndex(TimeProvider.System);
            _facade = new RunFacade(_index, _queue, new RunStore(_runsRoot), NullLogger<RunFacade>.Instance);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task StartRunAsync_ValidRequest_RegistersPendingAndEnqueues()
        {
            var result = await _facade.StartRunAsync(new RunRequestDto
            {
                Goal = "make the tests pass",
                WorkingDir = _workingDir,
            }).ConfigureAwait(false);

            Assert.IsTrue(result.IsSuccess, "Expected success for a valid request.");
            Assert.IsFalse(string.IsNullOrEmpty(result.Value.RunId));
            Assert.AreEqual(RunStatus.Pending, result.Value.Status);

            // The run id was enqueued for background execution.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            string dequeued = null;
            await foreach (var id in _queue.DequeueAllAsync(cts.Token).ConfigureAwait(false))
            {
                dequeued = id;
                break;
            }
            Assert.AreEqual(result.Value.RunId, dequeued);
        }

        [TestMethod]
        public async Task StartRunAsync_MissingGoal_Fails()
        {
            var result = await _facade.StartRunAsync(new RunRequestDto
            {
                Goal = "   ",
                WorkingDir = _workingDir,
            }).ConfigureAwait(false);

            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual("ERRRUN001", result.Error.Code);
        }

        [TestMethod]
        public async Task StartRunAsync_NonExistentWorkingDir_Fails()
        {
            var result = await _facade.StartRunAsync(new RunRequestDto
            {
                Goal = "make the tests pass",
                WorkingDir = Path.Combine(Path.GetTempPath(), $"does-not-exist-{Guid.NewGuid():N}"),
            }).ConfigureAwait(false);

            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual("ERRRUN002", result.Error.Code);
        }

        [TestMethod]
        public async Task GetRunAsync_UnknownRunId_Fails404()
        {
            var result = await _facade.GetRunAsync("01HV0M5W2K7Z3PXY7ZB9C0NTR1").ConfigureAwait(false);

            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual("ERRRUN404", result.Error.Code);
        }

        [TestMethod]
        public async Task GetRunAsync_AfterStart_ReturnsPendingRecord()
        {
            var started = await _facade.StartRunAsync(new RunRequestDto
            {
                Goal = "make the tests pass",
                WorkingDir = _workingDir,
            }).ConfigureAwait(false);

            var result = await _facade.GetRunAsync(started.Value.RunId).ConfigureAwait(false);

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(started.Value.RunId, result.Value.RunId);
            Assert.AreEqual(RunStatus.Pending, result.Value.Status);
            Assert.AreEqual("make the tests pass", result.Value.Goal);
            Assert.IsNull(result.Value.Outcome);
        }

        [TestMethod]
        public async Task GetLedgerAsync_NoLedgerFileYet_ReturnsEmptyList()
        {
            var started = await _facade.StartRunAsync(new RunRequestDto
            {
                Goal = "make the tests pass",
                WorkingDir = _workingDir,
            }).ConfigureAwait(false);

            var result = await _facade.GetLedgerAsync(started.Value.RunId).ConfigureAwait(false);

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(0, result.Value.Count);
        }
    }
}
