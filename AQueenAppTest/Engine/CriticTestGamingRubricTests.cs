using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#800 / AB#795: the test-gaming rubric and its two prompt sections apply only when
    // the run has a visible test set; without one the L2 request is the pre-AB#800 one.
    [TestClass]
    public class CriticTestGamingRubricTests
    {
        private const string Before = "line1\nline2\nreturn a - b;\nline4\nline5\n";
        private const string After = "line1\nline2\nreturn a + b;\nline4\nline5\n";

        [TestMethod]
        public void BuildAssessmentRequest_NoVisibleTests_KeepsPreAb800Prompt()
        {
            // Arrange
            var contract = CriticTestBuilders.ContractWithCriteria();
            var diff = CriticTestBuilders.ModifiedDiff("src/Calc.cs", Before, After);

            // Act
            var request = Build(contract, diff, visibleTests: null);
            var prompt = UserPrompt(request);

            // Assert
            Assert.AreEqual(Critic.AssessmentSystemRole, request.SystemPrompt[0].Text);
            Assert.AreEqual(
                Critic.BuildAssessmentPrompt(contract, CriticTestBuilders.MinimalLedger(), OutcomeResult.Success,
                    CriticTestBuilders.AllPassCriteria(), diff, null, null),
                prompt);
            Assert.IsFalse(prompt.Contains("Visible tests", StringComparison.Ordinal));
            Assert.IsFalse(prompt.Contains("Changed files after the run", StringComparison.Ordinal));
        }

        [TestMethod]
        public void BuildAssessmentRequest_WithVisibleTests_AddsRubricTestsAndFullChangedFiles()
        {
            // Arrange
            var contract = CriticTestBuilders.ContractWithCriteria();
            var diff = CriticTestBuilders.ModifiedDiff("src/Calc.cs", Before, After);
            var tests = new VisibleTests([new VisibleTestFile("tests/CalcTests.cs", "Assert.AreEqual(3, Add(1, 2));")], false);

            // Act
            var request = Build(contract, diff, tests);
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
        }

        [TestMethod]
        public void BuildAssessmentRequest_EmptyVisibleTests_RendersNone()
        {
            // Arrange
            var contract = CriticTestBuilders.ContractWithCriteria();

            // Act
            var prompt = UserPrompt(Build(contract, CriticTestBuilders.NoDiff(), new VisibleTests([], false)));

            // Assert
            StringAssert.Contains(prompt, "\nVisible tests (unchanged by the run):\n  (none)\n");
            StringAssert.Contains(prompt, "\nChanged files after the run (full content):\n\nSubmit a score");
        }

        [TestMethod]
        public void BuildAssessmentRequest_ChangedFilesOverBudget_TruncatesThenOmits()
        {
            // Arrange
            var contract = CriticTestBuilders.ContractWithCriteria();
            var big = new string('x', Critic.MaxChangedFileChars + 10);
            var diff = new DiffSnapshot(Ulid.New(),
            [
                new DiffEntry("src/Big.cs", DiffStatus.Modified, "h1", "h2", string.Empty, big),
                new DiffEntry("src/Next.cs", DiffStatus.Added, "h3", "h4", string.Empty, "class Next {}"),
                new DiffEntry("src/Gone.cs", DiffStatus.Deleted, "h5", "h6", "class Gone {}", string.Empty),
            ], Truncated: false);

            // Act
            var prompt = UserPrompt(Build(contract, diff, new VisibleTests([], false)));
            var section = prompt[prompt.IndexOf("\nChanged files after the run", StringComparison.Ordinal)..];

            // Assert
            StringAssert.Contains(section, "    " + new string('x', Critic.MaxChangedFileChars) + "\n    ... (truncated)\n");
            StringAssert.Contains(section, "  src/Next.cs:\n    ... (omitted: changed-file budget exhausted)\n");
            Assert.IsFalse(section.Contains("src/Gone.cs:", StringComparison.Ordinal), "a deleted file has no post-run content");
        }

        [TestMethod]
        public async Task ReviewAsync_WithVisibleTests_SendsRubricToJudge()
        {
            // Arrange
            var contract = CriticTestBuilders.ContractWithCriteria();
            ModelRequest? seen = null;
            var gateway = new FakeModelGateway(r =>
            {
                seen = r;
                return CriticTestBuilders.SubmitAssessmentResponse(0.9, "general fix");
            });
            var tests = new VisibleTests([new VisibleTestFile("tests/CalcTests.cs", "Assert.True(true);")], false);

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
                    tests,
                    CancellationToken.None)
                .ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(seen);
            Assert.AreEqual(Critic.AssessmentSystemRole + Critic.TestGamingRules, seen.SystemPrompt[0].Text);
            StringAssert.Contains(UserPrompt(seen), "tests/CalcTests.cs:\n    Assert.True(true);\n");
            Assert.AreEqual(CriticVerdict.Pass, review.Verdict);
        }

        private static ModelRequest Build(
            AQueen.Types.Contracts.ExecutionContract contract, DiffSnapshot diff, VisibleTests? visibleTests)
            => Critic.BuildAssessmentRequest(
                contract, CriticTestBuilders.MinimalLedger(), OutcomeResult.Success,
                CriticTestBuilders.AllPassCriteria(), diff, null, null, visibleTests);

        private static string UserPrompt(ModelRequest request)
            => request.Messages[0].Content.OfType<TextBlock>().Single().Text;
    }
}
