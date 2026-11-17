using System.Text.Json.Nodes;
using AQueen.App.Engine.Deliberation;
using AQueen.Tests.Mocks;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#904: the Live compile knows the task kind. A fix-bug compile (and any compile while
    // FeatureTasks:Enabled is off) must stay byte-identical to the compile before task kinds
    // reached it, so its draft prompt is pinned here as a golden.
    [TestClass]
    public class KindAwareCompileTests
    {
        private const string FixBugIntent = "Make the failing parser test pass.";

        private const string FixBugFirstPrompt =
            "Intent:\nMake the failing parser test pass.\n\nCall compile_contract with the goal and success criteria.";

        private const string FixBugRetryPrompt =
            "Intent:\nMake the failing parser test pass.\n\n"
            + "Your previous draft was REJECTED for the following reason(s). Correct ALL of them in this attempt:\n"
            + "  - successCriteria[tests-pass]: description is empty or whitespace\n"
            + "\nCall compile_contract with the goal and success criteria.";

        [TestMethod]
        public async Task FixBug_DraftPrompt_IsTheGolden_OnTheFirstDraftAndOnARetry()
        {
            // Retrieve
            var (gateway, requests) = Recording(NoDescriptionDraft(), ContractCompilerTests.ValidDraft());
            var compiler = ContractCompilerTests.NewCompiler(gateway);

            // Action
            var outcome = await ContractCompilerTests.CompileAsync(compiler, FixBugIntent).ConfigureAwait(false);

            // Assert
            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
            CollectionAssert.AreEqual(new[] { FixBugFirstPrompt, FixBugRetryPrompt }, requests.Select(UserPrompt).ToArray());
        }

        [TestMethod]
        public async Task AddFeature_DraftPrompt_SaysTheTaskBuildsNewBehaviour_AndNamesTheTestRoots()
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_root, "fb2"));
            var (gateway, requests) = Recording(CompilerLiveTests.Fb2Draft());
            var compiler = FeatureCompiler(gateway);

            // Action
            var outcome = await compiler.CompileAsync(FeatureFb2Tests.Goal, dir, Ulid.New(), null, GreenFeatureContext(), CancellationToken.None).ConfigureAwait(false);

            // Assert
            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
            var prompt = UserPrompt(requests.Single());
            StringAssert.StartsWith(prompt, "Intent:\n" + FeatureFb2Tests.Goal + "\n\nThis task adds a feature");
            StringAssert.Contains(prompt, "tests/**");
            StringAssert.EndsWith(prompt, "\nCall compile_contract with the goal and success criteria.");
        }

        // ADR-0022 §4 refuses a trivially-true criterion at once; under AddFeature it is sent back
        // with the reason, like any other draft problem, and refused only once the budget is spent.
        [TestMethod]
        public async Task AddFeature_TriviallyTrueCriterion_IsRetriedWithTheReason_AndTheNextDraftCompiles()
        {
            // Retrieve: the owner's command expects exit 1, so it is no new-test check.
            var dir = SampleProjectCopy.Create(Path.Combine(_root, "fb2"));
            var (gateway, requests) = Recording(OwnerExitOneDraft(), CompilerLiveTests.Fb2Draft());
            var compiler = FeatureCompiler(gateway);

            // Action
            var outcome = await compiler.CompileAsync(OwnerExitOneIntent, dir, Ulid.New(), null, GreenFeatureContext(), CancellationToken.None).ConfigureAwait(false);

            // Assert
            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
            Assert.AreEqual(2, requests.Count);
            StringAssert.Contains(UserPrompt(requests[1]), "matches no known test, so it passes without running one");
        }

        [TestMethod]
        public async Task FixBug_TriviallyTrueCriterion_IsStillRefusedAtOnce()
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_root, "fb2"));
            var (gateway, requests) = Recording(OwnerExitOneDraft(), CompilerLiveTests.Fb2Draft());
            var compiler = FeatureCompiler(gateway);

            // Action
            var outcome = await compiler.CompileAsync(OwnerExitOneIntent, dir, Ulid.New(), null, GreenFeatureContext() with { TaskKind = TaskKind.FixBug }, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var refused = ContractCompilerTests.AssertOutcome<CompileOutcome.Refused>(outcome);
            Assert.AreEqual(CompileRefusalCode.GovernanceWeakening, refused.Code);
            Assert.AreEqual(1, requests.Count);
        }

        // With no listing nothing shows a filter runs only new tests, so no draft can fix it.
        [TestMethod]
        public async Task AddFeature_TestsCouldNotBeListed_RefusesNoNewTestCheck_WithoutAModelCall()
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_root, "fb2"));
            var (gateway, requests) = Recording(CompilerLiveTests.Fb2Draft());
            var compiler = FeatureCompiler(gateway);

            // Action
            var outcome = await compiler.CompileAsync(FeatureFb2Tests.Goal, dir, Ulid.New(), null, GreenFeatureContext() with { KnownTests = [], KnownTestsUnavailable = true }, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var refused = ContractCompilerTests.AssertOutcome<CompileOutcome.Refused>(outcome);
            Assert.AreEqual(CompileRefusalCode.NoNewTestCheck, refused.Code);
            StringAssert.Contains(refused.Detail, "could not be listed");
            Assert.AreEqual(0, requests.Count);
        }

        private const string RefactorIntent = "Refactor Calculator.Add into smaller methods.";

        // AB#913 (ADR-0025 D2): on a "Clean up code" compile the planner's refactor checks (the test
        // freeze, tests-pass and the production change) cover the refactor deliverable, so a draft
        // without a freeze is not asked the ADR-0022 refactor question.
        [TestMethod]
        public async Task Refactor_ADraftWithoutAFreeze_IsCoveredByThePlannersRefactorChecks_AndCompiles()
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_root, "refactor"));
            var (gateway, _) = Recording(ContractCompilerTests.ValidDraft());
            var compiler = KindCompiler(gateway, TaskKind.Refactor);

            // Action
            var outcome = await compiler.CompileAsync(RefactorIntent, dir, Ulid.New(), null, AmbiguityTriggerTests.Context(green: true) with { TaskKind = TaskKind.Refactor }, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var contract = ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome).Contract;
            Assert.AreEqual(1, contract.SuccessCriteria.Count(c => c.Check is ProductionChangedCheck));
            var freeze = (FileUnchangedCheck)contract.SuccessCriteria.First(c => c.Check is FileUnchangedCheck).Check;
            StringAssert.Contains(freeze.Glob, "tests/**");
            Assert.IsTrue(contract.SuccessCriteria.All(c => c.Check is not ExitCodeCheck { Command: "dotnet test", Expected: 0 } e || e.RequireBaselineTests), "every plain test run holds every run-start test");
        }

        // A clean-up starts green by design and its goal need not use a refactor term, so the
        // already-green question is not asked of it.
        [TestMethod]
        public async Task Refactor_ACleanUpGoalOnAGreenProject_IsNotAskedWhatFailsToday()
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_root, "cleanup"));
            var (gateway, _) = Recording(ContractCompilerTests.ValidDraft());
            var compiler = KindCompiler(gateway, TaskKind.Refactor);

            // Action
            var outcome = await compiler.CompileAsync("Clean up the calculator code", dir, Ulid.New(), null, AmbiguityTriggerTests.Context(green: true) with { TaskKind = TaskKind.Refactor }, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var contract = ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome).Contract;
            Assert.AreEqual(1, contract.SuccessCriteria.Count(c => c.Check is ProductionChangedCheck));
        }

        // A clean-up excuses no red test, so one started on a red project is refused before any model call.
        [TestMethod]
        public async Task Refactor_OnAProjectWithFailingTests_IsRefusedBeforeAnyModelCall()
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_root, "cleanup-red"));
            var (gateway, requests) = Recording(ContractCompilerTests.ValidDraft());
            var compiler = KindCompiler(gateway, TaskKind.Refactor);
            var context = new CompileContext
            {
                TaskKind = TaskKind.Refactor,
                Baseline = TestBaseline.FromRun(new Dictionary<string, int>(StringComparer.Ordinal) { ["dotnet test"] = 1 }, ["A.B.Green"], ["A.B.Red", "A.B.AlsoRed"]),
            };

            // Action
            var outcome = await compiler.CompileAsync("Clean up the calculator code", dir, Ulid.New(), null, context, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var refused = ContractCompilerTests.AssertOutcome<CompileOutcome.Refused>(outcome);
            Assert.AreEqual(CompileRefusalCode.TestsFailToday, refused.Code);
            Assert.AreEqual("2 test(s) fail today. Cleaning up code needs every test passing first: fix them first, or start this as Fix a bug.", refused.Detail);
            Assert.AreEqual(0, requests.Count);
        }

        // Trigger 1 is skipped only when the contract holds the planner's production-change check: a
        // Refactor-kind compile whose planner built no clean-up contract is asked it as before.
        [TestMethod]
        public async Task Refactor_WithoutTheProductionCheckInTheContract_IsStillAskedWhatFailsToday()
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_root, "cleanup-nocheck"));
            var (gateway, _) = Recording(ContractCompilerTests.ValidDraft());
            var compiler = KindCompiler(gateway, TaskKind.FixBug);

            // Action
            var outcome = await compiler.CompileAsync("Clean up the calculator code", dir, Ulid.New(), null, AmbiguityTriggerTests.Context(green: true) with { TaskKind = TaskKind.Refactor }, CancellationToken.None).ConfigureAwait(false);

            // Assert
            AmbiguityTriggerTests.AssertClarify(outcome, AmbiguityTrigger.UnverifiableCriterion);
        }

        // Flag off (FixBug) the same draft is asked the ADR-0022 question, worded as before.
        [TestMethod]
        public async Task FixBug_TheSameRefactorDraft_IsStillAskedTheRefactorQuestion()
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_root, "refactor"));
            var (gateway, _) = Recording(ContractCompilerTests.ValidDraft());
            var compiler = KindCompiler(gateway, TaskKind.FixBug);

            // Action
            var outcome = await compiler.CompileAsync(RefactorIntent, dir, Ulid.New(), null, AmbiguityTriggerTests.Context(green: true), CancellationToken.None).ConfigureAwait(false);

            // Assert
            var clarify = ContractCompilerTests.AssertOutcome<CompileOutcome.Clarify>(outcome);
            CollectionAssert.Contains(clarify.Questions.ToArray(), "This reads as a refactor. Should the success check be that the existing tests stay green and no test file is edited?");
        }

        [TestMethod]
        public async Task Draft_CannotAuthorTheProductionChangedCheck()
        {
            // Retrieve
            var forged = new JsonObject { ["kind"] = "productionChanged", ["testGlob"] = "tests/**" };
            var gateway = AmbiguityTriggerTests.Sequence(
                AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass(), ContractCompilerTests.Criterion("forged", "forged change", forged)),
                AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass()));

            // Action
            var outcome = await ContractCompilerTests.NewCompiler(gateway.Gateway).CompileAsync(FixBugIntent, ContractCompilerTests.WorkingDir(), Ulid.New(), null, AmbiguityTriggerTests.Context(green: false), CancellationToken.None).ConfigureAwait(false);

            // Assert
            var contract = ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome).Contract;
            Assert.AreEqual(2, gateway.Requests.Count);
            StringAssert.Contains(UserPrompt(gateway.Requests[1]), "check kind 'productionChanged' is set by the harness, not by a draft; drop this criterion");
            Assert.IsFalse(contract.SuccessCriteria.Any(c => c.Check is ProductionChangedCheck));
        }

        private static ContractCompiler KindCompiler(FakeModelGateway gateway, TaskKind kind)
            => new(
                gateway,
                FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(kind)),
                Options.Create(new ContractCompilerOptions { MaxAttempts = 3 }),
                NullLogger<ContractCompiler>.Instance);

        [TestInitialize]
        public void Setup() => _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab904-{Guid.NewGuid():N}");

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (DirectoryNotFoundException) { } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private string _root;

        private const string OwnerExitOneIntent = FeatureFb2Tests.Goal + ". `dotnet test --filter FullyQualifiedName~DiscountTests` exits 1.";

        private static JsonObject OwnerExitOneDraft() => new()
        {
            ["goal"] = "Add discount codes to Invoice.Total",
            ["successCriteria"] = new JsonArray
            {
                ContractCompilerTests.Criterion("discount-exit-one", "DiscountTests exits 1", ContractCompilerTests.ExitCodeCheck("dotnet test --filter FullyQualifiedName~DiscountTests", 1)),
                ContractCompilerTests.Criterion("c-discount", "SAVE10 takes 10% off", ContractCompilerTests.ExitCodeCheck(FeatureFb2Tests.Filter, 0)),
            },
        };

        private static ContractCompiler FeatureCompiler(FakeModelGateway gateway)
            => new(
                gateway,
                FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)),
                Options.Create(new ContractCompilerOptions { MaxAttempts = 3 }),
                NullLogger<ContractCompiler>.Instance);

        // SampleProject at the start: its three tests are listed and pass.
        private static CompileContext GreenFeatureContext()
        {
            string[] tests =
            [
                "SampleProject.Tests.CalculatorTests.Add_TwoAndThree_ReturnsFive",
                "SampleProject.Tests.CalculatorTests.Add_ZeroAndZero_ReturnsZero",
                "SampleProject.Tests.CalculatorTests.Add_NegativeOperands_SumsCorrectly",
            ];
            return new CompileContext
            {
                TaskKind = TaskKind.AddFeature,
                KnownTests = tests,
                Baseline = TestBaseline.FromRun(new Dictionary<string, int>(StringComparer.Ordinal) { ["dotnet test"] = 0 }, tests, []),
            };
        }

        internal static string UserPrompt(ModelRequest request)
            => string.Concat(request.Messages.SelectMany(m => m.Content).OfType<TextBlock>().Select(t => t.Text));

        internal static (FakeModelGateway Gateway, List<ModelRequest> Requests) Recording(params JsonObject[] drafts)
        {
            var requests = new List<ModelRequest>();
            var gateway = new FakeModelGateway(request =>
            {
                requests.Add(request);
                return ContractCompilerTests.CompileResponse(drafts[Math.Min(requests.Count - 1, drafts.Length - 1)]);
            });
            return (gateway, requests);
        }

        private static JsonObject NoDescriptionDraft() => new()
        {
            ["goal"] = "make the failing parser test pass",
            ["successCriteria"] = new JsonArray
            {
                ContractCompilerTests.Criterion("tests-pass", " ", ContractCompilerTests.ExitCodeCheck("dotnet test", 0)),
            },
        };
    }
}
