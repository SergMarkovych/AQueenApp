using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Types.Acceptance;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#750: ensemble L2 judges for high-stakes tasks. N independent judge
    // invocations are recorded in GateL2.Judges[]; deterministic code aggregates
    // (Min default / Median) into the single score compared to the threshold. The
    // final verdict is re-derivable from Judges[] + policy. Non-high-stakes stays
    // single-judge and unchanged.
    [TestClass]
    public class CriticEnsembleTests
    {
        private static AcceptanceInputs Inputs(ExecutionContract contract) =>
            new(CriticTestBuilders.EvidenceBundleFor(contract, withDiffArtifact: true),
                EvidencePresent: true, Attempt: 1, MaxAttempts: 4);

        // A gateway that returns the next scripted score on each successive call, so
        // an N-judge ensemble sees N distinct scores.
        private static FakeModelGateway ScriptedScores(params double[] scores)
        {
            var index = 0;
            return new FakeModelGateway(_ =>
            {
                var score = scores[index < scores.Length ? index : scores.Length - 1];
                index++;
                return CriticTestBuilders.SubmitAssessmentResponse(score, $"rationale-{score}");
            });
        }

        private static ExecutionContract HighStakesContract() =>
            CriticTestBuilders.ContractWithCriteria() with { RiskClass = RiskClass.High };

        private static async Task<CriticReview> ReviewHighStakes(
            AcceptancePolicy policy, FakeModelGateway gateway, ExecutionContract? contract = null)
        {
            contract ??= HighStakesContract();
            return await new Critic(gateway, Options.Create(policy))
                .ReviewAsync(
                    contract,
                    CriticTestBuilders.MinimalLedger(),
                    OutcomeResult.Success,
                    CriticTestBuilders.AllPassCriteria(),
                    CriticTestBuilders.NoDiff(),
                    Inputs(contract),
                    null,
                    null,
                    rubricEvidence: null, CancellationToken.None)
                .ConfigureAwait(false);
        }

        [TestMethod]
        public async Task HighStakes_Ensemble_RecordsNJudgeScores()
        {
            var policy = new AcceptancePolicy { EnsembleForHighStakes = true, EnsembleSize = 3 };
            var gateway = ScriptedScores(0.9, 0.85, 0.95);

            var review = await ReviewHighStakes(policy, gateway);

            Assert.AreEqual(3, gateway.CallCount);
            Assert.IsNotNull(review.Decision.GateL2);
            Assert.AreEqual(3, review.Decision.GateL2.Judges!.Count);
            CollectionAssert.AreEquivalent(
                new[] { "critic-1", "critic-2", "critic-3" },
                review.Decision.GateL2.Judges.Select(j => j.JudgeId).ToArray());
            CollectionAssert.AreEquivalent(
                new[] { 0.9, 0.85, 0.95 },
                review.Decision.GateL2.Judges.Select(j => j.Score).ToArray());
        }

        [TestMethod]
        public async Task HighStakes_MinDefault_OneLowJudgeDragsBelowThreshold_Concerns()
        {
            // Two high judges + one low: Min aggregate = 0.5 < 0.8 threshold, so the
            // aggregate drops below threshold and the verdict is Concerns (Pass floor).
            var policy = new AcceptancePolicy
            {
                EnsembleForHighStakes = true,
                EnsembleSize = 3,
                Aggregate = AggregateMethod.Min,
                L2Threshold = 0.8,
            };
            var gateway = ScriptedScores(0.95, 0.9, 0.5);

            var review = await ReviewHighStakes(policy, gateway);

            Assert.AreEqual(0.5, review.Decision.GateL2!.Score);
            Assert.AreEqual(GateL2Status.Fail, review.Decision.GateL2.Status);
            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
            Assert.AreEqual(AcceptanceVerdict.Rejected, review.Decision.Verdict);
        }

        [TestMethod]
        public async Task HighStakes_Median_IgnoresSingleLowOutlier_Pass()
        {
            // Same scores as the Min case, but Median = 0.9 >= 0.8 -> Pass/accepted.
            var policy = new AcceptancePolicy
            {
                EnsembleForHighStakes = true,
                EnsembleSize = 3,
                Aggregate = AggregateMethod.Median,
                L2Threshold = 0.8,
            };
            var gateway = ScriptedScores(0.95, 0.9, 0.5);

            var review = await ReviewHighStakes(policy, gateway);

            Assert.AreEqual(0.9, review.Decision.GateL2!.Score);
            Assert.AreEqual(GateL2Status.Pass, review.Decision.GateL2.Status);
            Assert.AreEqual(CriticVerdict.Pass, review.Verdict);
            Assert.AreEqual(AcceptanceVerdict.Accepted, review.Decision.Verdict);
        }

        [TestMethod]
        public async Task FinalVerdict_IsReDerivableFrom_RecordedJudges_AndPolicy()
        {
            var policy = new AcceptancePolicy
            {
                EnsembleForHighStakes = true,
                EnsembleSize = 4,
                Aggregate = AggregateMethod.Min,
                L2Threshold = 0.8,
            };
            var gateway = ScriptedScores(0.9, 0.7, 0.95, 0.85);

            var review = await ReviewHighStakes(policy, gateway);

            // Re-derive purely from the persisted evidence + policy.
            var recorded = review.Decision.GateL2!.Judges!.Select(j => j.Score).ToList();
            var reAggregated = Critic.AggregateScores(recorded, policy.Aggregate);
            var reDerivedStatus = reAggregated >= policy.L2Threshold ? GateL2Status.Pass : GateL2Status.Fail;

            Assert.AreEqual(reAggregated, review.Decision.GateL2.Score);
            Assert.AreEqual(reDerivedStatus, review.Decision.GateL2.Status);
        }

        [TestMethod]
        public async Task NonHighStakes_SingleJudge_CriticPrimary_Unchanged()
        {
            var policy = new AcceptancePolicy { EnsembleForHighStakes = true, EnsembleSize = 3 };
            var gateway = ScriptedScores(0.95, 0.1, 0.1);
            var lowRiskContract = CriticTestBuilders.ContractWithCriteria(); // RiskClass.Low

            var review = await new Critic(gateway, Options.Create(policy))
                .ReviewAsync(
                    lowRiskContract,
                    CriticTestBuilders.MinimalLedger(),
                    OutcomeResult.Success,
                    CriticTestBuilders.AllPassCriteria(),
                    CriticTestBuilders.NoDiff(),
                    Inputs(lowRiskContract),
                    null,
                    null,
                    rubricEvidence: null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(1, gateway.CallCount);
            Assert.AreEqual(1, review.Decision.GateL2!.Judges!.Count);
            Assert.AreEqual("critic-primary", review.Decision.GateL2.Judges[0].JudgeId);
            Assert.AreEqual(0.95, review.Decision.GateL2.Score);
        }

        [TestMethod]
        public async Task HighStakes_EnsembleDisabledInPolicy_SingleJudge()
        {
            var policy = new AcceptancePolicy { EnsembleForHighStakes = false, EnsembleSize = 3 };
            var gateway = ScriptedScores(0.95, 0.1, 0.1);

            var review = await ReviewHighStakes(policy, gateway);

            Assert.AreEqual(1, gateway.CallCount);
            Assert.AreEqual(1, review.Decision.GateL2!.Judges!.Count);
            Assert.AreEqual("critic-primary", review.Decision.GateL2.Judges[0].JudgeId);
        }

        [TestMethod]
        [DataRow(new[] { 0.9, 0.5, 0.7 }, AggregateMethod.Min, 0.5)]
        [DataRow(new[] { 0.9, 0.5, 0.7 }, AggregateMethod.Median, 0.7)]
        [DataRow(new[] { 0.2, 0.8, 0.6, 0.4 }, AggregateMethod.Median, 0.5)]
        [DataRow(new[] { 0.42 }, AggregateMethod.Min, 0.42)]
        public void AggregateScores_Matrix(double[] scores, AggregateMethod method, double expected)
        {
            Assert.AreEqual(expected, Critic.AggregateScores(scores, method), 1e-9);
        }
    }
}
