using AQueen.App.Data.Runs;
using AQueen.Messages;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Data.Runs
{
    // AB#827: InMemoryRunIndex's compare-and-swap under real concurrency — a cancel's
    // Pending -> Stopped and a dequeue's claim racing on the same queued run must end in
    // exactly one of the two, never both and never neither.
    [TestClass]
    public class InMemoryRunIndexTransitionTests
    {
        [TestMethod]
        public async Task StopAndClaim_RacingOnAQueuedRun_ExactlyOneWins()
        {
            // Arrange
            var index = new InMemoryRunIndex(TimeProvider.System);
            var inconsistent = new List<string>();

            for (var i = 0; i < 2000; i++)
            {
                var runId = index.Register("g", "wd").RunId;
                using var start = new ManualResetEventSlim(false);

                // Act
                var stop = Task.Run(() =>
                {
                    start.Wait();
                    return index.MarkStopped(runId, RunInterruption.StoppedReason, RunStatus.Pending);
                });
                var claim = Task.Run(() =>
                {
                    start.Wait();
                    return index.MarkRunning(runId);
                });
                start.Set();
                var stopped = await stop.ConfigureAwait(false);
                var claimed = await claim.ConfigureAwait(false);

                var status = index.Get(runId).Status;
                var consistent = stopped != claimed
                    && (stopped ? status == RunStatus.Stopped : status == RunStatus.Running);
                if (!consistent)
                {
                    inconsistent.Add($"{runId}: stopped={stopped} claimed={claimed} status={status}");
                }
            }

            // Assert
            Assert.AreEqual(0, inconsistent.Count, string.Join("; ", inconsistent.Take(5)));
        }

        [TestMethod]
        public void MarkRunning_OnAnInterruptedRun_ClearsItsStopReasonAndEndTime()
        {
            // Arrange
            var index = new InMemoryRunIndex(TimeProvider.System);
            var runId = index.Register("g", "wd").RunId;
            index.MarkRunning(runId);
            index.MarkStopped(runId, RunInterruption.InterruptedReason);

            // Act
            var claimed = index.MarkRunning(runId);

            // Assert
            Assert.IsTrue(claimed);
            var record = index.Get(runId);
            Assert.AreEqual(RunStatus.Running, record.Status);
            Assert.IsNull(record.Error);
            Assert.IsNull(record.CompletedAt);
        }
    }
}
