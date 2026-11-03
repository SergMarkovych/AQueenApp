using System.Collections.Concurrent;
using System.Linq;
using AQueen.App.BackgroundTasks;
using AQueen.App.Data.Runs;
using AQueen.Messages;
using AQueen.Types;
using AQueen.Types.Contracts;
using Microsoft.Data.Sqlite;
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
        public async Task Cancel_RacingTerminalThenUnregister_NeverThrows_AndLeavesNoTombstone()
        {
            // The live race the ObjectDisposedException guard exists for: a /control stop
            // (Cancel) and the run's finish (terminal write, then the finally's Unregister ->
            // Dispose) hit the same live run at the same instant. Without the guard, Cancel
            // can hit a just-disposed CTS and throw; without the AB#810 re-read, a Cancel
            // landing after Unregister can strand a tombstone that cancels a later resume.
            var registry = new RunCancellationRegistry(_index);
            var failures = new ConcurrentBag<Exception>();
            var orphaned = new List<string>();

            for (var i = 0; i < 2000; i++)
            {
                var id = QueuedRunId();
                _index.MarkRunning(id);
                registry.Register(id, CancellationToken.None);
                var stop = i % 2 == 0;

                var cancel = Task.Run(() =>
                {
                    try { registry.Cancel(id); }
                    catch (Exception ex) { failures.Add(ex); }
                });
                var finish = Task.Run(() =>
                {
                    try
                    {
                        if (stop)
                        {
                            _index.MarkStopped(id, RunInterruption.StoppedReason, AQueen.Types.Enums.RunStopReason.Owner);
                        }
                        else
                        {
                            _index.Fail(id, "boom", AQueen.Types.Enums.RunStopReason.Error);
                        }

                        registry.Unregister(id);
                    }
                    catch (Exception ex) { failures.Add(ex); }
                });
                await Task.WhenAll(cancel, finish).ConfigureAwait(false);

                if (registry.Register(id, CancellationToken.None).IsCancellationRequested)
                {
                    orphaned.Add(id);
                }

                registry.Unregister(id);
            }

            Assert.AreEqual(
                0,
                failures.Count,
                "Cancel racing the run's finish must never throw: "
                    + string.Join("; ", failures.Select(e => e.GetType().Name)));
            Assert.AreEqual(
                0,
                orphaned.Count,
                "A cancel racing the run's finish must never strand a tombstone: "
                    + string.Join(", ", orphaned.Take(5)));
        }

        [TestMethod]
        public void Cancel_RunningRunNotYetRegistered_RegisterReturnsAlreadyCancelledToken()
        {
            // Retrieve — a Running run whose drive has not registered its token yet (a resumed run still queued).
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
        public void Cancel_InterruptedRunQueuedForResume_RegisterReturnsAlreadyCancelledToken()
        {
            // Retrieve — a run interrupted by host shutdown, re-queued by the resumption scan.
            var registry = new RunCancellationRegistry(_index);
            var runId = QueuedRunId();
            _index.MarkStopped(runId, RunInterruption.InterruptedReason, AQueen.Types.Enums.RunStopReason.HostRestart);

            // Capture — the owner stops it before the resumed drive registers.
            registry.Cancel(runId);
            var token = registry.Register(runId, CancellationToken.None);

            // Assert
            Assert.IsTrue(token.IsCancellationRequested,
                "A stop for an interrupted run awaiting resume must reach its resumed drive.");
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

        [TestMethod]
        public void Cancel_TombstoneIsInPlace_BeforeTheStatusReRead()
        {
            // Retrieve — at the moment of the second status read, a Register stands in for the
            // run's own drive and snapshots whether the tombstone has already landed.
            var index = new SequencedStatusIndex(RunStatus.Running, RunStatus.Succeeded);
            var registry = new RunCancellationRegistry(index);
            bool? tombstonedAtReRead = null;
            index.OnRead = read =>
            {
                if (read == 2)
                {
                    tombstonedAtReRead = registry.Register("run-racing", CancellationToken.None).IsCancellationRequested;
                }
            };

            // Capture
            registry.Cancel("run-racing");

            // Assert — the re-read must come AFTER the add; read before it, a run finishing in
            // between would Unregister ahead of the add and nothing would ever drop the tombstone.
            Assert.IsTrue(tombstonedAtReRead, "The tombstone must already be in place when the status is re-read.");
        }

        [TestMethod]
        public void Cancel_IndexReadFails_DoesNotThrow_AndKeepsTheCancel()
        {
            // Retrieve — the store faults on every read (e.g. SQLite busy).
            var index = new SequencedStatusIndex(RunStatus.Pending) { ThrowOnRead = true };
            var registry = new RunCancellationRegistry(index);

            // Capture
            registry.Cancel("run-unreadable");
            var token = registry.Register("run-unreadable", CancellationToken.None);

            // Assert — a store fault must not surface from Cancel, and the owner's cancel survives.
            Assert.IsTrue(token.IsCancellationRequested, "An unreadable index must keep the tombstone, not drop the cancel.");
        }

        private string QueuedRunId() => _index.Register("goal", Path.GetTempPath()).RunId;

        // IRunIndex whose Get reports the given statuses in order (the last one repeats),
        // to place a run's terminal transition between the registry's two reads. OnRead
        // fires with the 1-based read number before the status is returned.
        private sealed class SequencedStatusIndex(params RunStatus[] statuses) : IRunIndex
        {
            private int _reads;

            public Action<int> OnRead { get; set; }

            public bool ThrowOnRead { get; set; }

            public RunRecord Get(string runId)
            {
                var read = ++_reads;
                OnRead?.Invoke(read);
                if (ThrowOnRead)
                {
                    throw new SqliteException("database is locked", 5);
                }

                return new RunRecord
                {
                    RunId = runId,
                    Goal = "goal",
                    WorkingDir = "wd",
                    CreatedAt = DateTimeOffset.UnixEpoch,
                    Status = statuses[Math.Min(read, statuses.Length) - 1],
                };
            }

            public RunRecord Register(string goal, string workingDir, string channelId = null, DomainContext domain = null, AQueen.Types.Enums.RunMode mode = AQueen.Types.Enums.RunMode.Governed, string projectId = null, AQueen.Types.Enums.RunSource? source = null, Guid? inboxMessageId = null, string idempotencyKey = null, string followsRunId = null, AQueen.Types.Enums.TaskKind kind = AQueen.Types.Enums.TaskKind.FixBug)
                => throw new NotSupportedException();

            public RunRecord FindByIdempotencyKey(string idempotencyKey) => throw new NotSupportedException();

            public IReadOnlyList<RunRecord> GetAll() => throw new NotSupportedException();

            public bool MarkRunning(string runId) => throw new NotSupportedException();

            public bool Complete(string runId, Outcome outcome) => throw new NotSupportedException();

            public bool Fail(string runId, string error, AQueen.Types.Enums.RunStopReason stopReason, RunStatus? expected = null) => throw new NotSupportedException();

            public bool MarkStopped(string runId, string reason, AQueen.Types.Enums.RunStopReason stopReason, RunStatus? expected = null) => throw new NotSupportedException();

            public bool MarkPaused(string runId, RunPause pause) => throw new NotSupportedException();

            public bool ResumePaused(string runId) => throw new NotSupportedException();

            public bool TryCountResume(string runId, int maxResumes) => throw new NotSupportedException();

            public bool RecordAcceptance(string runId, AQueen.Types.Acceptance.RunAcceptanceSummary summary, bool onlyIfUnrecorded = false) => throw new NotSupportedException();

            public bool RecordShip(string runId, RunShip ship, AQueen.Messages.ShipState? expected) => throw new NotSupportedException();
        }
    }
}
