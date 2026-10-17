using System.Text.Json;
using System.Text.Json.Nodes;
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
                    CancellationToken.None)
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
        public async Task ReviewAsync_UnresolvedProvenanceLift_HighScore_NotesNameLiftReason()
        {
            var review = await Review(
                0.95, OutcomeResult.Success, CriticTestBuilders.AllPassCriteria(),
                provenance:
                [
                    new ProvenanceCheckResult(Ulid.New(), Ulid.New(), Resolved: false, "no completed run for that id"),
                    new ProvenanceCheckResult(Ulid.New(), Ulid.New(), Resolved: true, "chains to a completed run tree"),
                ]);

            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
            Assert.AreEqual(
                "Floor: concerns - 1 recalled memory claim(s) with no source run. "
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

        [TestMethod]
        public void BuildAssessmentPrompt_RunTestsStep_RendersExitCodeAndLegend()
        {
            var contract = CriticTestBuilders.ContractWithCriteria();

            var prompt = Critic.BuildAssessmentPrompt(
                contract, [RunTestsEntry(exitCode: 1)], OutcomeResult.Stopped,
                CriticTestBuilders.AllFailCriteria(), CriticTestBuilders.NoDiff(), null, null);

            StringAssert.Contains(prompt, "step 4: action=RunTests, actionStatus=Ok, verification=Pass, exitCode=1\n");
            StringAssert.Contains(prompt, "Ledger-legend: actionStatus=Ok means the action executed, NOT that it succeeded.");
            StringAssert.Contains(prompt, "The test outcome is the RunTests exitCode (0 = tests passed)");
        }

        [TestMethod]
        public void BuildAssessmentPrompt_NonRunTestsStep_HasNoExitCode()
        {
            var contract = CriticTestBuilders.ContractWithCriteria();

            var prompt = Critic.BuildAssessmentPrompt(
                contract, CriticTestBuilders.MinimalLedger(), OutcomeResult.Success,
                CriticTestBuilders.AllPassCriteria(), CriticTestBuilders.NoDiff(), null, null);

            StringAssert.Contains(prompt, "step 1: action=ReadFile, actionStatus=Ok, verification=Partial\n");
        }

        // Shape mirrors a real IdeAnt run_tests entry: the handler always reports Ok and
        // the read-only branch always records verification=Pass; the outcome is exitCode.
        private static ExecutionLedgerEntry RunTestsEntry(int exitCode)
        {
            var empty = JsonDocument.Parse("{}").RootElement;
            var output = JsonSerializer.SerializeToElement(new JsonObject
            {
                ["command"] = "dotnet test",
                ["exitCode"] = exitCode,
                ["stdout"] = "Failed: 1",
                ["stderr"] = string.Empty,
            });
            var now = DateTimeOffset.UtcNow;
            return new ExecutionLedgerEntry(
                EntryId: Ulid.New(),
                RunId: Ulid.New(),
                TaskId: Ulid.New(),
                ContractId: Ulid.New(),
                StepNumber: 4,
                ActorId: "ide-ant",
                ObservedState: new Observation("v1-ide-observation", empty),
                Interpretation: new Interpretation("(empty)", []),
                ChosenAction: new AgentAction(ActionKind.RunTests, empty),
                RejectedActions: [],
                ExpectedResult: new Expectation("none", empty),
                ActualResult: new ActionResult(ActionResultStatus.Ok, output, null, 0),
                VerificationResult: new Verification(VerificationStatus.Pass, "read-only action; no post-state to verify", []),
                Confidence: 1.0m,
                Usage: CriticTestBuilders.ZeroUsage(),
                StartedAt: now,
                FinishedAt: now);
        }
    }
}
