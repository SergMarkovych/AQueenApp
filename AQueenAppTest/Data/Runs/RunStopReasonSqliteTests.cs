using AQueen.App.Data.Runs;
using AQueen.Messages;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Data.Runs
{
    // AB#824: EfRunIndex records why a run stopped or failed in the StopReason column, as the
    // enum member name, beside the unchanged Error text; Complete derives it from the outcome's
    // stop condition, and a claim or a pause clears it with the Error.
    [TestClass]
    public class RunStopReasonSqliteTests : SqliteIntegrationTestBase
    {
        private EfRunIndex _index;

        [TestInitialize]
        public void Setup() => _index = new EfRunIndex(Factory, SteppingClockFrom(DateTimeOffset.Parse("2026-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture)));

        [TestMethod]
        public void MarkStopped_RecordsTheStopReason_BesideTheErrorText()
        {
            // Arrange
            var runId = _index.Register("g", "wd").RunId;

            // Act
            var stopped = _index.MarkStopped(runId, RunInterruption.StoppedReason, RunStopReason.Owner);

            // Assert
            Assert.IsTrue(stopped);
            var record = _index.Get(runId);
            Assert.AreEqual(RunStopReason.Owner, record.StopReason);
            Assert.AreEqual(RunInterruption.StoppedReason, record.Error, "the Error text is kept as before");
        }

        [TestMethod]
        public void Fail_RecordsTheStopReason_AsTheEnumMemberName()
        {
            // Arrange
            var runId = _index.Register("g", "wd").RunId;

            // Act
            _index.Fail(runId, RunInterruption.DelegateRestoreFailedReason, RunStopReason.DelegateRestoreFailed);

            // Assert
            Assert.AreEqual(RunStopReason.DelegateRestoreFailed, _index.Get(runId).StopReason);
            Assert.AreEqual(nameof(RunStopReason.DelegateRestoreFailed), RawStopReason(runId), "stored as the member name, not its number");
        }

        [TestMethod]
        [DataRow(StopCondition.CostBudgetExceeded, RunStopReason.BudgetCost)]
        [DataRow(StopCondition.MaxStepsExceeded, RunStopReason.BudgetSteps)]
        [DataRow(StopCondition.TokenBudgetExceeded, RunStopReason.BudgetTokens)]
        [DataRow(StopCondition.TimeoutExceeded, RunStopReason.Timeout)]
        public void Complete_OnAContractLimit_RecordsItsStopReason(StopCondition condition, RunStopReason expected)
        {
            // Arrange
            var runId = _index.Register("g", "wd").RunId;
            _index.MarkRunning(runId);

            // Act
            _index.Complete(runId, OutcomeOf(OutcomeResult.Stopped, condition));

            // Assert
            var record = _index.Get(runId);
            Assert.AreEqual(RunStatus.Stopped, record.Status);
            Assert.AreEqual(expected, record.StopReason);
        }

        [TestMethod]
        [DataRow(OutcomeResult.Success, null)]
        [DataRow(OutcomeResult.Failure, StopCondition.VerificationFailed)]
        [DataRow(OutcomeResult.Stopped, StopCondition.Stuck)]
        public void Complete_WithoutAContractLimit_RecordsNoStopReason(OutcomeResult result, StopCondition? condition)
        {
            // Arrange
            var runId = _index.Register("g", "wd").RunId;
            _index.MarkRunning(runId);

            // Act
            _index.Complete(runId, OutcomeOf(result, condition));

            // Assert
            Assert.IsNull(_index.Get(runId).StopReason, "the outcome's own stop condition says why");
        }

        [TestMethod]
        public void MarkRunning_OnAnInterruptedRun_ClearsItsStopReason()
        {
            // Arrange — interrupted by a host shutdown, then claimed again by the resume.
            var runId = _index.Register("g", "wd").RunId;
            _index.MarkRunning(runId);
            _index.MarkStopped(runId, RunInterruption.InterruptedReason, RunStopReason.HostRestart);
            Assert.AreEqual(RunStopReason.HostRestart, _index.Get(runId).StopReason);

            // Act
            _index.MarkRunning(runId);

            // Assert
            Assert.IsNull(_index.Get(runId).StopReason, "a live run has no stop reason");
            Assert.IsNull(RawStopReason(runId));
        }

        [TestMethod]
        public void RegisteredRun_HasNoStopReason()
        {
            // Arrange / Act
            var runId = _index.Register("g", "wd").RunId;

            // Assert
            Assert.IsNull(_index.Get(runId).StopReason);
            Assert.IsNull(RawStopReason(runId));
        }

        private string RawStopReason(string runId)
        {
            using var context = Factory.CreateDbContext();
            return context.Database.SqlQuery<string>($"SELECT StopReason AS Value FROM Run WHERE RunId = {runId}").Single();
        }

        private static Outcome OutcomeOf(OutcomeResult result, StopCondition? condition) => new(
            RunId: Ulid.New(),
            ContractId: Ulid.New(),
            TaskId: Ulid.New(),
            Result: result,
            TotalSteps: 1,
            TotalDurationMs: 1,
            TotalUsage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0")),
            SuccessCriteria: [],
            CriticVerdict: CriticVerdict.Pass,
            CriticNotes: "ok",
            FailureHandling: condition is { } stop
                ? new FailureHandling(stop, null, [], null, "snapshot", [], "queen", HealerCandidate: false)
                : null);
    }
}
