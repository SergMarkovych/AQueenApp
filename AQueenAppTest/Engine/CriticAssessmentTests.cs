using System.Text.RegularExpressions;
using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Types.Acceptance;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ADR-0015 score-on-floor combine + born-verified AcceptanceDecision through the
    // real score-based ReviewAsync. The judge emits only a score; deterministic code
    // issues the verdict.
    [TestClass]
    public class CriticAssessmentTests
    {
        private static readonly Regex Sha256Pattern = new("^sha256:[a-f0-9]{64}$");

        private static AcceptanceInputs Inputs(ExecutionContract contract, bool evidencePresent = true) =>
            new(CriticTestBuilders.EvidenceBundleFor(contract, withDiffArtifact: evidencePresent),
                evidencePresent, Attempt: 1, MaxAttempts: 4);

        private static async Task<CriticReview> ReviewWith(
            double score, OutcomeResult runResult,
            IReadOnlyList<CriterionResult> criteria, bool evidencePresent = true)
        {
            var contract = CriticTestBuilders.ContractWithCriteria();
            var gateway = new FakeModelGateway(_ => CriticTestBuilders.SubmitAssessmentResponse(score, "rationale"));
            return await new Critic(gateway)
                .ReviewAsync(
                    contract,
                    CriticTestBuilders.MinimalLedger(),
                    runResult,
                    criteria,
                    CriticTestBuilders.NoDiff(),
                    Inputs(contract, evidencePresent),
                    null,
                    null,
                    rubricEvidence: null, CancellationToken.None)
                .ConfigureAwait(false);
        }

        [TestMethod]
        public async Task ReviewAsync_FloorFail_HighScore_VerdictIsFail_DecisionRejected()
        {
            var review = await ReviewWith(0.95, OutcomeResult.Failure, CriticTestBuilders.AllPassCriteria());

            Assert.AreEqual(CriticVerdict.Fail, review.Verdict);
            Assert.AreEqual(AcceptanceVerdict.Rejected, review.Decision.Verdict);
            Assert.AreEqual(GateStatus.Fail, review.Decision.GateL1.Status);
            // The score is still recorded for audit even though it is ignored for correctness.
            Assert.AreEqual(0.95, review.Score);
            Assert.IsNotNull(review.Decision.GateL2);
            Assert.AreEqual(0.95, review.Decision.GateL2.Score);
        }

        [TestMethod]
        public async Task ReviewAsync_FloorPass_ScoreAboveThreshold_VerdictPass_DecisionAccepted()
        {
            var review = await ReviewWith(0.95, OutcomeResult.Success, CriticTestBuilders.AllPassCriteria());

            Assert.AreEqual(CriticVerdict.Pass, review.Verdict);
            Assert.AreEqual(AcceptanceVerdict.Accepted, review.Decision.Verdict);
            Assert.AreEqual(NextAction.EmitCompleted, review.Decision.NextAction);
            Assert.AreEqual(GateL2Status.Pass, review.Decision.GateL2.Status);
            Assert.IsTrue(review.Decision.FalseCompletionGuard.EvidencePresent);
        }

        [TestMethod]
        public async Task ReviewAsync_FloorPass_ScoreBelowThreshold_VerdictConcerns_NotFail()
        {
            var review = await ReviewWith(0.5, OutcomeResult.Success, CriticTestBuilders.AllPassCriteria());

            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
            Assert.AreNotEqual(CriticVerdict.Fail, review.Verdict);
            // L1 passed but L2 failed the threshold -> not accepted.
            Assert.AreEqual(AcceptanceVerdict.Rejected, review.Decision.Verdict);
            Assert.AreEqual(GateL2Status.Fail, review.Decision.GateL2.Status);
        }

        [TestMethod]
        public async Task ReviewAsync_FloorPass_HighScore_ButNoEvidence_DecisionRejected()
        {
            var review = await ReviewWith(
                0.95, OutcomeResult.Success, CriticTestBuilders.AllPassCriteria(), evidencePresent: false);

            // Combined pipeline verdict is still Pass (correctness), but born-verified
            // blocks acceptance without material evidence.
            Assert.AreEqual(CriticVerdict.Pass, review.Verdict);
            Assert.AreEqual(AcceptanceVerdict.Rejected, review.Decision.Verdict);
            Assert.IsFalse(review.Decision.FalseCompletionGuard.EvidencePresent);
        }

        [TestMethod]
        public async Task ReviewAsync_ContractRefAndEvidenceRef_MatchSha256Pattern()
        {
            var review = await ReviewWith(0.9, OutcomeResult.Success, CriticTestBuilders.AllPassCriteria());

            StringAssert.Matches(review.Decision.ContractRef, Sha256Pattern);
            StringAssert.Matches(review.Decision.EvidenceRef, Sha256Pattern);
        }

        [TestMethod]
        public async Task ReviewAsync_AdvertisesSubmitAssessmentTool_AndCriticActor()
        {
            ModelRequest seen = null;
            var contract = CriticTestBuilders.ContractWithCriteria();
            var gateway = new FakeModelGateway(req =>
            {
                seen = req;
                return CriticTestBuilders.SubmitAssessmentResponse(0.9, "ok");
            });

            await new Critic(gateway)
                .ReviewAsync(contract, CriticTestBuilders.MinimalLedger(), OutcomeResult.Success,
                    CriticTestBuilders.AllPassCriteria(), CriticTestBuilders.NoDiff(),
                    Inputs(contract),
 null,
 null, rubricEvidence: null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsNotNull(seen);
            Assert.AreEqual(1, seen.Tools.Count);
            Assert.AreEqual("submit_assessment", seen.Tools[0].Name);
            Assert.AreEqual("critic", seen.CallerActorId);
            // The judge must not be told the threshold.
            Assert.IsFalse(seen.SystemPrompt[0].Text.Contains("0.8", StringComparison.Ordinal));
            Assert.IsFalse(seen.SystemPrompt[0].Text.Contains("threshold", StringComparison.OrdinalIgnoreCase));
        }

        [TestMethod]
        public async Task ReviewAsync_NoToolCall_UnparseableText_ScoresZero_Concerns()
        {
            var contract = CriticTestBuilders.ContractWithCriteria();
            var gateway = new FakeModelGateway(_ => CriticTestBuilders.TextResponse("I am not sure, the goal was vague."));

            var review = await new Critic(gateway)
                .ReviewAsync(contract, CriticTestBuilders.MinimalLedger(), OutcomeResult.Success,
                    CriticTestBuilders.AllPassCriteria(), CriticTestBuilders.NoDiff(),
                    Inputs(contract),
 null,
 null, rubricEvidence: null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(0d, review.Score);
            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
            StringAssert.Contains(review.Notes, "no submit_assessment tool call");
        }

        // --- Pure combine unit tests -----------------------------------------

        [TestMethod]
        [DataRow(CriticVerdict.Fail, 0.99, CriticVerdict.Fail)]
        [DataRow(CriticVerdict.Pass, 0.8, CriticVerdict.Pass)]
        [DataRow(CriticVerdict.Pass, 0.79, CriticVerdict.Concerns)]
        [DataRow(CriticVerdict.Concerns, 0.9, CriticVerdict.Concerns)]
        [DataRow(CriticVerdict.Concerns, 0.1, CriticVerdict.Concerns)]
        public void CombineScoreOnFloor_Matrix(CriticVerdict floor, double score, CriticVerdict expected)
        {
            Assert.AreEqual(expected, Critic.CombineScoreOnFloor(floor, score, 0.8));
        }
    }
}
