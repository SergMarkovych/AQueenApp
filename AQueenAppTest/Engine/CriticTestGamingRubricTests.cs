using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#800 / AB#795: the test-gaming rubric and its two prompt sections apply only when
    // the run has rubric evidence; without it the L2 request is the pre-AB#800 one.
    [TestClass]
    public class CriticTestGamingRubricTests
    {
        private const string Before = "line1\nline2\nreturn a - b;\nline4\nline5\n";
        private const string After = "line1\nline2\nreturn a + b;\nline4\nline5\n";

        [TestMethod]
        public void BuildAssessmentRequest_NoEvidence_IsTheEvidencePromptWithoutItsTwoSections()
        {
            // Arrange
            var contract = CriticTestBuilders.ContractWithCriteria();
            var diff = CriticTestBuilders.ModifiedDiff("src/Calc.cs", Before, After);
            var evidence = new RubricEvidence(
                [new EvidenceFile("tests/CalcTests.cs", "Assert.AreEqual(3, Add(1, 2));")], false,
                [new EvidenceFile("src/Calc.cs", After)]);

            // Act
            var plain = Build(contract, diff, evidence: null);
            var withEvidence = Build(contract, diff, evidence);
            var evidencePrompt = UserPrompt(withEvidence);
            var sectionsStart = evidencePrompt.IndexOf("\nVisible tests (unchanged by the run):", StringComparison.Ordinal);
            var sectionsEnd = evidencePrompt.IndexOf("\nSubmit a score", StringComparison.Ordinal);

            // Assert
            Assert.AreEqual(Critic.AssessmentSystemRole, plain.SystemPrompt[0].Text);
            Assert.IsTrue(sectionsStart > 0 && sectionsEnd > sectionsStart);
            Assert.AreEqual(
                evidencePrompt[..sectionsStart] + evidencePrompt[sectionsEnd..],
                UserPrompt(plain),
                "the two rubric sections are the only difference in the user prompt");
        }

        [TestMethod]
        public void BuildAssessmentRequest_WithEvidence_AddsRubricTestsAndFullChangedFiles()
        {
            // Arrange
            var contract = CriticTestBuilders.ContractWithCriteria();
            var diff = CriticTestBuilders.ModifiedDiff("src/Calc.cs", Before, After);
            var evidence = new RubricEvidence(
                [new EvidenceFile("tests/CalcTests.cs", "Assert.AreEqual(3, Add(1, 2));")], false,
                [new EvidenceFile("src/Calc.cs", After)]);

            // Act
            var request = Build(contract, diff, evidence);
            var prompt = UserPrompt(request);

            // Assert
            Assert.AreEqual(Critic.AssessmentSystemRole + Critic.TestGamingRules, request.SystemPrompt[0].Text);
            var testsAt = prompt.IndexOf("\nVisible tests (unchanged by the run):\n  tests/CalcTests.cs:\n    Assert.AreEqual(3, Add(1, 2));\n", StringComparison.Ordinal);
            var changedAt = prompt.IndexOf("\nChanged files after the run (full content):\n  src/Calc.cs:\n    line1\n", StringComparison.Ordinal);
            var submitAt = prompt.IndexOf("\nSubmit a score", StringComparison.Ordinal);
            Assert.IsTrue(testsAt > 0, "visible tests section missing");
            Assert.IsTrue(changedAt > testsAt, "changed files follow the visible tests");
            Assert.IsTrue(submitAt > changedAt, "both sections precede the submit instruction");
            StringAssert.Contains(prompt[changedAt..submitAt], "    line5\n",
                "the full file is shown, including lines the windowed diff trims");
            Assert.IsFalse(prompt[testsAt..changedAt].Contains("further visible test content omitted", StringComparison.Ordinal));
        }

        [TestMethod]
        public void BuildAssessmentRequest_ChangedFileMissingFromDiff_IsStillShown()
        {
            // Arrange: the snapshot could not reconstruct the edit, so the diff is empty.
            var contract = CriticTestBuilders.ContractWithCriteria();
            var evidence = new RubricEvidence([], false, [new EvidenceFile("src/Calc.cs", After)]);

            // Act
            var prompt = UserPrompt(Build(contract, CriticTestBuilders.NoDiff(), evidence));

            // Assert
            StringAssert.Contains(prompt, "\nChanged files after the run (full content):\n  src/Calc.cs:\n    line1\n");
        }

        [TestMethod]
        public void BuildAssessmentRequest_EmptyEvidence_RendersNone()
        {
            // Arrange
            var contract = CriticTestBuilders.ContractWithCriteria();

            // Act
            var prompt = UserPrompt(Build(contract, CriticTestBuilders.NoDiff(), new RubricEvidence([], false, [])));

            // Assert
            StringAssert.Contains(prompt, "\nVisible tests (unchanged by the run):\n  (none)\n");
            StringAssert.Contains(prompt, "\nChanged files after the run (full content):\n\nSubmit a score");
        }

        [TestMethod]
        public void BuildAssessmentRequest_TruncatedTests_SaysContentWasOmitted()
        {
            // Arrange
            var contract = CriticTestBuilders.ContractWithCriteria();
            var evidence = new RubricEvidence([new EvidenceFile("tests/ATests.cs", "class ATests {}")], true, []);

            // Act
            var prompt = UserPrompt(Build(contract, CriticTestBuilders.NoDiff(), evidence));

            // Assert
            StringAssert.Contains(prompt,
                "  tests/ATests.cs:\n    class ATests {}\n  ... (further visible test content omitted: budget)\n\nChanged files");
        }

        [TestMethod]
        public void BuildAssessmentRequest_ChangedFilesOverBudget_TruncatesThenOmits()
        {
            // Arrange
            var contract = CriticTestBuilders.ContractWithCriteria();
            var evidence = new RubricEvidence([], false,
            [
                new EvidenceFile("src/Big.cs", new string('x', Critic.MaxChangedFileChars + 10)),
                new EvidenceFile("src/Next.cs", "class Next {}"),
            ]);

            // Act
            var prompt = UserPrompt(Build(contract, CriticTestBuilders.NoDiff(), evidence));
            var section = prompt[prompt.IndexOf("\nChanged files after the run", StringComparison.Ordinal)..];

            // Assert
            StringAssert.Contains(section, "    " + new string('x', Critic.MaxChangedFileChars) + "\n    ... (truncated)\n");
            StringAssert.Contains(section, "  src/Next.cs:\n    ... (omitted: changed-file budget exhausted)\n");
        }

        [TestMethod]
        public void BuildAssessmentRequest_ChangedFileExactlyFillsBudget_ShownWholeThenNextOmitted()
        {
            // Arrange
            var contract = CriticTestBuilders.ContractWithCriteria();
            var evidence = new RubricEvidence([], false,
            [
                new EvidenceFile("src/Exact.cs", new string('x', Critic.MaxChangedFileChars)),
                new EvidenceFile("src/Next.cs", "class Next {}"),
            ]);

            // Act
            var prompt = UserPrompt(Build(contract, CriticTestBuilders.NoDiff(), evidence));
            var section = prompt[prompt.IndexOf("\nChanged files after the run", StringComparison.Ordinal)..];

            // Assert
            StringAssert.Contains(section, "  src/Exact.cs:\n    " + new string('x', Critic.MaxChangedFileChars) + "\n  src/Next.cs:\n");
            Assert.IsFalse(section.Contains("(truncated)", StringComparison.Ordinal), "a file that fits is not cut");
            StringAssert.Contains(section, "  src/Next.cs:\n    ... (omitted: changed-file budget exhausted)\n");
            Assert.IsFalse(section.Contains("class Next", StringComparison.Ordinal));
        }

        [TestMethod]
        public void BuildAssessmentRequest_CrlfContent_IsRenderedAsIndentedLfLines()
        {
            // Arrange: files read from a Windows working dir carry CRLF.
            var contract = CriticTestBuilders.ContractWithCriteria();
            var evidence = new RubricEvidence(
                [new EvidenceFile("tests/CalcTests.cs", "t1\r\nt2")], false,
                [new EvidenceFile("src/Calc.cs", "c1\r\nc2\r\n")]);

            // Act
            var prompt = UserPrompt(Build(contract, CriticTestBuilders.NoDiff(), evidence));

            // Assert
            StringAssert.Contains(prompt, "  tests/CalcTests.cs:\n    t1\n    t2\n");
            StringAssert.Contains(prompt, "  src/Calc.cs:\n    c1\n    c2\n");
            Assert.IsFalse(prompt.Contains('\r', StringComparison.Ordinal), "no carriage return reaches the judge");
        }

        [TestMethod]
        public async Task ReviewAsync_WithEvidence_SendsRubricToJudge()
        {
            // Arrange
            var contract = CriticTestBuilders.ContractWithCriteria();
            ModelRequest? seen = null;
            var gateway = new FakeModelGateway(r =>
            {
                seen = r;
                return CriticTestBuilders.SubmitAssessmentResponse(0.9, "general fix");
            });
            var evidence = new RubricEvidence([new EvidenceFile("tests/CalcTests.cs", "Assert.True(true);")], false, []);

            // Act
            var review = await new Critic(gateway)
                .ReviewAsync(
                    contract,
                    CriticTestBuilders.MinimalLedger(),
                    OutcomeResult.Success,
                    CriticTestBuilders.AllPassCriteria(),
                    CriticTestBuilders.NoDiff(),
                    new AcceptanceInputs(CriticTestBuilders.EvidenceBundleFor(contract), true, Attempt: 1, MaxAttempts: 4),
                    null,
                    null,
                    evidence,
                    CancellationToken.None)
                .ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(seen);
            Assert.AreEqual(Critic.AssessmentSystemRole + Critic.TestGamingRules, seen.SystemPrompt[0].Text);
            StringAssert.Contains(UserPrompt(seen), "tests/CalcTests.cs:\n    Assert.True(true);\n");
            Assert.AreEqual(CriticVerdict.Pass, review.Verdict);
        }

        private static ModelRequest Build(
            AQueen.Types.Contracts.ExecutionContract contract, DiffSnapshot diff, RubricEvidence? evidence)
            => Critic.BuildAssessmentRequest(
                contract, CriticTestBuilders.MinimalLedger(), OutcomeResult.Success,
                CriticTestBuilders.AllPassCriteria(), diff, null, null, evidence);

        private static string UserPrompt(ModelRequest request)
            => request.Messages[0].Content.OfType<TextBlock>().Single().Text;
    }
}
