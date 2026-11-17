using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Repair;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.Mocks;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#914 (ADR-0025 FB5): FB2 (FeatureFb2Tests) on the same repo with one unrelated red test,
    // LegacyTests.Cents_RoundsHalfAwayFromZero, red at the start. Same scripted Ant, real dotnet:
    // the run is Accepted, the red test is recorded on the feature.proof event, it still ran and
    // still fails, and the agent was told it is not part of the task.
    [TestClass]
    public class FeatureFb5Tests
    {
        internal const string RedTest = "SampleProject.Tests.LegacyTests.Cents_RoundsHalfAwayFromZero";

        internal const string StartRounding =
            "namespace SampleProject;\n\npublic static class Rounding\n{\n"
            + "    public static decimal Cents(decimal amount) => decimal.Round(amount, 2);\n}\n";

        internal const string LegacyTests =
            "namespace SampleProject.Tests;\n\npublic class LegacyTests\n{\n"
            + "    [Fact]\n    public void Cents_RoundsHalfAwayFromZero() => Assert.Equal(1.01m, Rounding.Cents(1.005m));\n}\n";

        private const string StartInvoice =
            "namespace SampleProject;\n\npublic static class Invoice\n{\n"
            + "    public const decimal TaxRate = 0.20m;\n\n"
            + "    public static decimal Total(decimal subtotal) => decimal.Round(subtotal * (1 + TaxRate), 2);\n}\n";

        private const string StartInvoiceTests =
            "namespace SampleProject.Tests;\n\npublic class InvoiceTests\n{\n"
            + "    [Fact]\n    public void Total_AddsTax() => Assert.Equal(120.00m, Invoice.Total(100m));\n}\n";

        private static string _root;
        private static string _workingDir;
        private static ExecutionContract _contract;
        private static RunStore _runStore;
        private static AntRunResult _result;
        private static FeatureProofRecord _proof;
        private static OutcomeResult _finalResult;
        private static DiffSnapshot _diff;
        private static (EvidenceBundle Bundle, bool Present) _evidence;
        private static RubricEvidence _rubric;
        private static string _firstObservation;

        [ClassInitialize]
        public static async Task Run(TestContext context)
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab914-fb5-{Guid.NewGuid():N}");
            _workingDir = SampleProjectCopy.Create(_root);
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Calculator.cs"), FeatureProofScenario.StartCalculator).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Invoice.cs"), StartInvoice).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Rounding.cs"), StartRounding).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "InvoiceTests.cs"), StartInvoiceTests).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "LegacyTests.cs"), LegacyTests).ConfigureAwait(false);

            _runStore = SignedRunStores.Create(Path.Combine(_root, "runs"));
            var policy = FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature);
            var launcher = new FeatureProofScenario.CountingLauncher();

            var drafter = new FakeModelGateway(_ => ContractCompilerTests.CompileResponse(FeatureFb2Tests.Draft()));
            var compiled = await LiveCompiler(drafter, FeatureTestEditPolicyTests.PlannerWith(policy), launcher)
                .CompileAsync(Ulid.New(), FeatureFb2Tests.Goal, _workingDir, null, replayOnly: false, CancellationToken.None)
                .ConfigureAwait(false);
            _contract = compiled with { MaxSteps = 10 };

            var script = new Func<string, ModelResponse>[]
            {
                _ => FeatureProofScenario.Tool("read_file", new JsonObject { ["path"] = "src/Invoice.cs" }),
                _ => FeatureProofScenario.Tool("replace_in_file", new JsonObject
                {
                    ["path"] = "src/Invoice.cs",
                    ["oldString"] = "    public static decimal Total(decimal subtotal) => decimal.Round(subtotal * (1 + TaxRate), 2);",
                    ["newString"] = "    public static decimal Total(decimal subtotal, string? code = null)\n    {\n"
                        + "        var off = code switch\n        {\n"
                        + "            null => 0m,\n            \"SAVE10\" => 0.10m,\n            \"SAVE25\" => 0.25m,\n"
                        + "            _ => throw new ArgumentException($\"Unknown discount code '{code}'.\", nameof(code)),\n        };\n"
                        + "        return decimal.Round(subtotal * (1 - off) * (1 + TaxRate), 2);\n    }",
                }),
                prompt =>
                {
                    var (ns, type) = FeatureFb2Tests.TestClassFrom(prompt);
                    return FeatureProofScenario.Tool("create_file", new JsonObject
                    {
                        ["path"] = "tests/" + type + ".cs",
                        ["content"] = "namespace " + ns + ";\n\npublic class " + type + "\n{\n"
                            + "    [Fact]\n    public void Save10_TakesTenPercentOffBeforeTax() => Assert.Equal(108.00m, Invoice.Total(100m, \"SAVE10\"));\n\n"
                            + "    [Fact]\n    public void Save25_TakesTwentyFivePercentOffBeforeTax() => Assert.Equal(90.00m, Invoice.Total(100m, \"SAVE25\"));\n\n"
                            + "    [Fact]\n    public void AnUnknownCode_IsRejected() => Assert.Throws<ArgumentException>(() => Invoice.Total(100m, \"BOGUS\"));\n}\n",
                    });
                },
                _ => FeatureProofScenario.Tool("run_tests", new JsonObject()),
                prompt =>
                {
                    var (ns, type) = FeatureFb2Tests.TestClassFrom(prompt);
                    var full = ns + "." + type + ".";
                    return FeatureProofScenario.MapTests(
                        ("c-discount", full + "Save10_TakesTenPercentOffBeforeTax"),
                        ("c-discount", full + "Save25_TakesTwentyFivePercentOffBeforeTax"),
                        ("c-unknown", full + "AnUnknownCode_IsRejected"));
                },
            };

            var gateway = new RecordingScriptedAnt(script);
            var ant = new IdeAnt(
                gateway,
                FeatureTestEditPolicyTests.Dispatcher(policy),
                _runStore,
                TimeProvider.System,
                new AllowAllApprovalGate(),
                new ApprovalOptions(),
                new Business.Run.StubRunInputAwaiter(),
                TimeSpan.FromMinutes(5),
                processLauncher: launcher,
                promptTemplates: new AntPromptTemplateResolver(FixedTaskKind.AddFeature, Options.Create(new FeatureTasksOptions { Enabled = true })),
                testEditPolicy: policy,
                featureProof: new FeatureProof(policy, _runStore, launcher));

            _result = await ant.RunAsync(_contract, null, CancellationToken.None).ConfigureAwait(false);
            _proof = await _runStore.ReadFeatureProofAsync(_contract.RunId, CancellationToken.None).ConfigureAwait(false);
            _firstObservation = gateway.FirstObservation;

            (_finalResult, _) = Queen.ApplyReferenceTestPatching(_result.Result, _result.FailureHandling, _result.SuccessCriteria, _result.Ledger);
            _diff = new LedgerDiffSnapshotter().Compute(_contract.RunId, _result.Ledger);
            _evidence = Queen.BuildEvidenceBundle(_contract.RunId, _contract, _diff, _result.Ledger, DateTimeOffset.UtcNow);
            _rubric = RubricEvidence.Capture(_contract, _result.Ledger);
        }

        [ClassCleanup]
        public static void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestMethod]
        public void TheAntBuiltIt_AndTheOldTestsHold_WithTheRedTestKeptRed()
        {
            // Assert
            Assert.AreEqual(OutcomeResult.Success, _result.Result, FeatureProofScenario.Describe(_result));
            Assert.IsNotNull(_proof, FeatureProofScenario.Describe(_result));
            Assert.IsTrue(_proof.OldSuite.Held, _proof.OldSuite.Reason);
            Assert.AreEqual(5, _proof.OldSuite.Ran, "the red test still ran without the new file");
            Assert.AreEqual(4, _proof.OldSuite.Passed, "every old test but the red one passed");
            Assert.AreEqual(CriterionStatus.Pass, _result.SuccessCriteria.Single(c => c.CriterionId == "tests-pass").Status, FeatureProofScenario.Describe(_result));
        }

        [TestMethod]
        public void TheRedTest_IsRecordedOnTheProof_StillRunAndStillRed()
        {
            // Assert
            Assert.IsNotNull(_proof?.BaselineRed, FeatureProofScenario.Describe(_result));
            Assert.AreEqual(new BaselineRedTest(RedTest, BaselineRedEnd.StillRed), _proof.BaselineRed.Single());
        }

        [TestMethod]
        public async Task TheRedTest_IsNotFixed_AndItsFilesAreAsTheyWere()
        {
            // Act
            var tests = await File.ReadAllTextAsync(Path.Combine(_workingDir, "tests", "LegacyTests.cs")).ConfigureAwait(false);
            var rounding = await File.ReadAllTextAsync(Path.Combine(_workingDir, "src", "Rounding.cs")).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(LegacyTests, tests);
            Assert.AreEqual(StartRounding, rounding);
            Assert.IsFalse(_diff.Entries.Any(e => e.Path is "tests/LegacyTests.cs" or "src/Rounding.cs"), "the run did not touch the red test or its code");
        }

        [TestMethod]
        public void TheAgent_IsToldTheRedTestIsNotPartOfTheTask()
        {
            // Assert
            StringAssert.Contains(_firstObservation, "These tests already failed before your change and are not part of this task: " + RedTest + ".");
            StringAssert.Contains(_firstObservation, "Leave them as they are");
        }

        [TestMethod]
        public async Task JudgedAboveTheBar_FB5IsAccepted()
        {
            // Act
            var review = await new Critic(new JudgedCriteriaCriticTests.RecordingJudge(JudgedCriteriaCriticTests.Judge(0.95, ("c-readable", 0.9)))).ReviewAsync(
                _contract, _result.Ledger, _finalResult, _result.SuccessCriteria, _diff,
                new AcceptanceInputs(_evidence.Bundle, _evidence.Present, 1, 4), null, null, _rubric, CancellationToken.None).ConfigureAwait(false);
            var sealedDecision = await _runStore.WriteAcceptanceAsync(review.Decision, _contract.RunId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(OutcomeResult.Success, _finalResult, FeatureProofScenario.Describe(_result));
            Assert.IsTrue(_proof.Tests.All(t => t.Red == RedResult.Assertion && t.Green == GreenResult.Passed), FeatureProofScenario.Describe(_result));
            Assert.AreEqual(AcceptanceVerdict.Accepted, sealedDecision.Verdict, review.Notes);
        }

        private static ContractCompilerLive LiveCompiler(IModelGateway drafter, Planner planner, IProcessLauncher launcher)
            => new(
                drafter,
                planner,
                _runStore,
                new FileContentStore(Path.Combine(_root, "content")),
                new Business.Run.StubRunInputAwaiter(),
                new RunPhaseRecorder(_runStore, TimeProvider.System, NullLogger<RunPhaseRecorder>.Instance),
                new CompilerLiveTests.RecordingRefusalNotifier(),
                new JournaledRunStartBaseline(_runStore, launcher, new DotnetKnownTestsLister(null, NullLogger<DotnetKnownTestsLister>.Instance, launcher), TimeSpan.FromMinutes(5)),
                () => FixedTaskKind.AddFeature,
                Options.Create(new FeatureTasksOptions { Enabled = true }),
                Options.Create(new ContractCompilerOptions { Mode = ContractCompilerMode.Live }),
                NullLogger<ContractCompiler>.Instance,
                NullLogger<ContractCompilerLive>.Instance);

        // The Ant's turns by step, each read against the system prompt it was sent; Gate-1 always
        // proceeds. FirstObservation: the first user message of the first step.
        private sealed class RecordingScriptedAnt(Func<string, ModelResponse>[] script) : IModelGateway
        {
            public string FirstObservation { get; private set; }

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                if (string.Equals(request.CallerActorId, "gate1", StringComparison.Ordinal))
                {
                    return Task.FromResult(FeatureProofScenario.Tool("gate_verdict", new JsonObject { ["verdict"] = "proceed", ["reason"] = "on track" }));
                }

                FirstObservation ??= string.Concat(request.Messages[0].Content.OfType<TextBlock>().Select(b => b.Text));
                var prompt = string.Concat(request.SystemPrompt.Select(p => p.Text));
                return Task.FromResult(request.StepNumber <= script.Length ? script[request.StepNumber - 1](prompt) : FeatureProofScenario.Prose());
            }
        }
    }
}
