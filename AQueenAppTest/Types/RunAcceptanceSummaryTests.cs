using AQueen.Types.Acceptance;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    // AB#839: the run list's summary of a decision carries its verdict, whether evidence was
    // present, and a reason code. The codes split "not accepted" the way the dashboard badge
    // does: a rejection with both gates passing and no file changed is "no_changes".
    [TestClass]
    public class RunAcceptanceSummaryTests
    {
        private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-20T12:00:00Z");

        [TestMethod]
        public void From_AnAcceptedDecision_IsAcceptedWithEvidence()
        {
            // Arrange
            var decision = Decide(GateStatus.Pass, l2: null, evidencePresent: true);

            // Act
            var summary = RunAcceptanceSummary.From(decision);

            // Assert
            Assert.AreEqual(new RunAcceptanceSummary(AcceptanceVerdict.Accepted, RunAcceptanceReasons.Passed, true), summary);
        }

        [TestMethod]
        public void From_AFailedGateOne_IsChecksFailed()
        {
            // Arrange
            var decision = Decide(GateStatus.Fail, l2: null, evidencePresent: true);

            // Act
            var summary = RunAcceptanceSummary.From(decision);

            // Assert
            Assert.AreEqual(new RunAcceptanceSummary(AcceptanceVerdict.Rejected, RunAcceptanceReasons.ChecksFailed, true), summary);
        }

        [TestMethod]
        public void From_AFailedJudge_IsJudgeBelowBar()
        {
            // Arrange
            var decision = Decide(GateStatus.Pass, new GateL2Result(GateL2Status.Fail, 0.4, 0.8, false, Now), evidencePresent: true);

            // Act
            var summary = RunAcceptanceSummary.From(decision);

            // Assert
            Assert.AreEqual(RunAcceptanceReasons.JudgeBelowBar, summary.Reason);
            Assert.AreEqual(AcceptanceVerdict.Rejected, summary.Verdict);
        }

        [TestMethod]
        public void From_BothGatesPassedWithoutEvidence_IsNoChanges()
        {
            // Arrange
            var decision = Decide(GateStatus.Pass, new GateL2Result(GateL2Status.Pass, 0.9, 0.8, false, Now), evidencePresent: false);

            // Act
            var summary = RunAcceptanceSummary.From(decision);

            // Assert
            Assert.AreEqual(new RunAcceptanceSummary(AcceptanceVerdict.Rejected, RunAcceptanceReasons.NoChanges, false), summary);
        }

        [TestMethod]
        public void From_ARejectionOnTheLastAttempt_IsReviewQueueAttemptsExhausted()
        {
            // Arrange
            var decision = Decide(GateStatus.Fail, l2: null, evidencePresent: true, attempt: 3);

            // Act
            var summary = RunAcceptanceSummary.From(decision);

            // Assert
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, summary.Verdict);
            Assert.AreEqual(RunAcceptanceReasons.AttemptsExhausted, summary.Reason);
        }

        [TestMethod]
        public void From_WithAReason_KeepsThatReason()
        {
            // Arrange
            var decision = Decide(GateStatus.Pass, l2: null, evidencePresent: true);

            // Act
            var summary = RunAcceptanceSummary.From(decision, RunAcceptanceReasons.AuditFinding);

            // Assert
            Assert.AreEqual(RunAcceptanceReasons.AuditFinding, summary.Reason);
        }

        private static AcceptanceDecision Decide(GateStatus l1, GateL2Result l2, bool evidencePresent, int attempt = 1)
            => AcceptanceDecisionFactory.Create(
                decisionId: "d-1",
                taskId: "t-1",
                contractRef: "sha256:contract",
                evidenceRef: "sha256:evidence",
                gateL1: new GateL1Result(l1, CriteriaTotal: 2, CriteriaPassed: l1 == GateStatus.Pass ? 2 : 1, Now),
                gateL2: l2,
                evidencePresent: evidencePresent,
                requiresVerification: true,
                attempt: attempt,
                maxAttempts: 3,
                policyVersion: "test",
                createdAt: Now);
    }
}
