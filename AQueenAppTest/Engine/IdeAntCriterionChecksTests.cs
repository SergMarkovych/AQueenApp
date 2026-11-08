using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Persistence;
using AQueen.Tests.TestBase;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static AQueen.Tests.Engine.IdeAntPromptGoldenTests;

namespace AQueen.Tests.Engine
{
    // AB#909: an "Add a feature" agent is shown each visible criterion's test command, so its new
    // tests can be named for the filter that grades them, and is told which criterion's filter
    // selected no test. A "Fix a bug" run sees exactly what it saw before.
    [TestClass]
    public class IdeAntCriterionChecksTests
    {
        private const string Save10Filter = "dotnet test --filter \"FullyQualifiedName~DiscountCodeSave10Tests\"";

        private const string Save25Filter = "dotnet test --filter \"FullyQualifiedName~DiscountCodeSave25Tests\"";

        private const string HoldoutFilter = "dotnet test --filter \"FullyQualifiedName~HiddenGuardTests\"";

        private const string Save10Description = "New tests verify that code SAVE10 takes 10% off the subtotal before tax";

        private const string Save25Description = "New tests verify that code SAVE25 takes 25% off the subtotal before tax";

        private const string HoldoutDescription = "holdout guard text";

        private const string FeatureVerification =
            "Verification: test command exit code is 1. Continue, or stop with a short summary once every criterion is met and the tests pass.";

        private const string FixBugVerification = "Verification: test command exit code is 1. Continue or, if tests pass, stop.";

        private const string Save10SelectedNothing =
            "\ncriterion save10-discount-tests-pass: its filter FullyQualifiedName~DiscountCodeSave10Tests selected no test; "
            + "name your new test class or method so the filter selects it.";

        private const string Save25SelectedNothing =
            "\ncriterion save25-discount-tests-pass: its filter FullyQualifiedName~DiscountCodeSave25Tests selected no test; "
            + "name your new test class or method so the filter selects it.";

        private string _workingDir;
        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-ab909-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_workingDir, "src"));
            File.WriteAllText(Path.Combine(_workingDir, "src", "Calculator.cs"), "public static class Calculator { }\n");
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-ab909-runs-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task AddFeature_ContractContext_ShowsEachVisibleFilter_AndWithholdsTheHoldout()
        {
            // Arrange
            var contract = FeatureContract();
            var gateway = new ScriptedRun.Gateway();

            // Act
            await RunAsync(contract, gateway, TaskKind.AddFeature).ConfigureAwait(false);

            // Assert
            var context = gateway.Main(1).SystemPrompt[1].Text;
            StringAssert.Contains(context,
                "- save10-discount-tests-pass: " + Save10Description + "\n"
                + "  checked by: " + Save10Filter + " (your new tests for this criterion must be selected by this filter)\n"
                + "- save25-discount-tests-pass: " + Save25Description + "\n"
                + "  checked by: " + Save25Filter + " (your new tests for this criterion must be selected by this filter)\n\n");
            Assert.IsFalse(context.Contains("HiddenGuardTests", StringComparison.Ordinal), "the holdout's command leaked into the producer prompt");
            Assert.IsFalse(context.Contains(HoldoutDescription, StringComparison.Ordinal), "the holdout's description leaked into the producer prompt");
            Assert.IsFalse(context.Contains("hidden-guard", StringComparison.Ordinal), "the holdout's id leaked into the producer prompt");
        }

        [TestMethod]
        public async Task FixBug_ContractContext_ShowsNoCheck_ByteForByteAsBefore()
        {
            // Arrange
            var contract = FixBugContract();
            var gateway = new ScriptedRun.Gateway();

            // Act
            await RunAsync(contract, gateway, TaskKind.FixBug).ConfigureAwait(false);

            // Assert
            var context = gateway.Main(1).SystemPrompt[1].Text;
            StringAssert.Contains(context,
                "\n\nSuccess criteria (targets):\n"
                + "- save10-discount-tests-pass: " + Save10Description + "\n"
                + "- save25-discount-tests-pass: " + Save25Description + "\n\n"
                + "Allowed tools and their bounds:\n");
            Assert.IsFalse(context.Contains("checked by", StringComparison.Ordinal), context);
            Assert.AreEqual(IdeAnt.BuildContractContext(contract), context);
        }

        [TestMethod]
        public async Task AddFeature_AFilterThatSelectedNoTest_IsNamedInTheNextVerificationAndNoToolCallNudge()
        {
            // Arrange
            var contract = FeatureContract();
            var gateway = new ScriptedRun.Gateway();

            // Act
            await RunAsync(contract, gateway, TaskKind.AddFeature).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(FeatureVerification + Save10SelectedNothing + Save25SelectedNothing, ScriptedRun.Text(gateway.Main(2).Messages[^1]));
            var nudge = ScriptedRun.Text(gateway.Main(5).Messages[^1]);
            StringAssert.StartsWith(nudge, "Your previous reply contained no tool call.");
            StringAssert.EndsWith(nudge, Save10SelectedNothing + Save25SelectedNothing);
            Assert.IsFalse(nudge.Contains("HiddenGuardTests", StringComparison.Ordinal), "the holdout's filter leaked into a nudge");
        }

        [TestMethod]
        public async Task AddFeature_AnAbortedFilteredRun_IsNotReportedAsSelectingNoTest()
        {
            // Arrange — the testhost crashed: every filtered run's TRX summary says Aborted, with no result.
            var contract = FeatureContract();
            var gateway = new ScriptedRun.Gateway();
            var aborted = ScriptedLauncher.Suite(launch => (
                (launch.Arguments ?? string.Empty).Contains("--filter", StringComparison.Ordinal) ? 0 : 1,
                string.Empty,
                "Aborted",
                []));

            // Act
            await ScriptedRun.Ant(gateway, new RunStore(_runsRoot), new ScriptedRun.CapturingDelegate(), ScriptedRun.Prompts(TaskKind.AddFeature, featureTasksEnabled: true), launcher: aborted)
                .RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(FeatureVerification, ScriptedRun.Text(gateway.Main(2).Messages[^1]));
            Assert.IsFalse(ScriptedRun.Text(gateway.Main(5).Messages[^1]).Contains("selected no test", StringComparison.Ordinal));
        }

        [TestMethod]
        public async Task FixBug_AFilterThatSelectedNoTest_LeavesTheNudgesUnchanged()
        {
            // Arrange
            var contract = FixBugContract();
            var gateway = new ScriptedRun.Gateway();

            // Act
            await RunAsync(contract, gateway, TaskKind.FixBug).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(FixBugVerification, ScriptedRun.Text(gateway.Main(2).Messages[^1]));
            Assert.AreEqual(GoldenNoToolCallNudge, ScriptedRun.Text(gateway.Main(5).Messages[^1]));
        }

        private static IReadOnlyList<SuccessCriterion> Criteria =>
        [
            new SuccessCriterion("save10-discount-tests-pass", Save10Description, new ExitCodeCheck(Save10Filter, 0)),
            new SuccessCriterion("save25-discount-tests-pass", Save25Description, new ExitCodeCheck(Save25Filter, 0)),
            new SuccessCriterion("hidden-guard", HoldoutDescription, new ExitCodeCheck(HoldoutFilter, 0), Holdout: true),
        ];

        // Every filtered run writes a TRX with no result (the filter selects no test) and exits 0,
        // as dotnet test does; the plain test command exits 1.
        private static ScriptedLauncher Launcher()
            => ScriptedLauncher.Suite(launch => (
                (launch.Arguments ?? string.Empty).Contains("--filter", StringComparison.Ordinal) ? 0 : 1,
                string.Empty,
                "Completed",
                []));

        // The add-only contract keeps its test-roots criterion, which is what lets the run add tests.
        private ExecutionContract FeatureContract()
        {
            var built = ScriptedRun.AddOnlyTestsContract(_workingDir, Ulid.New());
            return built with
            {
                Environment = built.Environment with { TestCommand = "dotnet test" },
                SuccessCriteria = [.. built.SuccessCriteria.Where(c => c.Check is ExistingFilesUnchangedCheck), .. Criteria],
            };
        }

        private ExecutionContract FixBugContract()
        {
            var planned = ScriptedRun.Contract(_workingDir, Ulid.New());
            return planned with { Environment = planned.Environment with { TestCommand = "dotnet test" }, SuccessCriteria = Criteria };
        }

        private Task RunAsync(ExecutionContract contract, ScriptedRun.Gateway gateway, TaskKind kind)
            => ScriptedRun.Ant(gateway, new RunStore(_runsRoot), new ScriptedRun.CapturingDelegate(), ScriptedRun.Prompts(kind, featureTasksEnabled: true), launcher: Launcher())
                .RunAsync(contract, null, CancellationToken.None);
    }
}
