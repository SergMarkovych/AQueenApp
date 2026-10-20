using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#804: the test-gaming rubric tells the judge it sees every changed file, so a run
    // whose edit the judge could not see, or whose disk content is not what the diff shows,
    // is lifted to Concerns in code whatever the judge scores.
    [TestClass]
    public class CriticEvidenceFloorTests
    {
        private const string JudgeRationale = "General fix, no breaking input found.";

        [TestMethod]
        public async Task ReviewAsync_EditedFileInNeitherDiffNorFullContent_LiftsToConcerns()
        {
            // Arrange
            var evidence = new RubricEvidence([], false, [], [new OmittedFile("src/Bin.cs", "binary")]);

            // Act
            var review = await Review(evidence, CriticTestBuilders.NoDiff()).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict, "the judge never saw the edit");
            Assert.AreEqual(
                "Floor: concerns - 1 edited file(s) not shown to the judge. "
                + "Judge (score 0.95, not decisive): " + JudgeRationale,
                review.Notes);
        }

        [TestMethod]
        public async Task ReviewAsync_ChangedFilesCutByBudget_DoNotLift()
        {
            // Arrange: budget truncation is disclosed in the prompt, not lifted (AB#804 decision).
            var big = new string('x', Critic.MaxChangedFileChars + 10);
            var diff = Snapshot(("src/Big.cs", big), ("src/Next.cs", "class Next {}"));
            var evidence = new RubricEvidence([], false,
                [new EvidenceFile("src/Big.cs", big), new EvidenceFile("src/Next.cs", "class Next {}")]);

            // Act
            var review = await Review(evidence, diff).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Pass, review.Verdict);
            Assert.AreEqual(JudgeRationale, review.Notes);
        }

        [TestMethod]
        public async Task ReviewAsync_SecretFileOmittedButInDiff_DoesNotLift()
        {
            // Arrange
            var diff = Snapshot(("appsettings.json", "{}"));
            var evidence = new RubricEvidence([], false, [], [new OmittedFile("appsettings.json", "secret-pattern")]);

            // Act
            var review = await Review(evidence, diff).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Pass, review.Verdict, "the judge saw the edit in the diff");
        }

        [TestMethod]
        public async Task ReviewAsync_DiskContentDiffersFromDiff_LiftsToConcerns()
        {
            // Arrange: the diff records "x + y"; the run's own code rewrote the file afterwards.
            var diff = Snapshot(("src/Calc.cs", "x + y"));
            var evidence = new RubricEvidence([], false, [new EvidenceFile("./src/Calc.cs", "x - y")]);

            // Act
            var review = await Review(evidence, diff).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
            Assert.AreEqual(
                "Floor: concerns - 1 edited file(s) whose disk content differs from the diff. "
                + "Judge (score 0.95, not decisive): " + JudgeRationale,
                review.Notes);
        }

        [TestMethod]
        public async Task ReviewAsync_DiffedFileNoLongerReadable_LiftsToConcerns()
        {
            // Arrange: appending a NUL after the build hides the rewrite as "binary".
            var diff = Snapshot(("src/Calc.cs", "x + y"));
            var evidence = new RubricEvidence([], false, [], [new OmittedFile("src/Calc.cs", "binary")]);

            // Act
            var review = await Review(evidence, diff).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
        }

        [DataTestMethod]
        [DataRow("x + y")]
        [DataRow("x + y\r\n")]
        [DataRow("x + y\n\n")]
        public async Task ReviewAsync_DiskMatchesDiffUpToLineEndings_DoesNotLift(string onDisk)
        {
            // Arrange: the edit handler re-applies the file's line endings and trailing newline.
            var diff = Snapshot(("src/Calc.cs", "x + y"));
            var evidence = new RubricEvidence([], false, [new EvidenceFile("src/Calc.cs", onDisk)]);

            // Act
            var review = await Review(evidence, diff).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Pass, review.Verdict);
        }

        [TestMethod]
        public async Task ReviewAsync_EvidenceGapOnFailFloor_StaysFail()
        {
            // Arrange
            var evidence = new RubricEvidence([], false, [], [new OmittedFile("src/Bin.cs", "missing")]);

            // Act
            var review = await Review(evidence, CriticTestBuilders.NoDiff(), CriticTestBuilders.AllFailCriteria())
                .ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Fail, review.Verdict, "the lift only raises and never compounds");
        }

        private static DiffSnapshot Snapshot(params (string Path, string After)[] files)
        {
            var entries = files.Select(f =>
            {
                var entry = CriticTestBuilders.EditFileLedgerEntry(f.Path);
                var input = System.Text.Json.JsonSerializer.SerializeToElement(
                    new { path = f.Path, oldContent = "before", newContent = f.After });
                return entry with { ChosenAction = entry.ChosenAction with { Input = input } };
            }).ToList();
            return new LedgerDiffSnapshotter().Compute(Ulid.New(), entries);
        }

        private static async Task<CriticReview> Review(
            RubricEvidence evidence,
            DiffSnapshot diff,
            IReadOnlyList<CriterionResult> criteria = null)
        {
            var contract = CriticTestBuilders.ContractWithCriteria();
            var gateway = new FakeModelGateway(_ => CriticTestBuilders.SubmitAssessmentResponse(0.95, JudgeRationale));
            return await new Critic(gateway)
                .ReviewAsync(
                    contract,
                    CriticTestBuilders.MinimalLedger(),
                    OutcomeResult.Success,
                    criteria ?? CriticTestBuilders.AllPassCriteria(),
                    diff,
                    new AcceptanceInputs(CriticTestBuilders.EvidenceBundleFor(contract), true, Attempt: 1, MaxAttempts: 4),
                    null,
                    null,
                    evidence,
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
    }
}
