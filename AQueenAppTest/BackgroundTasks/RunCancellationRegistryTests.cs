using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using AQueen.App.BackgroundTasks;
using AQueen.App.Data.Runs;
using AQueen.Messages;
using AQueen.Types;
using AQueen.Types.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#502: the per-run cancellation registry that threads a /control stop through
    // to the executor's run token. Pure in-memory; no DI, no async.
    [TestClass]
    public class RunCancellationRegistryTests
    {
        private readonly InMemoryRunIndex _index = new(TimeProvider.System);
        [TestMethod]
        public void Register_ReturnsToken_ThatCancelsOnCancel()
        {
            // Retrieve
            var registry = new RunCancellationRegistry(_index);
            var token = registry.Register("run-1", CancellationToken.None);

            // Capture
            registry.Cancel("run-1");

            // Assert — the token handed to the run fires when the run is cancelled by id.
            Assert.IsTrue(token.IsCancellationRequested);
        }

        [TestMethod]
        public void Cancel_UnknownRun_IsNoOp()
        {
            // Retrieve
            var registry = new RunCancellationRegistry(_index);
            var token = registry.Register("run-1", CancellationToken.None);

            // Capture — cancelling a different id must not touch run-1.
            registry.Cancel("run-absent");

            // Assert
            Assert.IsFalse(token.IsCancellationRequested, "Cancelling an unknown run must not cancel other runs.");
        }

        [TestMethod]
        public void Cancel_BeforeRegister_RegisterReturnsAlreadyCancelledToken()
        {
            // Retrieve — the run is still queued: nothing registered under its id yet.
            var registry = new RunCancellationRegistry(_index);
            var queued = QueuedRunId();

            // Capture — the cancel lands first (tombstone), then the executor registers.
            registry.Cancel(queued);
            var token = registry.Register(queued, CancellationToken.None);

            // Assert — the queued run cannot escape the cancel.
            Assert.IsTrue(token.IsCancellationRequested,
                "A cancel requested before Register must yield an already-cancelled token.");
        }

        [TestMethod]
        public void CancelBeforeRegister_TombstoneIsConsumed_ByTheFirstRegister()
        {
            // Retrieve
            var registry = new RunCancellationRegistry(_index);
            var queued = QueuedRunId();
            registry.Cancel(queued);
            registry.Register(queued, CancellationToken.None);
            registry.Unregister(queued);

            // Capture — a later legitimate re-register of the same id.
            var second = registry.Register(queued, CancellationToken.None);

            // Assert — the tombstone fired once and is gone; it does not poison later runs.
            Assert.IsFalse(second.IsCancellationRequested, "A consumed tombstone must not cancel a later registration.");
        }

        [TestMethod]
        public void Unregister_DropsAPendingTombstone()
        {
            // Retrieve
            var registry = new RunCancellationRegistry(_index);
            var queued = QueuedRunId();
            registry.Cancel(queued);

            // Capture — the run is torn down without ever registering, then re-registers.
            registry.Unregister(queued);
            var token = registry.Register(queued, CancellationToken.None);

            // Assert
            Assert.IsFalse(token.IsCancellationRequested, "Unregister must drop the pending tombstone.");
        }

        [TestMethod]
        public void RegisteredToken_CancelsWhenHostTokenCancels()
        {
            // Retrieve — the per-run token is linked to the host token.
            var registry = new RunCancellationRegistry(_index);
            using var host = new CancellationTokenSource();
            var token = registry.Register("run-1", host.Token);

            // Capture — host shutdown cancels the linked per-run token.
            host.Cancel();

            // Assert
            Assert.IsTrue(token.IsCancellationRequested, "Host-token cancellation must propagate to the linked run token.");
        }

        [TestMethod]
        public void Unregister_RemovesRun_SoLaterCancelIsNoOp()
        {
            // Retrieve
            var registry = new RunCancellationRegistry(_index);
            var token = registry.Register("run-1", CancellationToken.None);

            // Capture — the run finished and unregistered; a late stop must not throw.
            registry.Unregister("run-1");
            registry.Cancel("run-1");

            // Assert — the disposed token never observed the late cancel.
            Assert.IsFalse(token.IsCancellationRequested, "Cancel after Unregister must be a no-op on the removed run.");
        }

        [TestMethod]
        public void Unregister_Twice_IsSafe()
        {
            // Retrieve
            var registry = new RunCancellationRegistry(_index);
            registry.Register("run-1", CancellationToken.None);

            // Capture — a double unregister (e.g. finally + a defensive caller) must not throw.
            registry.Unregister("run-1");
            registry.Unregister("run-1");

            // Assert — reaching here without an exception is the assertion; a subsequent
            // cancel on the gone run is still a no-op.
            registry.Cancel("run-1");
        }

        [TestMethod]
        public void ReRegister_SameId_RepointsToNewToken()
        {
            // Retrieve — a re-queued run registers again under the same id.
            var registry = new RunCancellationRegistry(_index);
            var first = registry.Register("run-1", CancellationToken.None);
            var second = registry.Register("run-1", CancellationToken.None);

            // Capture
            registry.Cancel("run-1");

            // Assert — cancel hits the current registration; the stale one was dropped.
            Assert.IsTrue(second.IsCancellationRequested, "Cancel must target the latest registration.");
            Assert.IsFalse(first.IsCancellationRequested, "The superseded registration must no longer be cancellable by id.");
        }

        [TestMethod]
        public async Task Cancel_RacingUnregister_NeverThrows()
        {
            // The live race the ObjectDisposedException guard exists for: a /control stop
            // (Cancel) and the run's finally (Unregister -> Dispose) hit the same id at the
            // same instant. Without the guard, Cancel can hit a just-disposed CTS and throw.
            var registry = new RunCancellationRegistry(_index);
            var failures = new ConcurrentBag<Exception>();

            for (var i = 0; i < 2000; i++)
            {
                var id = "run-" + i.ToString(CultureInfo.InvariantCulture);
                registry.Register(id, CancellationToken.None);

                var cancel = Task.Run(() =>
                {
                    try { registry.Cancel(id); }
                    catch (Exception ex) { failures.Add(ex); }
                });
                var unregister = Task.Run(() =>
                {
                    try { registry.Unregister(id); }
                    catch (Exception ex) { failures.Add(ex); }
                });
                await Task.WhenAll(cancel, unregister).ConfigureAwait(false);
            }

            Assert.AreEqual(
                0,
                failures.Count,
                "Cancel racing Unregister must never throw: "
                    + string.Join("; ", failures.Select(e => e.GetType().Name)));
        }

        [TestMethod]
        public void Cancel_RunningRunNotYetRegistered_RegisterReturnsAlreadyCancelledToken()
        {
            // Retrieve — the executor marks the run Running before it registers its token.
            var registry = new RunCancellationRegistry(_index);
            var runId = QueuedRunId();
            _index.MarkRunning(runId);

            // Capture — the cancel lands in that window, then the executor registers.
            registry.Cancel(runId);
            var token = registry.Register(runId, CancellationToken.None);

            // Assert
            Assert.IsTrue(token.IsCancellationRequested,
                "A cancel for a Running run that has not registered yet must still be tombstoned.");
        }

        [TestMethod]
        [DataRow(RunStatus.Succeeded)]
        [DataRow(RunStatus.Failed)]
        [DataRow(RunStatus.Stopped)]
        public void Cancel_TerminalRun_LeavesNoTombstone(RunStatus terminal)
        {
            // Retrieve — the run finished and Unregistered before the late cancel arrived.
            var registry = new RunCancellationRegistry(_index);
            var runId = QueuedRunId();
            registry.Register(runId, CancellationToken.None);
            _index.Get(runId).Status = terminal;
            registry.Unregister(runId);

            // Capture — the late cancel, then a later registration under the same id (a resume).
            registry.Cancel(runId);
            var token = registry.Register(runId, CancellationToken.None);

            // Assert
            Assert.IsFalse(token.IsCancellationRequested,
                "A cancel for a terminal run must not leave a tombstone that poisons a later registration.");
        }

        [TestMethod]
        public void Cancel_UnknownRun_LeavesNoTombstone()
        {
            // Retrieve — no index record under this id.
            var registry = new RunCancellationRegistry(_index);

            // Capture
            registry.Cancel("run-absent");
            var token = registry.Register("run-absent", CancellationToken.None);

            // Assert
            Assert.IsFalse(token.IsCancellationRequested, "A cancel for an unknown run must not leave a tombstone.");
        }

        [TestMethod]
        public void Cancel_RunTurnsTerminalAfterTombstoneAdded_DropsTheTombstone()
        {
            // Retrieve — live on the first read, terminal on the re-read: the run finished
            // (and Unregistered) between the liveness check and the tombstone landing.
            var index = new SequencedStatusIndex(RunStatus.Running, RunStatus.Succeeded);
            var registry = new RunCancellationRegistry(index);

            // Capture
            registry.Cancel("run-racing");
            var token = registry.Register("run-racing", CancellationToken.None);

            // Assert
            Assert.IsFalse(token.IsCancellationRequested,
                "A tombstone added for a run that turned terminal must be dropped by the cancel itself.");
        }

        [TestMethod]
        public void Cancel_RunStillLiveOnReRead_KeepsTheTombstone()
        {
            // Retrieve — live on both reads: the run's own Register/Unregister owns the tombstone.
            var index = new SequencedStatusIndex(RunStatus.Pending, RunStatus.Running);
            var registry = new RunCancellationRegistry(index);

            // Capture
            registry.Cancel("run-racing");
            var token = registry.Register("run-racing", CancellationToken.None);

            // Assert
            Assert.IsTrue(token.IsCancellationRequested, "A tombstone for a still-live run must survive the re-read.");
        }

        private string QueuedRunId() => _index.Register("goal", Path.GetTempPath()).RunId;

        // IRunIndex whose Get reports the given statuses in order (the last one repeats),
        // to place a run's terminal transition between the registry's two reads.
        private sealed class SequencedStatusIndex(params RunStatus[] statuses) : IRunIndex
        {
            private int _reads;

            public RunRecord Get(string runId) => new()
            {
                RunId = runId,
                Goal = "goal",
                WorkingDir = "wd",
                CreatedAt = DateTimeOffset.UnixEpoch,
                Status = statuses[Math.Min(_reads++, statuses.Length - 1)],
            };

            public RunRecord Register(string goal, string workingDir, string channelId = null, DomainContext domain = null, AQueen.Types.Enums.RunMode mode = AQueen.Types.Enums.RunMode.Governed)
                => throw new NotSupportedException();

            public IReadOnlyList<RunRecord> GetAll() => throw new NotSupportedException();

            public void MarkRunning(string runId) => throw new NotSupportedException();

            public void Complete(string runId, Outcome outcome) => throw new NotSupportedException();

            public void Fail(string runId, string error) => throw new NotSupportedException();

            public void MarkStopped(string runId, string reason) => throw new NotSupportedException();
        }
    }
}
