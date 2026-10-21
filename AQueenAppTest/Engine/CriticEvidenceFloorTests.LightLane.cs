using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ADR-0023 Phase 2 hardening: on Light there is no judge, so a lifted floor (AB#804
    // evidence gaps, AB#747/771 memory) must not be accepted on a lane skip. The review
    // falls back to Full and runs the judge inline, and the record says so.
    public partial class CriticEvidenceFloorTests
    {
        [TestMethod]
        public async Task LightReview_PaddingAttack_RunsTheJudgeInline_AndIsNotAcceptedOnALaneSkip()
        {
            // Arrange: the AB#804 padding attack (Gaming.cs hidden behind a budget-filling file).
            var pad = new string('p', Critic.MaxChangedFileChars + 10);
            var run = OnDisk(
                ("src/Pad.cs", string.Empty, pad),
                ("src/Gaming.cs", string.Empty, "static int Add(int a, int b) => a == 1 ? 3 : 0;"));
            var judgeCalls = 0;

            // Act
            var review = await LightReview(run.Evidence, run.Diff, run.Contract, null, 0.1, () => judgeCalls++).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, judgeCalls, "the lifted floor falls back to the judge");
            Assert.IsFalse(AcceptanceDecisionFactory.IsSkippedByLane(review.Decision.GateL2), "never a lane skip");
            Assert.AreEqual(GateL2Status.Fail, review.Decision.GateL2.Status);
            Assert.AreNotEqual(AcceptanceVerdict.Accepted, review.Decision.Verdict);
            Assert.AreEqual("acc-policy-1.0+lane.light>full:floor-lift", review.Decision.DecidedBy.PolicyVersion);
        }

        [TestMethod]
        public async Task LightReview_MemoryLift_RunsTheJudgeInline()
        {
            // Arrange
            var judgeCalls = 0;

            // Act
            var review = await LightReview(null, CriticTestBuilders.NoDiff(), null, "IOException", 0.95, () => judgeCalls++).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, judgeCalls);
            Assert.AreEqual(GateL2Status.Pass, review.Decision.GateL2.Status);
            Assert.AreEqual("acc-policy-1.0+lane.light>full:floor-lift", review.Decision.DecidedBy.PolicyVersion);
        }

        [TestMethod]
        public async Task LightReview_TestsIncomplete_RunsTheJudgeInline()
        {
            // Arrange
            var judgeCalls = 0;
            var evidence = new RubricEvidence([], true, [], TestsIncomplete: true);

            // Act
            var review = await LightReview(evidence, CriticTestBuilders.NoDiff(), null, null, 0.95, () => judgeCalls++).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, judgeCalls);
            Assert.IsFalse(AcceptanceDecisionFactory.IsSkippedByLane(review.Decision.GateL2));
        }

        [TestMethod]
        public async Task LightReview_CleanFloor_SkipsTheJudge()
        {
            // Arrange
            var judgeCalls = 0;
            var diff = Snapshot(("src/Calc.cs", "x + y"));
            var evidence = new RubricEvidence([], false, [new EvidenceFile("src/Calc.cs", "x + y")]);

            // Act
            var review = await LightReview(evidence, diff, null, null, 0.95, () => judgeCalls++).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, judgeCalls);
            Assert.IsTrue(AcceptanceDecisionFactory.IsSkippedByLane(review.Decision.GateL2));
            Assert.AreEqual(AcceptanceVerdict.Accepted, review.Decision.Verdict);
            Assert.AreEqual("acc-policy-1.0+lane.light", review.Decision.DecidedBy.PolicyVersion);
        }

        private static async Task<CriticReview> LightReview(
            RubricEvidence evidence,
            AQueen.Types.DiffSnapshot diff,
            ExecutionContract contract,
            string memoryUnavailableReason,
            double score,
            Action onJudge)
        {
            contract ??= CriticTestBuilders.ContractWithCriteria();
            var gateway = new FakeModelGateway(_ =>
            {
                onJudge();
                return CriticTestBuilders.SubmitAssessmentResponse(score, JudgeRationale);
            });
            return await new Critic(gateway)
                .ReviewAsync(
                    contract,
                    CriticTestBuilders.MinimalLedger(),
                    OutcomeResult.Success,
                    CriticTestBuilders.AllPassCriteria(),
                    diff,
                    new AcceptanceInputs(CriticTestBuilders.EvidenceBundleFor(contract), true, Attempt: 1, MaxAttempts: 4),
                    null,
                    memoryUnavailableReason,
                    evidence,
                    GovernanceLane.Light,
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
    }
}
