using AQueen.App.Data.Runs;
using AQueen.Messages;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Data.Runs
{
    // AB#827 / AB#828 / AB#816: EfRunIndex transitions are status-conditioned UPDATEs
    // against the real SQLite provider — the expected-status swap, the live-only claim,
    // and that a final status is never overwritten.
    [TestClass]
    public class EfRunIndexTransitionSqliteTests : SqliteIntegrationTestBase
    {
        private EfRunIndex _index;

        [TestInitialize]
        public void Setup() => _index = new EfRunIndex(Factory, SteppingClockFrom(DateTimeOffset.Parse("2026-01-01T00:00:00Z")));

        [TestMethod]
        public void MarkStopped_ExpectingPending_StopsAPendingRun()
        {
            // Arrange
            var runId = _index.Register("g", "wd").RunId;

            // Act
            var stopped = _index.MarkStopped(runId, RunInterruption.StoppedReason, RunStopReason.Owner, RunStatus.Pending);

            // Assert
            Assert.IsTrue(stopped);
            var record = _index.Get(runId);
            Assert.AreEqual(RunStatus.Stopped, record.Status);
            Assert.AreEqual(RunInterruption.StoppedReason, record.Error);
            Assert.IsNotNull(record.CompletedAt);
        }

        [TestMethod]
        public void MarkStopped_ExpectingPending_LosesToAClaimedRun_AndLeavesItRunning()
        {
            // Arrange — the executor claimed the run first.
            var runId = _index.Register("g", "wd").RunId;
            Assert.IsTrue(_index.MarkRunning(runId));

            // Act
            var stopped = _index.MarkStopped(runId, RunInterruption.StoppedReason, RunStopReason.Owner, RunStatus.Pending);

            // Assert
            Assert.IsFalse(stopped);
            var record = _index.Get(runId);
            Assert.AreEqual(RunStatus.Running, record.Status);
            Assert.IsNull(record.Error);
            Assert.IsNull(record.CompletedAt);
        }

        [TestMethod]
        public void MarkRunning_OnAnOwnerStoppedRun_IsRefused()
        {
            // Arrange
            var runId = _index.Register("g", "wd").RunId;
            _index.MarkStopped(runId, RunInterruption.StoppedReason, RunStopReason.Owner, RunStatus.Pending);

            // Act
            var claimed = _index.MarkRunning(runId);

            // Assert
            Assert.IsFalse(claimed, "a run stopped while queued must not be claimed");
            Assert.AreEqual(RunStatus.Stopped, _index.Get(runId).Status);
        }

        [TestMethod]
        public void MarkRunning_OnAnInterruptedRun_ClaimsIt()
        {
            // Arrange
            var runId = _index.Register("g", "wd").RunId;
            _index.MarkRunning(runId);
            _index.MarkStopped(runId, RunInterruption.InterruptedReason, RunStopReason.HostRestart);

            // Act
            var claimed = _index.MarkRunning(runId);

            // Assert
            Assert.IsTrue(claimed, "an interrupted run stays resumable");
            var record = _index.Get(runId);
            Assert.AreEqual(RunStatus.Running, record.Status);
            Assert.IsNull(record.Error, "the claim clears the interruption reason");
            Assert.IsNull(record.CompletedAt, "a running run has no end time");
        }

        [TestMethod]
        public void ResumedRun_EndingStopped_IsFinal_NotLive()
        {
            // Arrange — interrupted, claimed again, then stopped by its outcome.
            var runId = _index.Register("g", "wd").RunId;
            _index.MarkRunning(runId);
            _index.MarkStopped(runId, RunInterruption.InterruptedReason, RunStopReason.HostRestart);
            _index.MarkRunning(runId);

            // Act
            _index.Complete(runId, SucceededOutcome() with { Result = OutcomeResult.Stopped });

            // Assert
            var record = _index.Get(runId);
            Assert.AreEqual(RunStatus.Stopped, record.Status);
            Assert.IsFalse(RunInterruption.IsLive(record.Status, record.Error), "a stopped outcome must not read as resumable");
            Assert.IsFalse(_index.MarkRunning(runId));
        }

        [TestMethod]
        public void MarkStopped_AfterComplete_DoesNotOverwriteSucceeded()
        {
            // Arrange
            var runId = _index.Register("g", "wd").RunId;
            _index.MarkRunning(runId);
            Assert.IsTrue(_index.Complete(runId, SucceededOutcome()));

            // Act
            var stopped = _index.MarkStopped(runId, RunInterruption.StoppedReason, RunStopReason.Owner);
            var failed = _index.Fail(runId, "late", RunStopReason.Error);

            // Assert
            Assert.IsFalse(stopped);
            Assert.IsFalse(failed);
            var record = _index.Get(runId);
            Assert.AreEqual(RunStatus.Succeeded, record.Status);
            Assert.IsNull(record.Error);
            Assert.IsNotNull(record.Outcome);
        }

        [TestMethod]
        public void Fail_ExpectingRunning_ClosesARunningRun_ButNotAPendingOne()
        {
            // Arrange
            var running = _index.Register("running", "wd").RunId;
            _index.MarkRunning(running);
            var pending = _index.Register("pending", "wd").RunId;

            // Act
            var closedRunning = _index.Fail(running, RunInterruption.NotResumableReason, RunStopReason.Error, RunStatus.Running);
            var closedPending = _index.Fail(pending, RunInterruption.NotResumableReason, RunStopReason.Error, RunStatus.Running);

            // Assert
            Assert.IsTrue(closedRunning);
            Assert.AreEqual(RunStatus.Failed, _index.Get(running).Status);
            Assert.AreEqual(RunInterruption.NotResumableReason, _index.Get(running).Error);
            Assert.IsFalse(closedPending);
            Assert.AreEqual(RunStatus.Pending, _index.Get(pending).Status);
        }

        [TestMethod]
        public void Transitions_OnAnUnknownRun_ReturnFalse()
        {
            // Arrange
            const string unknown = "01HV0M5W2K7Z3PXY7ZB9C0NTR1";

            // Act + Assert
            Assert.IsFalse(_index.MarkRunning(unknown));
            Assert.IsFalse(_index.Complete(unknown, SucceededOutcome()));
            Assert.IsFalse(_index.Fail(unknown, "x", RunStopReason.Error));
            Assert.IsFalse(_index.MarkStopped(unknown, "x", RunStopReason.Owner, RunStatus.Pending));
        }

        [TestMethod]
        public void MarkStopped_ExpectingStopped_MatchesOnlyAnInterruptedRun()
        {
            // Arrange
            var interrupted = _index.Register("interrupted", "wd").RunId;
            _index.MarkRunning(interrupted);
            _index.MarkStopped(interrupted, RunInterruption.InterruptedReason, RunStopReason.HostRestart);
            var ownerStopped = _index.Register("owner", "wd").RunId;
            _index.MarkStopped(ownerStopped, RunInterruption.StoppedReason, RunStopReason.Owner);

            // Act
            var stoppedInterrupted = _index.MarkStopped(interrupted, RunInterruption.StoppedReason, RunStopReason.Owner, RunStatus.Stopped);
            var stoppedFinal = _index.MarkStopped(ownerStopped, "other", RunStopReason.Owner, RunStatus.Stopped);

            // Assert
            Assert.IsTrue(stoppedInterrupted);
            Assert.AreEqual(RunInterruption.StoppedReason, _index.Get(interrupted).Error);
            Assert.IsFalse(stoppedFinal, "a final Stopped is never a swap's starting point");
            Assert.AreEqual(RunInterruption.StoppedReason, _index.Get(ownerStopped).Error);
        }

        [TestMethod]
        [DataRow(RunStatus.Succeeded)]
        [DataRow(RunStatus.Failed)]
        public void Transitions_ExpectingAFinalStatus_AreRejected(RunStatus final)
        {
            // Arrange
            var runId = _index.Register("g", "wd").RunId;

            // Act + Assert
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _index.MarkStopped(runId, "x", RunStopReason.Owner, final));
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _index.Fail(runId, "x", RunStopReason.Error, final));
            Assert.AreEqual(RunStatus.Pending, _index.Get(runId).Status);
        }

        private static Outcome SucceededOutcome() => new(
            RunId: Ulid.New(),
            ContractId: Ulid.New(),
            TaskId: Ulid.New(),
            Result: OutcomeResult.Success,
            TotalSteps: 1,
            TotalDurationMs: 1,
            TotalUsage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0")),
            SuccessCriteria: [],
            CriticVerdict: CriticVerdict.Pass,
            CriticNotes: "ok",
            FailureHandling: null);
    }
}
