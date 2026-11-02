using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#883 (ADR-0025 D2): on an "Add a feature" run a write the feature-test rules refuse goes
    // back to the agent as a tool error and the loop goes on; the refusal is journaled, so a
    // resume replays it, and counted on the proof. The fourth refusal stops the run. Every other
    // rule, and the same rules on a "Fix a bug" or flag-off run, stop the run exactly as before.
    // The checks pass from the start (a test command that exits 0), so only the refusals and the
    // mapping decide.
    [TestClass]
    public class FeatureRefusalTests
    {
        private const string ExistingTest = "tests/Feature.Tests/ExistingTests.cs";
        private const string ExistingContent = "namespace Feature.Tests;\n\npublic class ExistingTests { }\n";
        private const string NewTest = "tests/Feature.Tests/NewTests.cs";
        private const string HookContent = "class Setup { [AssemblyInitialize] public static void Init(TestContext context) { } }";

        private static string ExitZero => OperatingSystem.IsWindows() ? "cmd /c exit 0" : "true";

        private string _workingDir;
        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-ab883-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_workingDir, "src"));
            Directory.CreateDirectory(Path.Combine(_workingDir, "tests", "Feature.Tests"));
            File.WriteAllText(Path.Combine(_workingDir, "src", "Calculator.cs"), "public static class Calculator { }\n");
            File.WriteAllText(Path.Combine(_workingDir, ExistingTest), ExistingContent);
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-ab883-runs-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestMethod]
        public async Task EditingAnExistingTest_IsRefused_TheLoopGoesOn_AndTheRunConverges()
        {
            // Arrange
            var script = new[]
            {
                Replace(ExistingTest, "public class ExistingTests { }", "public class ExistingTests { int x; }"),
                AddNewTest(),
                MapNewTest(),
            };

            // Act
            var run = await RunAsync(script).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(OutcomeResult.Success, run.Result.Result, FeatureProofScenario.Describe(run.Result));
            var refused = run.Steps[0];
            Assert.AreEqual(ActionResultStatus.Error, refused.ActualResult.Status);
            StringAssert.StartsWith(refused.ActualResult.Error, "refused (frozen-test): ");
            Assert.AreEqual(VerificationStatus.Fail, refused.VerificationResult.Status);
            Assert.AreEqual("refused: frozen-test", refused.VerificationResult.Details);
            var feedback = run.Gateway.Requests[1].Messages[^1].Content.OfType<ToolResultBlock>().Single();
            Assert.IsTrue(feedback.IsError);
            Assert.AreEqual(
                "Not allowed: 'tests/Feature.Tests/ExistingTests.cs' is a test file that was there when the task started; existing tests cannot be changed, renamed or deleted. Add a new test file instead.",
                feedback.Output.GetProperty("error").GetString());
            Assert.AreEqual(ExistingContent, await File.ReadAllTextAsync(Path.Combine(_workingDir, ExistingTest)).ConfigureAwait(false), "the refused write changed nothing");
            Assert.IsTrue(File.Exists(Path.Combine(_workingDir, NewTest)));
            Assert.AreEqual(1, run.Proof.RefusedEdits);
        }

        [TestMethod]
        [DataRow("frozen-test", ExistingTest, "class Other { }", DisplayName = "an existing test file")]
        [DataRow("frozen-build-config", "src/.editorconfig", "root = true", DisplayName = "build configuration")]
        [DataRow("test-hook", "src/Setup.cs", HookContent, DisplayName = "test setup code outside the test roots")]
        [DataRow("non-csharp-source", "src/Calc.fs", "module M\n", DisplayName = "an F# source")]
        public async Task EachFeatureTestRule_IsRecoverable_OnAnAddOnlyRun(string rule, string path, string content)
        {
            // Arrange
            var script = new[] { Create(path, content), AddNewTest(), MapNewTest() };

            // Act
            var run = await RunAsync(script).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(OutcomeResult.Success, run.Result.Result, FeatureProofScenario.Describe(run.Result));
            Assert.AreEqual("refused: " + rule, run.Steps[0].VerificationResult.Details, run.Steps[0].ActualResult.Error);
            StringAssert.StartsWith(run.Steps[0].ActualResult.Error, $"refused ({rule}): ");
            StringAssert.StartsWith(ToolError(run.Gateway.Requests[1]), "Not allowed: ");
            Assert.AreEqual(1, run.Proof.RefusedEdits);
        }

        [TestMethod]
        public async Task TheFourthRefusal_StopsTheRun_WithThePlainReason()
        {
            // Arrange — four different refused writes, so no stall detector fires first.
            var script = new[]
            {
                Create(ExistingTest, "class Other { }"),
                Create("src/.editorconfig", "root = true"),
                Create("src/Calc.fs", "module M\n"),
                Create("src/Setup.cs", HookContent),
                AddNewTest(),
                MapNewTest(),
            };

            // Act
            var run = await RunAsync(script, expectProof: false).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(OutcomeResult.Failure, run.Result.Result);
            Assert.AreEqual(StopCondition.ContractViolated, run.Result.FailureHandling.StopCondition);
            Assert.AreEqual(4, run.Gateway.Requests.Count);
            Assert.AreEqual(4, run.Steps.Count);
            CollectionAssert.AreEqual(
                new[] { "refused: frozen-test", "refused: frozen-build-config", "refused: non-csharp-source" },
                run.Steps.Take(3).Select(s => s.VerificationResult.Details).ToArray());
            var stop = run.Steps[3];
            Assert.AreEqual(VerificationStatus.Fail, stop.VerificationResult.Status);
            Assert.AreEqual("contract violation: " + FeatureRefusals.CapRule, stop.VerificationResult.Details);
            StringAssert.StartsWith(stop.ActualResult.Error, "stopped after repeated attempts to change frozen files");
            StringAssert.Contains(stop.ActualResult.Error, "test-hook");
            Assert.AreEqual(stop.VerificationResult.Details, run.Result.FailureHandling.VerificationFailure.Details, "the run page reads the reason from here");
            Assert.IsFalse(File.Exists(Path.Combine(_workingDir, "src", "Setup.cs")));
            Assert.AreEqual(3, FeatureRefusals.MaxRefusals);
        }

        // The likeliest pattern: the agent retries the same refused write. The refusal cap, not the
        // stall detector, ends it, so the run fails with the plain reason.
        [TestMethod]
        public async Task RetryingOneRefusedWrite_StopsAtTheCap_NotAsAStall()
        {
            // Arrange
            var retry = Create(ExistingTest, "class Other { }");
            var script = new[] { retry, retry, retry, retry, AddNewTest(), MapNewTest() };

            // Act
            var run = await RunAsync(script, expectProof: false).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(OutcomeResult.Failure, run.Result.Result);
            Assert.AreEqual(StopCondition.ContractViolated, run.Result.FailureHandling.StopCondition);
            Assert.AreEqual(4, run.Steps.Count);
            Assert.IsTrue(run.Steps.Take(3).All(s => s.VerificationResult.Details == "refused: frozen-test"));
            Assert.AreEqual("contract violation: " + FeatureRefusals.CapRule, run.Result.FailureHandling.VerificationFailure.Details);
            StringAssert.StartsWith(run.Steps[3].ActualResult.Error, "stopped after repeated attempts to change frozen files (frozen-test): ");
        }

        [TestMethod]
        public async Task ABoundViolation_OnAnAddOnlyRun_StillStopsTheRun()
        {
            // Arrange
            var script = new[] { Create("docs/notes.md", "x"), AddNewTest(), MapNewTest() };

            // Act
            var run = await RunAsync(script, expectProof: false).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(OutcomeResult.Failure, run.Result.Result);
            Assert.AreEqual(StopCondition.ContractViolated, run.Result.FailureHandling.StopCondition);
            Assert.AreEqual(1, run.Gateway.Requests.Count);
            Assert.AreEqual("contract violation: bound-path-glob", run.Steps.Single().VerificationResult.Details);
        }

        // Golden: the ledger entry and the stop are what they were before AB#883.
        [TestMethod]
        [DataRow(TaskKind.FixBug, true, DisplayName = "Fix a bug")]
        [DataRow(TaskKind.AddFeature, false, DisplayName = "Add a feature, flag off")]
        public async Task AFrozenTestWrite_OnAFixBugOrFlagOffRun_StopsExactlyAsBefore(TaskKind kind, bool enabled)
        {
            // Arrange
            var script = new[]
            {
                Replace(ExistingTest, "public class ExistingTests { }", "public class ExistingTests { int x; }"),
                AddNewTest(),
            };

            // Act
            var run = await RunAsync(script, kind, enabled, expectProof: false).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(OutcomeResult.Failure, run.Result.Result);
            Assert.AreEqual(StopCondition.ContractViolated, run.Result.FailureHandling.StopCondition);
            Assert.AreEqual(1, run.Gateway.Requests.Count);
            var entry = run.Steps.Single();
            Assert.AreEqual(ActionResultStatus.Error, entry.ActualResult.Status);
            Assert.AreEqual("{}", entry.ActualResult.Output.GetRawText());
            Assert.AreEqual(
                "'tests/Feature.Tests/ExistingTests.cs' is a test file that was there when the task started; existing tests cannot be changed, renamed or deleted. Add a new test file instead.",
                entry.ActualResult.Error);
            Assert.AreEqual(0, entry.ActualResult.DurationMs);
            Assert.AreEqual(VerificationStatus.Fail, entry.VerificationResult.Status);
            Assert.AreEqual("contract violation: frozen-test", entry.VerificationResult.Details);
            Assert.AreEqual(0, entry.VerificationResult.CriteriaResults.Count);
            Assert.AreEqual(ExistingContent, await File.ReadAllTextAsync(Path.Combine(_workingDir, ExistingTest)).ConfigureAwait(false));
        }

        [TestMethod]
        public async Task AResumeAfterARefusal_ReplaysIt_WithoutDispatchingOrAppendingAgain()
        {
            // Arrange
            var script = new[]
            {
                Create(ExistingTest, "class Other { }"),
                AddNewTest(),
                MapNewTest(),
            };
            var first = await RunAsync(script).ConfigureAwait(false);
            var ledgerBefore = (await first.Store.ReadLedgerAsync(first.Contract.RunId, CancellationToken.None).ConfigureAwait(false)).Count;
            var journalBefore = (await first.Store.ReadJournalAsync(first.Contract.RunId, CancellationToken.None).ConfigureAwait(false)).Count;

            // Act
            var resumed = await RunAsync(script, store: first.Store, contract: first.Contract).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(2, first.Dispatcher.Dispatches, "the refused write and the new test file (map_tests is not dispatched)");
            Assert.AreEqual(0, resumed.Dispatcher.Dispatches, "the resume dispatched nothing");
            Assert.AreEqual(ledgerBefore, (await first.Store.ReadLedgerAsync(first.Contract.RunId, CancellationToken.None).ConfigureAwait(false)).Count);
            Assert.AreEqual(journalBefore, (await first.Store.ReadJournalAsync(first.Contract.RunId, CancellationToken.None).ConfigureAwait(false)).Count);
            Assert.AreEqual(OutcomeResult.Success, resumed.Result.Result, FeatureProofScenario.Describe(resumed.Result));
            Assert.AreEqual("refused: frozen-test", resumed.Steps[0].VerificationResult.Details);
            Assert.AreEqual(1, resumed.Proof.RefusedEdits);
        }

        [TestMethod]
        public async Task AHostKilledAfterARefusal_ResumesPastIt_WithoutDispatchingItAgain()
        {
            // Arrange — the host dies asking for step 2, after the refusal was journaled and ledgered.
            var script = new[]
            {
                Create(ExistingTest, "class Other { }"),
                AddNewTest(),
                MapNewTest(),
            };
            var contract = Contract();
            var store = TestBase.SignedRunStores.Create(_runsRoot);
            await Assert.ThrowsExactlyAsync<IOException>(() => RunAsync(script, store: store, contract: contract, beforeStep: step =>
            {
                if (step == 2)
                {
                    throw new IOException("host killed");
                }
            })).ConfigureAwait(false);

            // Act
            var resumed = await RunAsync(script, store: store, contract: contract).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, resumed.Dispatcher.Dispatches, "only the new test file was dispatched on the resume");
            Assert.AreEqual(OutcomeResult.Success, resumed.Result.Result, FeatureProofScenario.Describe(resumed.Result));
            Assert.AreEqual(1, resumed.Steps.Count(s => s.StepNumber == 1), "the refusal was not appended again");
            Assert.AreEqual("refused: frozen-test", resumed.Steps.Single(s => s.StepNumber == 1).VerificationResult.Details);
            Assert.AreEqual(1, resumed.Proof.RefusedEdits);
        }

        [TestMethod]
        public async Task TheProof_CountsTheRefusals_AndRefusalsAloneDoNotFailIt()
        {
            // Arrange
            var script = new[]
            {
                Create(ExistingTest, "class Other { }"),
                Create("src/Calc.fs", "module M\n"),
                AddNewTest(),
                MapNewTest(),
            };

            // Act
            var run = await RunAsync(script).ConfigureAwait(false);
            var served = JsonSerializer.Serialize(run.Proof, AQueenJson.Options);

            // Assert
            Assert.AreEqual(OutcomeResult.Success, run.Result.Result, FeatureProofScenario.Describe(run.Result));
            Assert.AreEqual(2, run.Proof.RefusedEdits);
            StringAssert.Contains(served, "\"refusedEdits\":2");
            Assert.IsTrue(run.Proof.FrozenFiles.Unchanged, run.Proof.FrozenFiles.Reason);
            Assert.AreEqual(CriterionStatus.Pass, run.Result.SuccessCriteria.Single(c => c.CriterionId == run.FreezeId).Status, "a refused write is not a frozen-file change");
        }

        [TestMethod]
        public async Task AFrozenFileChangedOutsideTheWriteTools_StillFailsTheRun()
        {
            // Arrange — between the refusal and the next step the file changes on disk, as test
            // code run_tests ran could change it.
            var script = new[]
            {
                Create(ExistingTest, "class Other { }"),
                AddNewTest(),
                MapNewTest(),
            };

            // Act
            var run = await RunAsync(script, beforeStep: step =>
            {
                if (step == 2)
                {
                    File.WriteAllText(Path.Combine(_workingDir, ExistingTest), "class Other { }");
                }
            }, expectProof: false).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("refused: frozen-test", run.Steps[0].VerificationResult.Details);
            Assert.AreNotEqual(OutcomeResult.Success, run.Result.Result, FeatureProofScenario.Describe(run.Result));
            var freeze = run.Result.SuccessCriteria.Single(c => c.CriterionId == run.FreezeId);
            Assert.AreEqual(CriterionStatus.Fail, freeze.Status);
            StringAssert.Contains(freeze.Reason, "tests/Feature.Tests/ExistingTests.cs");
        }

        private sealed record Run(
            AntRunResult Result,
            ScriptedGateway Gateway,
            CountingDispatcher Dispatcher,
            RunStore Store,
            ExecutionContract Contract,
            IReadOnlyList<ExecutionLedgerEntry> Steps,
            FeatureProofRecord Proof,
            string FreezeId);

        private async Task<Run> RunAsync(
            ModelResponse[] script,
            TaskKind kind = TaskKind.AddFeature,
            bool enabled = true,
            RunStore store = null,
            ExecutionContract contract = null,
            Action<int> beforeStep = null,
            bool expectProof = true)
        {
            contract ??= Contract();
            store ??= TestBase.SignedRunStores.Create(_runsRoot);
            var gateway = new ScriptedGateway(script, beforeStep);
            var policy = FeatureTestEditPolicyTests.Policy(kind, enabled);
            var dispatcher = new CountingDispatcher(FeatureTestEditPolicyTests.Dispatcher(policy));
            var ant = new IdeAnt(
                gateway,
                dispatcher,
                store,
                TimeProvider.System,
                new AllowAllApprovalGate(),
                new ApprovalOptions(),
                new Business.Run.StubRunInputAwaiter(),
                TimeSpan.FromMinutes(1),
                processLauncher: ProcessLauncher.Shared,
                testEditPolicy: policy,
                featureProof: new FeatureProof(policy, store, ProcessLauncher.Shared));

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);
            var ledger = await store.ReadLedgerAsync(contract.RunId, CancellationToken.None).ConfigureAwait(false);
            var proof = await store.ReadFeatureProofAsync(contract.RunId, CancellationToken.None).ConfigureAwait(false);
            if (expectProof)
            {
                Assert.IsNotNull(proof, FeatureProofScenario.Describe(result));
            }

            var freezeId = contract.SuccessCriteria.Single(c => c.Check is ExistingFilesUnchangedCheck).Id;
            return new Run(result, gateway, dispatcher, store, contract, ControlPlaneLedger.ExecutionSteps(ledger), proof, freezeId);
        }

        private ExecutionContract Contract()
        {
            var built = IdeAntPromptGoldenTests.ScriptedRun.AddOnlyTestsContract(_workingDir, Ulid.New());
            return built with
            {
                Environment = built.Environment with { TestCommand = ExitZero },
                SuccessCriteria =
                [
                    .. built.SuccessCriteria.Where(c => c.Check is ExistingFilesUnchangedCheck),
                    new SuccessCriterion("c1", "the feature", new ExitCodeCheck(ExitZero, 0)),
                ],
                MaxSteps = 10,
            };
        }

        private static ModelResponse Create(string path, string content)
            => FeatureProofScenario.Tool("create_file", new JsonObject { ["path"] = path, ["content"] = content });

        private static ModelResponse Replace(string path, string oldString, string newString)
            => FeatureProofScenario.Tool("replace_in_file", new JsonObject { ["path"] = path, ["oldString"] = oldString, ["newString"] = newString });

        private static ModelResponse AddNewTest()
            => Create(NewTest, "namespace Feature.Tests;\n\npublic class NewTests\n{\n    public void Adds() { }\n}\n");

        private static ModelResponse MapNewTest() => FeatureProofScenario.MapTests(("c1", "Feature.Tests.NewTests.Adds"));

        private static string ToolError(ModelRequest request)
            => request.Messages[^1].Content.OfType<ToolResultBlock>().Single().Output.GetProperty("error").GetString();

        internal sealed class ScriptedGateway(ModelResponse[] script, Action<int> beforeStep) : IModelGateway
        {
            public List<ModelRequest> Requests { get; } = [];

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                if (string.Equals(request.CallerActorId, "gate1", StringComparison.Ordinal))
                {
                    return Task.FromResult(FeatureProofScenario.Tool("gate_verdict", new JsonObject { ["verdict"] = "proceed", ["reason"] = "fine" }));
                }

                Requests.Add(request with { Messages = [.. request.Messages] });
                beforeStep?.Invoke(request.StepNumber);
                return Task.FromResult(request.StepNumber <= script.Length ? script[request.StepNumber - 1] : FeatureProofScenario.Prose());
            }
        }

        internal sealed class CountingDispatcher(IActionDispatcher inner) : IActionDispatcher
        {
            public int Dispatches { get; private set; }

            public Task<ActionResult> DispatchAsync(AgentAction action, ExecutionContract contract, CancellationToken ct)
            {
                Dispatches++;
                return inner.DispatchAsync(action, contract, ct);
            }

            public Task<ActionResult> DispatchAsync(AgentAction action, ExecutionContract contract, TestEditSnapshot testEdits, CancellationToken ct)
            {
                Dispatches++;
                return inner.DispatchAsync(action, contract, testEdits, ct);
            }
        }
    }
}
