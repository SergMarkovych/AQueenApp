using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Types.Acceptance;
using AQueen.Types.Contracts;
using AQueen.Types.Gateway;
using AQueen.Types.Ledger;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Memory;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#780: the two governance layers COMPOSE; they were never an either/or, which is
    // what AB#756 asked. ApplyMemoryFloor (AB#747 forged provenance, AB#771 unavailable
    // memory) lifts the mechanical floor; CombineScoreOnFloor (ADR-0015) then consumes the
    // LIFTED floor.
    //
    // Each mechanism is already covered alone -- ApplyMemoryFloor_* in CriticTests and
    // CombineScoreOnFloor_Matrix in CriticAssessmentTests. Neither of those can catch the
    // failure this file exists for: a score path that computes its own floor and never
    // applies the memory lift. Both suites stay green while forged memory provenance stops
    // tainting the verdict entirely. Only the COMPOSITION pins that, so these assertions
    // run the two functions in sequence exactly as Critic.ReviewAsync does.
    [TestClass]
    public class CriticCompositionTests
    {
        private const double Threshold = 0.8;
        private const double PassingScore = 0.9;
        private const double SubThresholdScore = 0.5;

        // Mirrors Critic.ReviewAsync's ordering. If that ordering is ever changed or the
        // lift dropped, these tests fail rather than the regression passing silently.
        private static CriticVerdict Compose(
            CriticVerdict mechanicalFloor,
            IReadOnlyList<ProvenanceCheckResult>? provenance,
            string? memoryUnavailableReason,
            double score)
        {
            var floor = Critic.ApplyMemoryFloor(mechanicalFloor, provenance, memoryUnavailableReason);
            return Critic.CombineScoreOnFloor(floor, score, Threshold);
        }

        [TestMethod]
        public void UnresolvedProvenance_WithPassingScore_IsConcerns()
        {
            // The forged-provenance lift must survive the score combine. A passing L2 score
            // must not wash it out -- that is the fail-open regression this item exists for.
            Assert.AreEqual(
                CriticVerdict.Concerns,
                Compose(CriticVerdict.Pass, [Unresolved()], null, PassingScore));
        }

        [TestMethod]
        public void MemoryUnavailable_WithPassingScore_IsConcerns()
        {
            // AB#771's lift, same requirement: recall was armed and the layer could not be
            // read, so the run has no memory governance and a high score cannot erase that.
            Assert.AreEqual(
                CriticVerdict.Concerns,
                Compose(CriticVerdict.Pass, null, "IOException", PassingScore));
        }

        [TestMethod]
        public void FailedMechanicalCriterion_WithPassingScore_StaysFail()
        {
            // Layer 1 remains authoritative for correctness: a passing LLM score cannot
            // promote a mechanically failed run.
            Assert.AreEqual(
                CriticVerdict.Fail,
                Compose(CriticVerdict.Fail, null, null, PassingScore));
        }

        [TestMethod]
        public void CleanFloor_WithSubThresholdScore_IsConcerns()
        {
            // The anti-confabulation cap: a low score raises concern but never
            // standalone-fails a mechanically clean run.
            Assert.AreEqual(
                CriticVerdict.Concerns,
                Compose(CriticVerdict.Pass, [Resolved()], null, SubThresholdScore));
        }

        [TestMethod]
        public void BothLiftSources_WithSubThresholdScore_IsConcernsNotFail()
        {
            // Non-compounding invariant: two lift sources plus a failing score must still
            // cap at Concerns. Fail stays reserved for failed mechanical criteria.
            Assert.AreEqual(
                CriticVerdict.Concerns,
                Compose(CriticVerdict.Pass, [Unresolved()], "IOException", SubThresholdScore));
        }

        [TestMethod]
        public void FailFloor_WithBothLiftSources_StaysFail()
        {
            Assert.AreEqual(
                CriticVerdict.Fail,
                Compose(CriticVerdict.Fail, [Unresolved()], "IOException", PassingScore));
        }

        [TestMethod]
        public void DisarmedPath_WithPassingScore_IsPass()
        {
            // Absence over fallback: recall disarmed must be byte-identical to no lift.
            Assert.AreEqual(
                CriticVerdict.Pass,
                Compose(CriticVerdict.Pass, null, null, PassingScore));
        }

        [TestMethod]
        public void AllResolvedProvenance_WithPassingScore_IsPass()
        {
            // A clean provenance list must not lift -- otherwise every governed run would
            // sit permanently at Concerns and the signal would be worthless.
            Assert.AreEqual(
                CriticVerdict.Pass,
                Compose(CriticVerdict.Pass, [Resolved()], null, PassingScore));
        }

        // END-TO-END BINDING. Everything above calls the two functions directly, so it
        // would all stay green if someone deleted the lift from Critic.ReviewAsync -- the
        // exact regression this item was raised for. These two run the real production
        // score path, so they fail if ReviewAsync stops applying ApplyMemoryFloor.
        [TestMethod]
        public async Task ReviewAsync_UnresolvedProvenance_HighScore_LiftsVerdictToConcerns()
        {
            var review = await ReviewViaProductionPath([Unresolved()], null, score: 0.95);

            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
        }

        [TestMethod]
        public async Task ReviewAsync_MemoryUnavailable_HighScore_LiftsVerdictToConcerns()
        {
            var review = await ReviewViaProductionPath(null, "IOException", score: 0.95);

            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
        }

        [TestMethod]
        public async Task ReviewAsync_NoMemoryGovernanceInputs_HighScore_StaysPass()
        {
            // Control for the two above: same call, no lift sources, so a high score passes.
            // Without this the pair could pass for the wrong reason (e.g. everything Concerns).
            var review = await ReviewViaProductionPath(null, null, score: 0.95);

            Assert.AreEqual(CriticVerdict.Pass, review.Verdict);
        }

        private static async Task<CriticReview> ReviewViaProductionPath(
            IReadOnlyList<ProvenanceCheckResult>? provenance,
            string? memoryUnavailableReason,
            double score)
        {
            var contract = CriticTestBuilders.ContractWithCriteria();
            var gateway = new FakeModelGateway(_ => CriticTestBuilders.SubmitAssessmentResponse(score, "rationale"));
            var acceptance = new AcceptanceInputs(
                CriticTestBuilders.EvidenceBundleFor(contract, withDiffArtifact: true),
                EvidencePresent: true, Attempt: 1, MaxAttempts: 4);

            return await new Critic(gateway)
                .ReviewAsync(
                    contract,
                    CriticTestBuilders.MinimalLedger(),
                    OutcomeResult.Success,
                    CriticTestBuilders.AllPassCriteria(),
                    CriticTestBuilders.NoDiff(),
                    acceptance,
                    provenance,
                    memoryUnavailableReason,
                    rubricEvidence: null, CancellationToken.None)
                .ConfigureAwait(false);
        }

        private static ProvenanceCheckResult Resolved() =>
            new(Ulid.New(), Ulid.New(), ProvenanceStatus.Resolved, "chains to a completed run tree");

        private static ProvenanceCheckResult Unresolved() =>
            new(Ulid.New(), Ulid.New(), ProvenanceStatus.SourceMissing, "no completed run for that id");
    }
}
