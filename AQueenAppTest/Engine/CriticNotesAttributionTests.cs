using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Memory;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#793: when the floor (not the judge's score) decides the verdict, the notes must
    // say so. Run 01M53CRKXPY3740ACAR2BBSDT9 shipped criticVerdict=fail with notes that
    // read "directly address the failing tests ... All RunTests steps verified as Pass" —
    // the judge's rationale returned unlabelled on a run the floor failed.
    [TestClass]
    public class CriticNotesAttributionTests
    {
        private const string Confabulated =
            "The code changes directly address the failing tests, satisfying the goal.";

        private static async Task<CriticReview> Review(
            double score,
            OutcomeResult runResult,
            IReadOnlyList<CriterionResult> criteria,
            IReadOnlyList<ProvenanceCheckResult> provenance = null,
            string memoryUnavailableReason = null,
            string rationale = Confabulated)
        {
            var contract = CriticTestBuilders.ContractWithCriteria();
            var gateway = new FakeModelGateway(_ => CriticTestBuilders.SubmitAssessmentResponse(score, rationale));
            var acceptance = new AcceptanceInputs(
                CriticTestBuilders.EvidenceBundleFor(contract, withDiffArtifact: true),
                EvidencePresent: true, Attempt: 1, MaxAttempts: 4);

            return await new Critic(gateway)
                .ReviewAsync(
                    contract,
                    CriticTestBuilders.MinimalLedger(),
                    runResult,
                    criteria,
                    CriticTestBuilders.NoDiff(),
                    acceptance,
                    provenance,
                    memoryUnavailableReason,
                    rubricEvidence: null, CancellationToken.None)
                .ConfigureAwait(false);
        }

        [TestMethod]
        public async Task ReviewAsync_FloorFail_HighScore_NotesAttributeFloorAndLabelJudgeNonDecisive()
        {
            var review = await Review(0.92, OutcomeResult.Stopped, CriticTestBuilders.AllFailCriteria());

            Assert.AreEqual(CriticVerdict.Fail, review.Verdict);
            Assert.AreEqual(
                "Floor: fail - criterion 'tests-pass' failed; run Stopped. "
                + "Judge (score 0.92, not decisive): " + Confabulated,
                review.Notes);
        }

        [TestMethod]
        public async Task ReviewAsync_FloorFail_DoesNotNamePassingCriterionAsFailed()
        {
            var review = await Review(0.92, OutcomeResult.Stopped, CriticTestBuilders.AllFailCriteria());

            Assert.IsFalse(
                review.Notes.Contains("'tests-untouched' failed", StringComparison.Ordinal),
                $"Only failed criteria may be cited; notes were: {review.Notes}");
        }

        [TestMethod]
        public async Task ReviewAsync_FailureRun_NoFailedCriterion_NotesCiteRunResult()
        {
            var review = await Review(0.95, OutcomeResult.Failure, CriticTestBuilders.AllPassCriteria());

            Assert.AreEqual(CriticVerdict.Fail, review.Verdict);
            Assert.AreEqual(
                "Floor: fail - run Failure. Judge (score 0.95, not decisive): " + Confabulated,
                review.Notes);
        }

        [TestMethod]
        public async Task ReviewAsync_StoppedRun_HighScore_NotesAttributeConcernsFloorToRun()
        {
            var review = await Review(0.95, OutcomeResult.Stopped, CriticTestBuilders.AllPassCriteria());

            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
            Assert.AreEqual(
                "Floor: concerns - run Stopped. Judge (score 0.95, not decisive): " + Confabulated,
                review.Notes);
        }

        [TestMethod]
        [DataRow(0.95, CriticVerdict.Pass)]
        [DataRow(0.5, CriticVerdict.Concerns)]
        public async Task ReviewAsync_PassFloor_JudgeDecisive_NotesAreRawRationale(double score, CriticVerdict expected)
        {
            var review = await Review(score, OutcomeResult.Success, CriticTestBuilders.AllPassCriteria());

            Assert.AreEqual(expected, review.Verdict);
            Assert.AreEqual(Confabulated, review.Notes);
        }

        [TestMethod]
        public async Task ReviewAsync_ConcernsFloor_SubThresholdScore_JudgeAgrees_NotesAreRawRationale()
        {
            // Boundary of the rule: the judge alone would also have produced Concerns, so
            // the floor is not what made the verdict stricter and the notes stay raw.
            var review = await Review(0.5, OutcomeResult.Stopped, CriticTestBuilders.AllPassCriteria());

            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
            Assert.AreEqual(Confabulated, review.Notes);
        }

        [TestMethod]
        public async Task ReviewAsync_MemoryUnavailableLift_HighScore_NotesNameLiftReason()
        {
            var review = await Review(
                0.95, OutcomeResult.Success, CriticTestBuilders.AllPassCriteria(),
                memoryUnavailableReason: "IOException");

            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
            Assert.AreEqual(
                "Floor: concerns - memory recall armed but unavailable (IOException). "
                + "Judge (score 0.95, not decisive): " + Confabulated,
                review.Notes);
        }

        [TestMethod]
        public async Task ReviewAsync_StoppedRunAndMemoryUnavailable_HighScore_NotesNameRunAndOutage()
        {
            // AB#776 / ADR-0020 Phase 1: the Stopped run and the outage give the same floor,
            // and attribution from the cause set still names the outage.
            var review = await Review(
                0.95, OutcomeResult.Stopped, CriticTestBuilders.AllPassCriteria(),
                memoryUnavailableReason: "IOException");

            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
            Assert.AreEqual(
                "Floor: concerns - run Stopped; memory recall armed but unavailable (IOException). "
                + "Judge (score 0.95, not decisive): " + Confabulated,
                review.Notes);
        }

        [TestMethod]
        [DataRow(nameof(System.Text.Json.JsonException))]
        [DataRow(nameof(InvalidDataException))]
        public async Task ReviewAsync_CorruptMemoryStore_HighScore_NotesNameCorruptionNotOutage(string reason)
        {
            var review = await Review(
                0.95, OutcomeResult.Success, CriticTestBuilders.AllPassCriteria(),
                memoryUnavailableReason: reason);

            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
            Assert.AreEqual(
                $"Floor: concerns - memory store corrupt ({reason}). "
                + "Judge (score 0.95, not decisive): " + Confabulated,
                review.Notes);
        }

        [TestMethod]
        public async Task ReviewAsync_UnresolvedProvenanceLift_HighScore_NotesNameLiftReason()
        {
            var review = await Review(
                0.95, OutcomeResult.Success, CriticTestBuilders.AllPassCriteria(),
                provenance:
                [
                    new ProvenanceCheckResult(Ulid.New(), Ulid.New(), ProvenanceStatus.SourceMissing, "no completed run for that id"),
                    new ProvenanceCheckResult(Ulid.New(), Ulid.New(), ProvenanceStatus.Resolved, "chains to a completed run tree"),
                ]);

            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
            Assert.AreEqual(
                "Floor: concerns - 1 recalled memory claim(s) not reconciled with a source run. "
                + "Judge (score 0.95, not decisive): " + Confabulated,
                review.Notes);
        }

        [TestMethod]
        public async Task ReviewAsync_StoppedRunAndMemoryUnavailable_ZeroScore_NotesNameOutage()
        {
            var review = await Review(
                0.0, OutcomeResult.Stopped, CriticTestBuilders.AllPassCriteria(),
                memoryUnavailableReason: "IOException");

            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
            Assert.AreEqual(
                "Floor: concerns - run Stopped; memory recall armed but unavailable (IOException). "
                + "Judge (score 0.00, agrees): " + Confabulated,
                review.Notes);
        }

        [TestMethod]
        public async Task ReviewAsync_MemoryUnavailableLift_SubThresholdScore_NotesNameOutage()
        {
            var review = await Review(
                0.5, OutcomeResult.Success, CriticTestBuilders.AllPassCriteria(),
                memoryUnavailableReason: "IOException");

            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
            Assert.AreEqual(
                "Floor: concerns - memory recall armed but unavailable (IOException). "
                + "Judge (score 0.50, agrees): " + Confabulated,
                review.Notes);
        }

        [TestMethod]
        public async Task ReviewAsync_UnreadableSourceRunLift_HighScore_NotesNameOutageApartFromUnreconciled()
        {
            var review = await Review(
                0.95, OutcomeResult.Success, CriticTestBuilders.AllPassCriteria(),
                provenance:
                [
                    new ProvenanceCheckResult(Ulid.New(), Ulid.New(), ProvenanceStatus.SourceUnreadable, "IOException"),
                    new ProvenanceCheckResult(Ulid.New(), Ulid.New(), ProvenanceStatus.ContentMismatch, "content differs"),
                ]);

            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
            Assert.AreEqual(
                "Floor: concerns - 1 recalled memory claim(s) not reconciled with a source run; "
                + "1 recalled memory claim(s) whose source run could not be read. "
                + "Judge (score 0.95, not decisive): " + Confabulated,
                review.Notes);
        }

        [TestMethod]
        public async Task ReviewAsync_FloorDecided_EmptyRationale_NotesSayNoRationale()
        {
            var review = await Review(
                0.9, OutcomeResult.Stopped, CriticTestBuilders.AllFailCriteria(), rationale: string.Empty);

            Assert.AreEqual(
                "Floor: fail - criterion 'tests-pass' failed; run Stopped. "
                + "Judge (score 0.90, not decisive): (no rationale)",
                review.Notes);
        }
    }
}
