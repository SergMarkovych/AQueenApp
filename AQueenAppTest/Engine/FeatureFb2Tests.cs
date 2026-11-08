using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
    // AB#876 (ADR-0025 D8, FB2): "Add discount codes" on an invoice-calc-shaped copy of the
    // SampleProject fixture (green at the start, with tests/), kind add-feature, flag on, a
    // contract of two machine criteria and one prose criterion compiled by the Live compiler from
    // a scripted draft on the real run-start baseline (AB#904). A scripted Ant (no paid
    // model) reads the code, changes Invoice.Total, adds a test file with three tests, runs the
    // tests, maps them and stops; real dotnet grades it. The verdict is the Queen's path from the
    // Ant onward: reference-test patching, the diff, the evidence bundle, the Critic with a
    // scripted judge, and the signed acceptance record.
    [TestClass]
    public class FeatureFb2Tests
    {
        internal const string Goal = "Add discount codes: Invoice.Total(subtotal, code) applies a percentage off before tax; SAVE10 = 10%, SAVE25 = 25%; unknown codes are rejected";

        internal const string Filter = "dotnet test --filter \"FullyQualifiedName~SampleProject.Tests.DiscountTests\"";

        private static readonly Regex CheckedByFilter = new("checked by: dotnet test --filter \"FullyQualifiedName~(?<name>[\\w.]+)\"", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);

        private const string ProseDescription = "The discount rules read clearly to the shop owner who maintains the invoice code";

        private const string StartInvoice =
            "namespace SampleProject;\n\npublic static class Invoice\n{\n"
            + "    public const decimal TaxRate = 0.20m;\n\n"
            + "    public static decimal Total(decimal subtotal) => decimal.Round(subtotal * (1 + TaxRate), 2);\n}\n";

        private const string StartInvoiceTests =
            "namespace SampleProject.Tests;\n\npublic class InvoiceTests\n{\n"
            + "    [Fact]\n    public void Total_AddsTax() => Assert.Equal(120.00m, Invoice.Total(100m));\n}\n";

        private static string _root;
        private static ExecutionContract _contract;
        private static RunStore _runStore;
        private static AntRunResult _result;
        private static FeatureProofRecord _proof;
        private static OutcomeResult _finalResult;
        private static DiffSnapshot _diff;
        private static (EvidenceBundle Bundle, bool Present) _evidence;
        private static RubricEvidence _rubric;
        private static FakeModelGateway _drafter;

        [ClassInitialize]
        public static async Task Run(TestContext context)
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab876-fb2-{Guid.NewGuid():N}");
            var workingDir = SampleProjectCopy.Create(_root);
            await File.WriteAllTextAsync(Path.Combine(workingDir, "src", "Calculator.cs"), FeatureProofScenario.StartCalculator).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(workingDir, "src", "Invoice.cs"), StartInvoice).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(workingDir, "tests", "InvoiceTests.cs"), StartInvoiceTests).ConfigureAwait(false);

            _runStore = AQueen.Tests.TestBase.SignedRunStores.Create(Path.Combine(_root, "runs"));
            var policy = FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature);
            var launcher = new FeatureProofScenario.CountingLauncher();

            // AB#904: the contract comes from the Live compile on the run's own run-start baseline
            // (real dotnet), with the model's draft scripted.
            _drafter = new FakeModelGateway(_ => ContractCompilerTests.CompileResponse(Draft()));
            var compiled = await LiveCompiler(_drafter, FeatureTestEditPolicyTests.PlannerWith(policy), launcher)
                .CompileAsync(Ulid.New(), Goal, workingDir, null, replayOnly: false, CancellationToken.None)
                .ConfigureAwait(false);
            _contract = compiled with { MaxSteps = 10 };

            // AB#909: the scripted agent names its test class from the filter the prompt shows it.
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
                    var (ns, type) = TestClassFrom(prompt);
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
                    var (ns, type) = TestClassFrom(prompt);
                    var full = ns + "." + type + ".";
                    return FeatureProofScenario.MapTests(
                        ("c-discount", full + "Save10_TakesTenPercentOffBeforeTax"),
                        ("c-discount", full + "Save25_TakesTwentyFivePercentOffBeforeTax"),
                        ("c-unknown", full + "AnUnknownCode_IsRejected"));
                },
            };

            var ant = new IdeAnt(
                new ScriptedAnt(script),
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

            // The Queen's path from the Ant to the Critic.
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

        // AB#904: a feature goal on a green repo compiles to new-test checks, with no question asked.
        [TestMethod]
        public async Task TheContract_IsTheLiveCompile_OfTheFB2Goal()
        {
            // Act
            var ledger = await _runStore.ReadLedgerAsync(_contract.RunId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, _drafter.CallCount, "the first draft compiled");
            var compileEvents = ledger.Where(e => ControlPlaneLedger.IsControlPlane(e) && e.ActorId == ControlPlaneLedger.CompilerActorId).Select(e => e.ObservedState.SchemaRef).ToList();
            CollectionAssert.AreEqual(new[] { ControlPlaneLedger.ContractCompiled }, compileEvents, "compiled at once, with no clarify round");
            Assert.AreEqual(new ExitCodeCheck(Filter, 0), _contract.SuccessCriteria.Single(c => c.Id == "c-discount").Check);
            Assert.AreEqual(new ExitCodeCheck("dotnet test", 0) { RequireBaselineTests = true }, _contract.SuccessCriteria.Single(c => c.Id == "tests-pass").Check);
            Assert.IsTrue(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature).AllowsNewTests(_contract), "the compiled contract is add-only");
        }

        [TestMethod]
        public void TheAntBuiltIt_AddOnly_AndTheOldTestsStillPass()
        {
            Assert.AreEqual(OutcomeResult.Success, _result.Result, FeatureProofScenario.Describe(_result));
            Assert.IsNotNull(_proof, FeatureProofScenario.Describe(_result));
            Assert.AreEqual(3, _proof.Tests.Count);
            Assert.IsTrue(_proof.FrozenFiles.Unchanged, _proof.FrozenFiles.Reason);
            Assert.IsTrue(_proof.OldSuite.Held, _proof.OldSuite.Reason);
            Assert.AreEqual(4, _proof.OldSuite.Passed, "the three CalculatorTests and InvoiceTests ran without the new file and passed");
            Assert.IsTrue(_proof.Tests.All(t => t.Green == GreenResult.Passed), FeatureProofScenario.Describe(_result));
            Assert.IsTrue(_diff.Entries.Any(e => e.Path == "tests/DiscountTests.cs"), "the new test file was added");
        }

        [TestMethod]
        public void TheProseCriterion_IsJudged_NotFailed()
        {
            var prose = _result.SuccessCriteria.Single(c => c.CriterionId == "c-readable");
            Assert.AreEqual(CriterionStatus.Judged, prose.Status, FeatureProofScenario.Describe(_result));
        }

        // FB2's acceptance: Total(subtotal, code) is a new signature, so its tests do not compile on the
        // run-start code; the red half runs on the shim (AB#890), which keeps the run-start body.
        [TestMethod]
        public async Task JudgedAboveTheBar_FB2IsAccepted_ProvenRedThenGreen()
        {
            // Act
            var review = await ReviewAsync(JudgedCriteriaCriticTests.Judge(0.95, ("c-readable", 0.9))).ConfigureAwait(false);
            var sealedDecision = await _runStore.WriteAcceptanceAsync(review.Decision, _contract.RunId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(OutcomeResult.Success, _finalResult, FeatureProofScenario.Describe(_result));
            Assert.IsTrue(_proof.Tests.All(t => t.Red == RedResult.Assertion && t.Green == GreenResult.Passed), FeatureProofScenario.Describe(_result));
            Assert.IsTrue(_proof.Tests.All(t => t.Method == ProofMethod.Shim), "the new signature does not compile on the run-start code");
            Assert.AreEqual(AcceptanceVerdict.Accepted, sealedDecision.Verdict, review.Notes);
            Assert.AreEqual(0.9, sealedDecision.GateL2.Criteria.Single().Score);
            var verified = await _runStore.ReadVerifiedAcceptanceAsync(_contract.RunId, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(0.9, verified?.GateL2?.Criteria?.Single().Score, "the judged score is on the signed acceptance record");
            StringAssert.Contains(review.Notes, "Judged, not machine-proven: " + ProseDescription + " 0.90");
        }

        [TestMethod]
        public async Task JudgedBelowTheBar_FB2IsRejected_WithThePlainReason()
        {
            // Act
            var review = await ReviewAsync(JudgedCriteriaCriticTests.Judge(0.95, ("c-readable", 0.3))).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(AcceptanceVerdict.Rejected, review.Decision.Verdict);
            Assert.AreEqual(GateL2Status.Fail, review.Decision.GateL2.Status);
            StringAssert.StartsWith(review.Notes, "judged not met: " + ProseDescription + ".");
        }

        // Resume: the run's own Critic journals the judge's answer on the signed journal the Ant
        // wrote; a second review of the same run replays it and calls no model.
        [TestMethod]
        public async Task AResumedReview_ReplaysTheJudgeScores_WithoutAModelCall()
        {
            // Arrange
            var first = new JudgedCriteriaCriticTests.RecordingJudge(JudgedCriteriaCriticTests.Judge(0.95, ("c-readable", 0.3)));
            var resumed = new JudgedCriteriaCriticTests.RecordingJudge(JudgedCriteriaCriticTests.Judge(0.95, ("c-readable", 1.0)));

            // Act
            var original = await ReviewAsync(first, _runStore).ConfigureAwait(false);
            var replayed = await ReviewAsync(resumed, _runStore).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, first.Requests.Count);
            Assert.AreEqual(0, resumed.Requests.Count);
            Assert.AreEqual(0.3, replayed.Decision.GateL2.Criteria.Single().Score);
            Assert.AreEqual(original.Notes, replayed.Notes);
        }

        internal static JsonObject Draft() => new()
        {
            ["goal"] = Goal,
            ["successCriteria"] = new JsonArray
            {
                ContractCompilerTests.Criterion("c-discount", "SAVE10 takes 10% and SAVE25 takes 25% off the subtotal before tax", ContractCompilerTests.ExitCodeCheck(Filter, 0)),
                ContractCompilerTests.Criterion("c-unknown", "an unknown discount code is rejected", ContractCompilerTests.ExitCodeCheck(Filter, 0)),
                new JsonObject { ["id"] = "c-readable", ["description"] = ProseDescription, ["proseOnly"] = true },
            },
        };

        private static ContractCompilerLive LiveCompiler(IModelGateway drafter, Planner planner, IProcessLauncher launcher)
        {
            var options = Options.Create(new ContractCompilerOptions { Mode = ContractCompilerMode.Live });
            return new ContractCompilerLive(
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
                options,
                NullLogger<ContractCompiler>.Instance,
                NullLogger<ContractCompilerLive>.Instance);
        }

        private static Task<CriticReview> ReviewAsync(ModelResponse judge)
            => ReviewAsync(new JudgedCriteriaCriticTests.RecordingJudge(judge), null);

        private static Task<CriticReview> ReviewAsync(JudgedCriteriaCriticTests.RecordingJudge judge, RunStore runStore)
        {
            var critic = runStore is null ? new Critic(judge) : new Critic(judge, Options.Create(new AcceptancePolicy()), runStore);
            return critic.ReviewAsync(
                _contract, _result.Ledger, _finalResult, _result.SuccessCriteria, _diff,
                new AcceptanceInputs(_evidence.Bundle, _evidence.Present, 1, 4), null, null, _rubric, CancellationToken.None);
        }

        // The test class an agent reading the prompt would write: the one the first "checked by:"
        // filter names, or, with no filter shown, a name guessed from the goal.
        internal static (string Namespace, string Type) TestClassFrom(string prompt)
        {
            var shown = CheckedByFilter.Match(prompt);
            var name = shown.Success ? shown.Groups["name"].Value : "SampleProject.Tests.DiscountCodeTests";
            var dot = name.LastIndexOf('.');
            return (name[..dot], name[(dot + 1)..]);
        }

        // The Ant's turns by step, each read against the system prompt it was sent; Gate-1 always proceeds.
        private sealed class ScriptedAnt(Func<string, ModelResponse>[] script) : AQueen.App.Engine.ModelGateway.IModelGateway
        {
            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                if (string.Equals(request.CallerActorId, "gate1", StringComparison.Ordinal))
                {
                    return Task.FromResult(FeatureProofScenario.Tool("gate_verdict", new JsonObject { ["verdict"] = "proceed", ["reason"] = "on track" }));
                }

                var prompt = string.Concat(request.SystemPrompt.Select(p => p.Text));
                return Task.FromResult(request.StepNumber <= script.Length ? script[request.StepNumber - 1](prompt) : FeatureProofScenario.Prose());
            }
        }
    }
}
