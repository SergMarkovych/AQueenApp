using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Types.Acceptance;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#749: holdout criteria. The Critic evaluates the FULL success-criteria set
    // (holdout included) and stamps GateL2.HoldoutApplied when any holdout criterion
    // exists on the contract. Redaction from the producer is enforced elsewhere
    // (IdeAnt.BuildContractContext via ExecutionContract.ProducerVisibleCriteria);
    // here we assert the Critic side of the seam.
    [TestClass]
    public class CriticHoldoutTests
    {
        private static AcceptanceInputs Inputs(ExecutionContract contract) =>
            new(CriticTestBuilders.EvidenceBundleFor(contract, withDiffArtifact: true),
                EvidencePresent: true, Attempt: 1, MaxAttempts: 4);

        private static ExecutionContract ContractWithHoldout() =>
            CriticTestBuilders.ContractWithCriteria() with
            {
                SuccessCriteria =
                [
                    new SuccessCriterion("tests-pass", "dotnet test exits 0", new ExitCodeCheck("dotnet test", 0)),
                    new SuccessCriterion("secret-invariant", "hidden reward-hack guard",
                        new ExitCodeCheck("dotnet test --filter Hidden", 0), Holdout: true),
                ],
            };

        [TestMethod]
        public async Task ReviewAsync_ContractHasHoldout_HoldoutAppliedTrue()
        {
            var contract = ContractWithHoldout();
            var gateway = new FakeModelGateway(_ => CriticTestBuilders.SubmitAssessmentResponse(0.95, "ok"));

            var review = await new Critic(gateway)
                .ReviewAsync(contract, CriticTestBuilders.MinimalLedger(), OutcomeResult.Success,
                    CriticTestBuilders.AllPassCriteria(), CriticTestBuilders.NoDiff(),
                    Inputs(contract),
 null,
 null, rubricEvidence: null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsTrue(review.Decision.GateL2!.HoldoutApplied);
        }

        [TestMethod]
        public async Task ReviewAsync_NoHoldout_HoldoutAppliedFalse()
        {
            var contract = CriticTestBuilders.ContractWithCriteria(); // no holdout criteria
            var gateway = new FakeModelGateway(_ => CriticTestBuilders.SubmitAssessmentResponse(0.95, "ok"));

            var review = await new Critic(gateway)
                .ReviewAsync(contract, CriticTestBuilders.MinimalLedger(), OutcomeResult.Success,
                    CriticTestBuilders.AllPassCriteria(), CriticTestBuilders.NoDiff(),
                    Inputs(contract),
 null,
 null, rubricEvidence: null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsFalse(review.Decision.GateL2!.HoldoutApplied);
        }

        [TestMethod]
        public async Task ReviewAsync_HoldoutCriterionFails_FloorFail_EvenThoughHighScore()
        {
            // The Critic grades the FULL set: a failing holdout criterion (fed to the
            // Critic as a Fail CriterionResult by the Queen's evaluation) drives the
            // mechanical floor to Fail regardless of the L2 score — proving holdout
            // criteria are still evaluated, not merely recorded.
            var contract = ContractWithHoldout();
            var gateway = new FakeModelGateway(_ => CriticTestBuilders.SubmitAssessmentResponse(0.99, "looks great"));
            IReadOnlyList<CriterionResult> fullResults =
            [
                new CriterionResult("tests-pass", CriterionStatus.Pass),
                new CriterionResult("secret-invariant", CriterionStatus.Fail),
            ];

            var review = await new Critic(gateway)
                .ReviewAsync(contract, CriticTestBuilders.MinimalLedger(), OutcomeResult.Success,
                    fullResults, CriticTestBuilders.NoDiff(),
                    Inputs(contract),
 null,
 null, rubricEvidence: null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(CriticVerdict.Fail, review.Verdict);
            Assert.AreEqual(GateStatus.Fail, review.Decision.GateL1.Status);
            Assert.AreEqual(AcceptanceVerdict.Rejected, review.Decision.Verdict);
            Assert.IsTrue(review.Decision.GateL2!.HoldoutApplied);
        }
    }
}
