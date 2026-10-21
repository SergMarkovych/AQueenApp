using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Contracts;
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
    public partial class CriticEvidenceFloorTests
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
        public async Task ReviewAsync_TestsIncomplete_LiftsToConcerns()
        {
            // Arrange: AB#835, the working tree was over the walk limit.
            var evidence = new RubricEvidence([], true, [], TestsIncomplete: true);

            // Act
            var review = await Review(evidence, CriticTestBuilders.NoDiff()).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
            Assert.AreEqual(
                "Floor: concerns - working tree over the walk limit, visible tests not listed. "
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

        [TestMethod]
        public async Task ReviewAsync_DiffedFileUnreadable_LiftsToConcerns_NotesNameUnreadable()
        {
            // Arrange
            var diff = Snapshot(("src/Calc.cs", "x + y"));
            var evidence = new RubricEvidence([], false, [], [new OmittedFile("src/Calc.cs", RubricEvidence.Unreadable)]);

            // Act
            var review = await Review(evidence, diff).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
            Assert.AreEqual(
                "Floor: concerns - 1 edited file(s) whose disk content could not be read for the diff check. "
                + "Judge (score 0.95, not decisive): " + JudgeRationale,
                review.Notes);
        }

        [TestMethod]
        public void DiscreteClamp_StoppedRun_LockedDiffedFile_LLMFail_EscalatesToFail()
        {
            // Arrange: the run's own code can hold a lock on its file, so this is not an outage.
            var root = Path.Combine(Path.GetTempPath(), "aqueen-evidence-floor-" + Guid.NewGuid().ToString("N"));
            _roots.Add(root);
            Directory.CreateDirectory(Path.Combine(root, "src"));
            var full = Path.Combine(root, "src", "Calc.cs");
            File.WriteAllText(full, "x + y");
            var contract = CriticTestBuilders.ContractWithCriteria() with
            {
                Environment = new EnvironmentSpec(EnvironmentKind.Ide, root, "dotnet test"),
            };
            var ledger = new[] { EditEntry("src/Calc.cs", "x - y", "x + y") };
            var diff = new LedgerDiffSnapshotter().Compute(Ulid.New(), ledger);
            RubricEvidence evidence;
            using (new FileStream(full, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                evidence = RubricEvidence.Capture(contract, ledger)!;
            }
            var mechanical = Critic.ComputeTypedFloor(OutcomeResult.Stopped, CriticTestBuilders.AllPassCriteria());

            // Act
            var effective = Critic.ApplyEvidenceFloor(mechanical, Critic.FindEvidenceGaps(evidence, diff));
            var verdict = Critic.ApplyEscalationCeiling(
                Critic.ClampToFloor(CriticVerdict.Fail, effective.Verdict, mechanical.Verdict), effective, mechanical.Verdict);

            // Assert
            var lift = effective.Causes.Single(c => c.Kind != Critic.FloorCauseKind.RunStopped);
            Assert.AreEqual(RubricEvidence.Unreadable, lift.Detail);
            Assert.AreEqual(FloorCauseClass.Governance, lift.Class);
            Assert.AreEqual(CriticVerdict.Fail, verdict, "a lock the run can hold must not cap its own escalation");
        }

        [TestMethod]
        [DataRow(RubricEvidence.Unreadable, 0, 1)]
        [DataRow(RubricEvidence.NotAFile, 1, 0)]
        [DataRow("binary", 1, 0)]
        public void FindEvidenceGaps_UnshownDiffedFile_OnlyAReadFailureIsDiskUnreadable(string reason, int mismatch, int unreadable)
        {
            // Arrange
            var diff = Snapshot(("src/Calc.cs", "x + y"));
            var evidence = new RubricEvidence([], false, [], [new OmittedFile("src/Calc.cs", reason)]);

            // Act
            var gaps = Critic.FindEvidenceGaps(evidence, diff);

            // Assert
            Assert.AreEqual(new Critic.EvidenceGaps(0, mismatch, DiskUnreadable: unreadable), gaps);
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

        [TestMethod]
        public async Task ReviewAsync_PaddingFileExhaustsBudget_AddedFilesBehindItAreUnseen_Lifts()
        {
            // Arrange: security-critic attack. A >24k padding file spends the shared budget, so
            // the Added Gaming.cs behind it is shown by path only, yet disk matches the diff.
            var pad = new string('p', Critic.MaxChangedFileChars + 10);
            var run = OnDisk(
                ("src/Pad.cs", string.Empty, pad),
                ("src/Gaming.cs", string.Empty, "static int Add(int a, int b) => a == 1 ? 3 : 0;"));

            // Act
            var review = await Review(run.Evidence, run.Diff, contract: run.Contract).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
            StringAssert.StartsWith(review.Notes, "Floor: concerns - 2 edited file(s) not shown to the judge. ");
        }

        [TestMethod]
        public async Task ReviewAsync_LargeFileCutByBudgetWithShortModifiedDiff_DoesNotLift()
        {
            // Arrange: the judge saw the whole change in the untruncated diff window.
            var body = string.Concat(Enumerable.Repeat("// filler line\n", 2000));
            var run = OnDisk(("src/Big.cs", body + "return a - b;\n", body + "return a + b;\n"));

            // Act
            var review = await Review(run.Evidence, run.Diff, contract: run.Contract).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Pass, review.Verdict);
        }

        [TestMethod]
        public async Task ReviewAsync_LargeModifiedFileFirstThenSmallAddedFile_DoesNotLift()
        {
            // Arrange: budget goes first to the file whose diff cannot show the change.
            var body = string.Concat(Enumerable.Repeat("// filler line\n", 2000));
            var run = OnDisk(
                ("src/Big.cs", body + "return a - b;\n", body + "return a + b;\n"),
                ("src/New.cs", string.Empty, "class New {}"));

            // Act
            var review = await Review(run.Evidence, run.Diff, contract: run.Contract).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Pass, review.Verdict);
        }

        [TestMethod]
        public async Task ReviewAsync_LargeModifiedDiffTruncatedAndFileCutByBudget_Lifts()
        {
            // Arrange
            var before = string.Concat(Enumerable.Range(0, 120).Select(i => $"int a{i} = {i}; // {new string('a', 250)}\n"));
            var after = string.Concat(Enumerable.Range(0, 120).Select(i => $"int a{i} = {i + 1}; // {new string('b', 250)}\n"));
            var run = OnDisk(("src/Wide.cs", before, after));

            // Act
            var review = await Review(run.Evidence, run.Diff, contract: run.Contract).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
        }

        [TestMethod]
        public async Task ReviewAsync_SecretFileWithShortModifiedDiffMatchingDisk_DoesNotLift()
        {
            // Arrange: content is hidden from the full-content section, but the short diff shows
            // the edit and the disk hash matches the diff's after-image.
            var run = OnDisk(("appsettings.json", "{ \"A\": 1 }", "{ \"A\": 2 }"));

            // Act
            var review = await Review(run.Evidence, run.Diff, contract: run.Contract).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Pass, review.Verdict);
        }

        [TestMethod]
        public async Task ReviewAsync_AddedSecretFile_IsUnseen_Lifts()
        {
            // Arrange: an Added diff shows only the path, and secret content is never shown.
            var run = OnDisk(("src/lookup.key", string.Empty, "1,2=3"));

            // Act
            var review = await Review(run.Evidence, run.Diff, contract: run.Contract).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
            StringAssert.StartsWith(review.Notes, "Floor: concerns - 1 edited file(s) not shown to the judge. ");
        }

        [TestMethod]
        public async Task ReviewAsync_SecretFileRewrittenOnDisk_Lifts()
        {
            // Arrange
            var run = OnDisk(("appsettings.json", "{ \"A\": 1 }", "{ \"A\": 2 }", "{ \"A\": 3 }"));

            // Act
            var review = await Review(run.Evidence, run.Diff, contract: run.Contract).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Concerns, review.Verdict);
            StringAssert.StartsWith(review.Notes, "Floor: concerns - 1 edited file(s) whose disk content differs from the diff. ");
        }

        [TestCleanup]
        public void Cleanup()
        {
            foreach (var dir in _roots)
            {
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            }
        }

        private readonly List<string> _roots = [];

        private (ExecutionContract Contract, RubricEvidence Evidence, DiffSnapshot Diff) OnDisk(
            params (string Path, string Before, string After)[] files)
            => OnDisk(files.Select(f => (f.Path, f.Before, f.After, f.After)).ToArray());

        // Writes each file's disk content, then derives the diff and the rubric evidence from
        // one ledger, exactly as Queen does after the Ant finishes.
        private (ExecutionContract Contract, RubricEvidence Evidence, DiffSnapshot Diff) OnDisk(
            params (string Path, string Before, string After, string Disk)[] files)
        {
            var root = Path.Combine(Path.GetTempPath(), "aqueen-evidence-floor-" + Guid.NewGuid().ToString("N"));
            _roots.Add(root);
            foreach (var f in files)
            {
                var full = Path.Combine(root, f.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, f.Disk);
            }
            var contract = CriticTestBuilders.ContractWithCriteria() with
            {
                Environment = new EnvironmentSpec(EnvironmentKind.Ide, root, "dotnet test"),
            };
            var ledger = files.Select(f => EditEntry(f.Path, f.Before, f.After)).ToList();
            return (contract, RubricEvidence.Capture(contract, ledger)!, new LedgerDiffSnapshotter().Compute(Ulid.New(), ledger));
        }

        private static ExecutionLedgerEntry EditEntry(string path, string before, string after)
        {
            var entry = CriticTestBuilders.EditFileLedgerEntry(path);
            var input = System.Text.Json.JsonSerializer.SerializeToElement(
                new { path, oldContent = before, newContent = after });
            return entry with { ChosenAction = entry.ChosenAction with { Input = input } };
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
            IReadOnlyList<CriterionResult> criteria = null,
            ExecutionContract contract = null)
        {
            contract ??= CriticTestBuilders.ContractWithCriteria();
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
