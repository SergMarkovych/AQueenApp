using AQueen.App.Data.Runs;
using AQueen.Messages;
using AQueen.Tests.TestBase;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Data.Runs
{
    // AB#887: both run indexes keep a resumed run's pause while it is Pending (ResumedPause), so
    // the executor can check the working tree again right before it claims the run. The claim
    // clears it; a refused claim puts the run back to Paused on it; an end clears it.
    internal static class ResumedPauseChecks
    {
        private static readonly DateTimeOffset PausedAt = DateTimeOffset.Parse("2026-01-02T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

        public static readonly RunPause Pause = new(3, "which db?", PausedAt, PausedAt.AddDays(7), "tree");

        public static void Resume_KeepsThePauseAsResumedPause(IRunIndex index)
        {
            // Arrange
            var runId = PausedRun(index);

            // Act
            var resumed = index.ResumePaused(runId);

            // Assert
            Assert.IsTrue(resumed);
            var record = index.Get(runId);
            Assert.AreEqual(RunStatus.Pending, record.Status);
            Assert.IsNull(record.Pause, "a Pending run is not Paused");
            Assert.AreEqual(Pause, record.ResumedPause);
            Assert.AreEqual(Pause, index.GetAll().Single(r => r.RunId == runId).ResumedPause);
        }

        public static void Claim_ClearsTheResumedPause(IRunIndex index)
        {
            // Arrange
            var runId = PausedRun(index);
            index.ResumePaused(runId);

            // Act
            var claimed = index.MarkRunning(runId);

            // Assert
            Assert.IsTrue(claimed);
            Assert.IsNull(index.Get(runId).ResumedPause);
            Assert.IsFalse(index.ReturnToPaused(runId), "a claimed run has no pause to go back to");
        }

        public static void ReturnToPaused_RestoresThePause(IRunIndex index)
        {
            // Arrange
            var runId = PausedRun(index);
            index.ResumePaused(runId);

            // Act
            var returned = index.ReturnToPaused(runId);

            // Assert
            Assert.IsTrue(returned);
            var record = index.Get(runId);
            Assert.AreEqual(RunStatus.Paused, record.Status);
            Assert.AreEqual(Pause, record.Pause, "the same question, expiry and fingerprint");
            Assert.IsNull(record.ResumedPause);
            Assert.IsNull(record.CompletedAt, "a pause is not an end");
        }

        public static void ReturnToPaused_OfARunNeverPaused_IsRefused(IRunIndex index)
        {
            // Arrange
            var runId = index.Register("goal", "wd").RunId;

            // Act
            var returned = index.ReturnToPaused(runId);

            // Assert
            Assert.IsFalse(returned);
            Assert.AreEqual(RunStatus.Pending, index.Get(runId).Status);
            Assert.IsNull(index.Get(runId).ResumedPause);
        }

        public static void StopWhileQueued_ClearsTheResumedPause(IRunIndex index)
        {
            // Arrange
            var runId = PausedRun(index);
            index.ResumePaused(runId);

            // Act
            var stopped = index.MarkStopped(runId, RunInterruption.StoppedReason, RunStatus.Pending);

            // Assert
            Assert.IsTrue(stopped);
            Assert.IsNull(index.Get(runId).ResumedPause);
            Assert.IsFalse(index.ReturnToPaused(runId), "a stopped run never goes back to Paused");
            Assert.AreEqual(RunStatus.Stopped, index.Get(runId).Status);
        }

        private static string PausedRun(IRunIndex index)
        {
            var runId = index.Register("goal", "wd").RunId;
            index.MarkRunning(runId);
            Assert.IsTrue(index.MarkPaused(runId, Pause), "control: the run pauses");
            return runId;
        }
    }

    [TestClass]
    public class EfRunIndexResumedPauseSqliteTests : SqliteIntegrationTestBase
    {
        [TestMethod]
        public void ResumePaused_KeepsThePauseAsResumedPause()
            => ResumedPauseChecks.Resume_KeepsThePauseAsResumedPause(Index());

        [TestMethod]
        public void MarkRunning_ClearsTheResumedPause()
            => ResumedPauseChecks.Claim_ClearsTheResumedPause(Index());

        [TestMethod]
        public void ReturnToPaused_RestoresThePause()
            => ResumedPauseChecks.ReturnToPaused_RestoresThePause(Index());

        [TestMethod]
        public void ReturnToPaused_OfARunNeverPaused_IsRefused()
            => ResumedPauseChecks.ReturnToPaused_OfARunNeverPaused_IsRefused(Index());

        [TestMethod]
        public void MarkStopped_WhileQueued_ClearsTheResumedPause()
            => ResumedPauseChecks.StopWhileQueued_ClearsTheResumedPause(Index());

        private EfRunIndex Index() => new(Factory, TimeProvider.System);
    }

    [TestClass]
    public class InMemoryRunIndexResumedPauseTests
    {
        [TestMethod]
        public void ResumePaused_KeepsThePauseAsResumedPause()
            => ResumedPauseChecks.Resume_KeepsThePauseAsResumedPause(new InMemoryRunIndex(TimeProvider.System));

        [TestMethod]
        public void MarkRunning_ClearsTheResumedPause()
            => ResumedPauseChecks.Claim_ClearsTheResumedPause(new InMemoryRunIndex(TimeProvider.System));

        [TestMethod]
        public void ReturnToPaused_RestoresThePause()
            => ResumedPauseChecks.ReturnToPaused_RestoresThePause(new InMemoryRunIndex(TimeProvider.System));

        [TestMethod]
        public void ReturnToPaused_OfARunNeverPaused_IsRefused()
            => ResumedPauseChecks.ReturnToPaused_OfARunNeverPaused_IsRefused(new InMemoryRunIndex(TimeProvider.System));

        [TestMethod]
        public void MarkStopped_WhileQueued_ClearsTheResumedPause()
            => ResumedPauseChecks.StopWhileQueued_ClearsTheResumedPause(new InMemoryRunIndex(TimeProvider.System));
    }
}
