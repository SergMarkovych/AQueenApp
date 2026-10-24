using AQueen.App.Data.Runs;
using AQueen.Messages;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Data.Runs
{
    // AB#839: both run indexes keep a run's acceptance summary on its row. It is written while
    // the run is still Running (the Queen decides before the executor completes the run), so
    // the run's completion must not drop it; a null summary clears it.
    internal static class RunAcceptanceSummaryChecks
    {
        public static readonly RunAcceptanceSummary NoChanges = new(AcceptanceVerdict.Rejected, RunAcceptanceReasons.NoChanges, false);

        public static void RecordedSummary_IsReadBackByGetAndGetAll(IRunIndex index)
        {
            // Arrange
            var runId = index.Register("goal", "wd").RunId;
            var other = index.Register("other", "wd").RunId;

            // Act
            var recorded = index.RecordAcceptance(runId, NoChanges);

            // Assert
            Assert.IsTrue(recorded);
            Assert.AreEqual(NoChanges, index.Get(runId).Acceptance);
            Assert.AreEqual(NoChanges, index.GetAll().Single(r => r.RunId == runId).Acceptance);
            Assert.IsNull(index.Get(other).Acceptance, "a run without a decision has no summary");
        }

        public static void Completion_AfterTheSummary_KeepsIt(IRunIndex index)
        {
            // Arrange
            var runId = index.Register("goal", "wd").RunId;
            index.MarkRunning(runId);
            var accepted = new RunAcceptanceSummary(AcceptanceVerdict.Accepted, RunAcceptanceReasons.Passed, true);
            index.RecordAcceptance(runId, accepted);

            // Act
            index.Complete(runId, Outcome(OutcomeResult.Success));

            // Assert
            var record = index.Get(runId);
            Assert.AreEqual(RunStatus.Succeeded, record.Status);
            Assert.AreEqual(accepted, record.Acceptance);
        }

        public static void NullSummary_ClearsIt(IRunIndex index)
        {
            // Arrange
            var runId = index.Register("goal", "wd").RunId;
            index.RecordAcceptance(runId, NoChanges);

            // Act
            var cleared = index.RecordAcceptance(runId, null);

            // Assert
            Assert.IsTrue(cleared);
            Assert.IsNull(index.Get(runId).Acceptance);
        }

        // The startup reconcile fills only a missing summary, so a verdict recorded meanwhile
        // (a Light-lane audit finding) is never overwritten with an older one.
        public static void OnlyIfUnrecorded_FillsAMissingSummary_AndKeepsARecordedOne(IRunIndex index)
        {
            // Arrange
            var missing = index.Register("missing", "wd").RunId;
            var recorded = index.Register("recorded", "wd").RunId;
            var auditFinding = new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.AuditFinding, true);
            index.RecordAcceptance(recorded, auditFinding);

            // Act
            var filled = index.RecordAcceptance(missing, NoChanges, onlyIfUnrecorded: true);
            var overwritten = index.RecordAcceptance(recorded, NoChanges, onlyIfUnrecorded: true);

            // Assert
            Assert.IsTrue(filled);
            Assert.IsFalse(overwritten);
            Assert.AreEqual(NoChanges, index.Get(missing).Acceptance);
            Assert.AreEqual(auditFinding, index.Get(recorded).Acceptance);
        }

        public static void UnknownRun_ReturnsFalse(IRunIndex index)
            => Assert.IsFalse(index.RecordAcceptance(Ulid.New().Value, NoChanges));

        private static Outcome Outcome(OutcomeResult result) => new(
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
            FailureHandling: null);
    }

    [TestClass]
    public class EfRunIndexAcceptanceSqliteTests : SqliteIntegrationTestBase
    {
        [TestMethod]
        public void RecordAcceptance_IsReadBackByGetAndGetAll()
            => RunAcceptanceSummaryChecks.RecordedSummary_IsReadBackByGetAndGetAll(Index());

        [TestMethod]
        public void Complete_AfterRecordAcceptance_KeepsTheSummary()
            => RunAcceptanceSummaryChecks.Completion_AfterTheSummary_KeepsIt(Index());

        [TestMethod]
        public void RecordAcceptance_Null_ClearsTheSummary()
            => RunAcceptanceSummaryChecks.NullSummary_ClearsIt(Index());

        [TestMethod]
        public void RecordAcceptance_UnknownRun_ReturnsFalse()
            => RunAcceptanceSummaryChecks.UnknownRun_ReturnsFalse(Index());

        [TestMethod]
        public void RecordAcceptance_OnlyIfUnrecorded_FillsOnlyAMissingSummary()
            => RunAcceptanceSummaryChecks.OnlyIfUnrecorded_FillsAMissingSummary_AndKeepsARecordedOne(Index());

        [TestMethod]
        public void RecordAcceptance_StoresTheVerdictAsTheEnumName()
        {
            // Arrange
            var index = Index();
            var runId = index.Register("goal", "wd").RunId;

            // Act
            index.RecordAcceptance(runId, new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.AuditFinding, true));

            // Assert
            using var context = Factory.CreateDbContext();
            var row = context.Runs.Single(r => r.RunId == runId);
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, row.Verdict);
            Assert.AreEqual(RunAcceptanceReasons.AuditFinding, row.VerdictReason);
            Assert.IsTrue(row.EvidencePresent);
        }

        private EfRunIndex Index() => new(Factory, TimeProvider.System);
    }

    [TestClass]
    public class InMemoryRunIndexAcceptanceTests
    {
        [TestMethod]
        public void RecordAcceptance_IsReadBackByGetAndGetAll()
            => RunAcceptanceSummaryChecks.RecordedSummary_IsReadBackByGetAndGetAll(new InMemoryRunIndex(TimeProvider.System));

        [TestMethod]
        public void Complete_AfterRecordAcceptance_KeepsTheSummary()
            => RunAcceptanceSummaryChecks.Completion_AfterTheSummary_KeepsIt(new InMemoryRunIndex(TimeProvider.System));

        [TestMethod]
        public void RecordAcceptance_Null_ClearsTheSummary()
            => RunAcceptanceSummaryChecks.NullSummary_ClearsIt(new InMemoryRunIndex(TimeProvider.System));

        [TestMethod]
        public void RecordAcceptance_UnknownRun_ReturnsFalse()
            => RunAcceptanceSummaryChecks.UnknownRun_ReturnsFalse(new InMemoryRunIndex(TimeProvider.System));

        [TestMethod]
        public void RecordAcceptance_OnlyIfUnrecorded_FillsOnlyAMissingSummary()
            => RunAcceptanceSummaryChecks.OnlyIfUnrecorded_FillsAMissingSummary_AndKeepsARecordedOne(new InMemoryRunIndex(TimeProvider.System));

        [TestMethod]
        public void RunIndexAcceptanceRecorder_RecordsAndClearsThroughTheIndex()
        {
            // Arrange
            var index = new InMemoryRunIndex(TimeProvider.System);
            var runId = index.Register("goal", "wd").RunId;
            var recorder = new RunIndexAcceptanceRecorder(index);

            // Act
            recorder.Record(Ulid.Parse(runId), RunAcceptanceSummaryChecks.NoChanges);
            var recorded = index.Get(runId).Acceptance;
            recorder.Clear(Ulid.Parse(runId));

            // Assert
            Assert.AreEqual(RunAcceptanceSummaryChecks.NoChanges, recorded);
            Assert.IsNull(index.Get(runId).Acceptance);
        }
    }
}
