using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static AQueen.Tests.Engine.IdeAntPromptGoldenTests;

namespace AQueen.Tests.Engine
{
    // ADR-0025 D2 (AB#913): a "Clean up code" run through IdeAnt: the kind and its template are
    // sealed at step 0, the run-start manifest of every file is journaled, and the run passes only
    // once a production file changed, with every test file left as it was.
    [TestClass]
    public class IdeAntCleanUpTaskKindTests
    {
        private const string StartCalculator = "public static class Calculator\n{\n    public static int Add(int a, int b) { return a + b; }\n}\n";

        private const string CleanCalculator = "public static class Calculator\n{\n    public static int Add(int a, int b) => a + b;\n}\n";

        private static string PassingCommand => OperatingSystem.IsWindows() ? "cmd /c exit 0" : "true";

        private string _workingDir;
        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-ab913-run-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_workingDir, "src"));
            Directory.CreateDirectory(Path.Combine(_workingDir, "tests"));
            File.WriteAllText(Path.Combine(_workingDir, "src", "Calculator.cs"), StartCalculator);
            File.WriteAllText(Path.Combine(_workingDir, "tests", "CalculatorTests.cs"), "public class CalculatorTests { }\n");
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-ab913-runs-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task CleanUp_AProductionEdit_Succeeds_AndTheKindAndManifestAreJournaledAtStepZero()
        {
            // Arrange
            var runStore = new RunStore(_runsRoot);
            var contract = CleanUpContract();
            var gateway = new EditingGateway(edit: true);

            // Act
            var result = await ScriptedRun.Ant(gateway, runStore, new ScriptedRun.CapturingDelegate(), ScriptedRun.Prompts(TaskKind.Refactor, featureTasksEnabled: true))
                .RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(OutcomeResult.Success, result.Result, string.Join("; ", result.SuccessCriteria.Select(c => $"{c.CriterionId}={c.Status} {c.Reason}")));
            Assert.AreEqual(CriterionStatus.Pass, result.SuccessCriteria.Single(c => c.CriterionId == Planner.ProductionChangedId).Status);
            var journal = await runStore.ReadJournalAsync(contract.RunId, CancellationToken.None).ConfigureAwait(false);
            var seal = journal.Single(e => e.Kind == IdeAnt.TaskKindSealKind);
            StringAssert.Contains(seal.ResultJson, "\"clean-up-code\"");
            Assert.AreEqual(1, journal.Count(e => e.StepNumber == 0 && e.Kind == RunStartTree.ManifestKind));
            StringAssert.Contains(gateway.FirstSystemPrompt, "Your goal: restructure the production code");
        }

        [TestMethod]
        public async Task CleanUp_NoEdit_IsNotASuccess_AndSaysNothingWasCleanedUp()
        {
            // Arrange
            var runStore = new RunStore(_runsRoot);
            var contract = CleanUpContract();

            // Act
            var result = await ScriptedRun.Ant(new EditingGateway(edit: false), runStore, new ScriptedRun.CapturingDelegate(), ScriptedRun.Prompts(TaskKind.Refactor, featureTasksEnabled: true))
                .RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreNotEqual(OutcomeResult.Success, result.Result);
            var production = result.SuccessCriteria.Single(c => c.CriterionId == Planner.ProductionChangedId);
            Assert.AreEqual(CriterionStatus.Fail, production.Status);
            Assert.AreEqual("No production file changed, so nothing was cleaned up.", production.Reason);
        }

        // Every other run's journal is as before: no manifest unless a criterion needs it.
        [TestMethod]
        public async Task FixBugRun_JournalsNoManifest()
        {
            // Arrange
            var runStore = new RunStore(_runsRoot);
            var contract = ScriptedRun.Contract(_workingDir, Ulid.New());

            // Act
            await ScriptedRun.Ant(new EditingGateway(edit: false), runStore, new ScriptedRun.CapturingDelegate(), ScriptedRun.Prompts(TaskKind.FixBug, featureTasksEnabled: true))
                .RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var journal = await runStore.ReadJournalAsync(contract.RunId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsFalse(journal.Any(e => e.Kind == RunStartTree.ManifestKind));
        }

        // The Planner's clean-up contract, graded by a passing stand-in for the test command.
        private ExecutionContract CleanUpContract()
        {
            var planned = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.Refactor)).Plan("Tidy the calculator", _workingDir, Ulid.New());
            return planned with
            {
                Environment = planned.Environment with { TestCommand = PassingCommand },
                SuccessCriteria = [.. planned.SuccessCriteria.Select(c => c.Check is ExitCodeCheck ? c with { Check = new ExitCodeCheck(PassingCommand, 0) } : c)],
                VerificationRules = [.. planned.VerificationRules.Select(r => r with { Check = new ExitCodeCheck(PassingCommand, 0) })],
                MaxSteps = 4,
            };
        }

        // Step 1 rewrites src/Calculator.cs (or only lists files); then a reply with no tool call.
        private sealed class EditingGateway(bool edit) : IModelGateway
        {
            public string FirstSystemPrompt { get; private set; }

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                if (string.Equals(request.CallerActorId, "gate1", StringComparison.Ordinal))
                {
                    return Task.FromResult(ToolUse("gate", "gate_verdict", new JsonObject { ["verdict"] = "proceed", ["reason"] = "fine" }));
                }

                FirstSystemPrompt ??= request.SystemPrompt[0].Text;
                return Task.FromResult(request.StepNumber switch
                {
                    1 when edit => ToolUse("c1", "edit_file", new JsonObject { ["path"] = "src/Calculator.cs", ["oldContent"] = StartCalculator, ["newContent"] = CleanCalculator }),
                    1 => ToolUse("c1", "list_files", new JsonObject { ["path"] = "." }),
                    _ => Prose(),
                });
            }

            private static ModelResponse Prose() => new(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content: [new TextBlock("The calculator is cleaned up.")],
                StopReason: StopReason.EndTurn,
                Usage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0.000000")),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);

            private static ModelResponse ToolUse(string id, string name, JsonObject input) => new(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content: [new ToolUseBlock(id, name, JsonSerializer.SerializeToElement(input))],
                StopReason: StopReason.ToolUse,
                Usage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0.000000")),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);
        }
    }
}
