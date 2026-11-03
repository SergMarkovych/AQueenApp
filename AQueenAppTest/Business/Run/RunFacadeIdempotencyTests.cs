using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Dto;
using AQueen.Tests.TestBase;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.Run
{
    // AB#857: a start the client could not confirm (a timeout, a dropped connection) is
    // retried with the same Idempotency-Key, and must not start the task twice. Also the
    // follow-up lineage (followsRunId) a start can carry.
    [TestClass]
    public class RunFacadeIdempotencyTests
    {
        private const string Key = "dialog-0f1e2d3c4b5a";

        private string _dir;
        private string _runsRoot;
        private ManualClock _clock;
        private InMemoryRunIndex _index;
        private RunQueue _queue;
        private RunFacade _facade;

        [TestInitialize]
        public void Setup()
        {
            _dir = DotNetFolders.Seed(Directory.CreateTempSubdirectory("aqueen-idem-").FullName);
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-idem-runs-{Guid.NewGuid():N}");
            _clock = new ManualClock(new DateTimeOffset(2026, 10, 27, 12, 0, 0, TimeSpan.Zero));
            _index = new InMemoryRunIndex(_clock);
            _queue = new RunQueue();
            var runStore = new RunStore(_runsRoot);
            _facade = new RunFacade(
                _index, _queue, runStore, new RunCancellationRegistry(_index), new StubRunInputAwaiter(), StubWorkingDirPolicy.Unconfigured,
                new InMemoryProjectStore(_clock, _index), AQueen.Tests.TestBase.PhaseRecorders.For(runStore),
                AQueen.Tests.TestBase.PauseServices.For(_index, runStore), NullLogger<RunFacade>.Instance, _clock);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task StartRunAsync_SameKeyTwice_ReturnsTheFirstRunAndStartsOne()
        {
            // Arrange
            var first = await _facade.StartRunAsync(Request("add tax"), idempotencyKey: Key).ConfigureAwait(false);

            // Act
            var second = await _facade.StartRunAsync(Request("add tax"), idempotencyKey: Key).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(first.IsSuccess, first.Error?.Message);
            Assert.IsTrue(second.IsSuccess, second.Error?.Message);
            Assert.AreEqual(first.Value.RunId, second.Value.RunId);
            Assert.IsFalse(first.Value.Replayed);
            Assert.IsTrue(second.Value.Replayed);
            Assert.AreEqual(1, _index.GetAll().Count, "a repeated key must not register a second run");
            Assert.AreEqual(1, QueuedRunIds().Count, "a repeated key must not enqueue the run again");
        }

        [TestMethod]
        public async Task StartRunAsync_SameKeyDifferentGoal_FailsConflictAndStartsNothingMore()
        {
            // Arrange
            await _facade.StartRunAsync(Request("add tax"), idempotencyKey: Key).ConfigureAwait(false);

            // Act
            var reused = await _facade.StartRunAsync(Request("remove tax"), idempotencyKey: Key).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(reused.IsSuccess);
            Assert.AreEqual(RunErrorCodes.IdempotencyKeyConflict, reused.Error.Code);
            Assert.AreEqual(1, _index.GetAll().Count);
        }

        [TestMethod]
        public async Task StartRunAsync_ConcurrentRequestsWithOneKey_StartOneRun()
        {
            // Arrange
            using var gate = new ManualResetEventSlim(false);
            var starts = Enumerable.Range(0, 16)
                .Select(_ => Task.Run(() =>
                {
                    gate.Wait();
                    return _facade.StartRunAsync(Request("add tax"), idempotencyKey: Key);
                }))
                .ToList();

            // Act
            gate.Set();
            var results = await Task.WhenAll(starts).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(results.All(r => r.IsSuccess), string.Join("; ", results.Where(r => !r.IsSuccess).Select(r => r.Error.Message)));
            Assert.AreEqual(1, results.Select(r => r.Value.RunId).Distinct().Count(), "every request must get the same run");
            Assert.AreEqual(1, results.Count(r => !r.Value.Replayed), "exactly one request starts the run");
            Assert.AreEqual(1, _index.GetAll().Count);
            Assert.AreEqual(1, QueuedRunIds().Count);
        }

        [TestMethod]
        public async Task StartRunAsync_KeyRepeatedAfterItsWindow_FailsConflict()
        {
            // Arrange
            await _facade.StartRunAsync(Request("add tax"), idempotencyKey: Key).ConfigureAwait(false);
            _clock.Advance(RunFacade.IdempotencyWindow + TimeSpan.FromMinutes(1));

            // Act
            var late = await _facade.StartRunAsync(Request("add tax"), idempotencyKey: Key).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(late.IsSuccess);
            Assert.AreEqual(RunErrorCodes.IdempotencyKeyConflict, late.Error.Code);
            Assert.AreEqual(1, _index.GetAll().Count);
        }

        [TestMethod]
        [DataRow("short")]
        [DataRow("has space in it")]
        [DataRow("0123456789012345678901234567890123456789012345678901234567890123456789")]
        public async Task StartRunAsync_MalformedKey_FailsAndStartsNothing(string key)
        {
            // Act
            var result = await _facade.StartRunAsync(Request("add tax"), idempotencyKey: key).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.InvalidIdempotencyKey, result.Error.Code);
            Assert.AreEqual(0, _index.GetAll().Count);
        }

        [TestMethod]
        public async Task GetRunByIdempotencyKeyAsync_FindsTheRunTheKeyStarted()
        {
            // Arrange
            var started = await _facade.StartRunAsync(Request("add tax"), idempotencyKey: Key).ConfigureAwait(false);

            // Act
            var found = await _facade.GetRunByIdempotencyKeyAsync(Key).ConfigureAwait(false);
            var unknown = await _facade.GetRunByIdempotencyKeyAsync("dialog-never-used").ConfigureAwait(false);

            // Assert
            Assert.IsTrue(found.IsSuccess, found.Error?.Message);
            Assert.AreEqual(started.Value.RunId, found.Value.RunId);
            Assert.IsFalse(unknown.IsSuccess);
            Assert.AreEqual(RunErrorCodes.NotFound, unknown.Error.Code);
        }

        [TestMethod]
        public async Task StartRunAsync_FollowsRunId_IsStoredAndReturned()
        {
            // Arrange
            var parent = await _facade.StartRunAsync(Request("add tax")).ConfigureAwait(false);
            var request = Request("also round to cents");
            request.FollowsRunId = parent.Value.RunId;

            // Act
            var child = await _facade.StartRunAsync(request).ConfigureAwait(false);
            var read = await _facade.GetRunAsync(child.Value.RunId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(child.IsSuccess, child.Error?.Message);
            Assert.AreEqual(parent.Value.RunId, _index.Get(child.Value.RunId).FollowsRunId);
            Assert.AreEqual(parent.Value.RunId, read.Value.FollowsRunId);
            Assert.IsNull((await _facade.GetRunAsync(parent.Value.RunId).ConfigureAwait(false)).Value.FollowsRunId);
        }

        [TestMethod]
        public async Task StartRunAsync_FollowsAnUnknownRun_FailsAndStartsNothing()
        {
            // Arrange
            var request = Request("also round to cents");
            request.FollowsRunId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1";

            // Act
            var result = await _facade.StartRunAsync(request).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.FollowsRunNotFound, result.Error.Code);
            Assert.AreEqual(0, _index.GetAll().Count);
        }

        private RunRequestDto Request(string goal) => new() { Goal = goal, WorkingDir = _dir };

        private List<string> QueuedRunIds()
        {
            var ids = new List<string>();
            while (_queue.TryDequeue(out var runId))
            {
                ids.Add(runId);
            }

            return ids;
        }

        private sealed class ManualClock(DateTimeOffset start) : TimeProvider
        {
            private DateTimeOffset _now = start;

            public override DateTimeOffset GetUtcNow() => _now;

            public void Advance(TimeSpan by) => _now += by;
        }
    }
}
