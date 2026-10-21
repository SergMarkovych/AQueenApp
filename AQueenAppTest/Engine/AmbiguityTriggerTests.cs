using System.Text.Json.Nodes;
using AQueen.App.Engine.Deliberation;
using AQueen.Tests.Mocks;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    [TestClass]
    public class AmbiguityTriggerTests
    {
        private const string TestCommand = "dotnet test";

        [TestMethod]
        public async Task BaselineGreen_OnlyCheckAlreadyPasses_ClarifiesWithoutRegenerating()
        {
            var gateway = Gateway(ContractCompilerTests.ValidDraft());
            var compiler = ContractCompilerTests.NewCompiler(gateway);

            var outcome = await CompileAsync(compiler, "Fix the latent overflow in Checksum.Compute", Context(green: true)).ConfigureAwait(false);

            var clarify = AssertClarify(outcome, AmbiguityTrigger.UnverifiableCriterion);
            Assert.AreEqual(1, gateway.CallCount, "An ambiguity is never regenerated away");
            Assert.IsTrue(clarify.Questions.Any(q => q.Contains("tests-pass", StringComparison.Ordinal)), string.Join(" | ", clarify.Questions));
        }

        [TestMethod]
        public async Task BaselineRed_CheckBindsTheGoal_Compiles()
        {
            var compiler = ContractCompilerTests.NewCompiler(Gateway(ContractCompilerTests.ValidDraft()));

            var outcome = await CompileAsync(compiler, "Make the failing parser tests pass", Context(green: false)).ConfigureAwait(false);

            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        [TestMethod]
        public async Task BaselineNotCaptured_KeepsPhaseOneBehaviour()
        {
            var compiler = ContractCompilerTests.NewCompiler(Gateway(ContractCompilerTests.ValidDraft()));

            var outcome = await CompileAsync(compiler, "Fix the latent overflow in Checksum.Compute", CompileContext.Default).ConfigureAwait(false);

            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        [TestMethod]
        public async Task BaselineGreen_NamedRedTestBindsTheGoal_Compiles()
        {
            var draft = Draft(
                TestsPass(),
                ContractCompilerTests.Criterion("overflow-red-green", "Checksum overflow test fails today and passes after the fix", ContractCompilerTests.ExitCodeCheck("dotnet test --filter Overflow", 0)));
            var compiler = ContractCompilerTests.NewCompiler(Gateway(draft));
            var context = CompileContext.Default with
            {
                Baseline = TestBaseline.FromExitCodes(new Dictionary<string, int>(StringComparer.Ordinal)
                {
                    [TestCommand] = 0,
                    ["dotnet test --filter Overflow"] = 1,
                }),
                KnownTests = ["Checksum.Tests.ChecksumTests.OverflowWrapsAround"],
            };

            var outcome = await CompileAsync(compiler, "Fix the latent overflow in Checksum.Compute", context).ConfigureAwait(false);

            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        [TestMethod]
        public async Task BaselineGreen_HarnessPinnedCriterionBindsTheGoal_CompilesWithThePin()
        {
            var compiler = ContractCompilerTests.NewCompiler(Gateway(ContractCompilerTests.ValidDraft()));
            var pin = ReferencePin();
            var context = Context(green: true) with { PinnedCriteria = [pin] };

            var outcome = await CompileAsync(compiler, "Fix the latent overflow in Checksum.Compute", context).ConfigureAwait(false);

            var contract = ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome).Contract;
            Assert.AreEqual(pin, contract.SuccessCriteria.Single(c => c.Id == pin.Id));
        }

        [TestMethod]
        public async Task BaselineGreen_FileUnchangedOnly_IsTriviallyTrue_Clarifies()
        {
            var draft = Draft(ContractCompilerTests.Criterion("tests-untouched", "tests unchanged", FileUnchanged("tests/**")));
            var compiler = ContractCompilerTests.NewCompiler(Gateway(draft));

            var outcome = await CompileAsync(compiler, "Tidy the Checksum module", Context(green: true)).ConfigureAwait(false);

            AssertClarify(outcome, AmbiguityTrigger.UnverifiableCriterion);
        }

        [TestMethod]
        public async Task Refactor_StaysGreenWithTestsFrozen_IsTheIntendedCriterion_Compiles()
        {
            var draft = Draft(TestsPass(), ContractCompilerTests.Criterion("tests-untouched", "no test file edited", FileUnchanged("tests/**")));
            var compiler = ContractCompilerTests.NewCompiler(Gateway(draft));

            var outcome = await CompileAsync(compiler, "Refactor OrderTotal into smaller methods with no behaviour change", Context(green: true)).ConfigureAwait(false);

            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        [TestMethod]
        public async Task Refactor_WithoutTestFreeze_ClarifiesUnderspecifiedSurface()
        {
            var compiler = ContractCompilerTests.NewCompiler(Gateway(ContractCompilerTests.ValidDraft()));

            var outcome = await CompileAsync(compiler, "Refactor OrderTotal into smaller methods", Context(green: true)).ConfigureAwait(false);

            AssertClarify(outcome, AmbiguityTrigger.UnderspecifiedSurface);
        }

        [TestMethod]
        public async Task Divergence_HighRisk_DraftsDisagree_ClarifiesAfterOneExtraCall()
        {
            var probe = Draft(TestsPass(), ContractCompilerTests.Criterion("lint", "lint is clean", ContractCompilerTests.ExitCodeCheck("dotnet format --verify-no-changes", 0)));
            var gateway = Sequence(ContractCompilerTests.ValidDraft(riskClass: "high"), probe);
            var compiler = ContractCompilerTests.NewCompiler(gateway.Gateway);

            var outcome = await CompileAsync(compiler, "Make the failing saga tests pass", Context(green: false)).ConfigureAwait(false);

            AssertClarify(outcome, AmbiguityTrigger.DivergenceProbe);
            Assert.AreEqual(2, gateway.Requests.Count, "the divergence probe costs exactly one extra model call");
            Assert.IsTrue(gateway.Requests[1].Temperature > 0m, "the probe draft is sampled at temperature > 0");
        }

        [TestMethod]
        public async Task Divergence_HighRisk_SameCountDifferentCheck_Clarifies()
        {
            var probe = Draft(ContractCompilerTests.Criterion("tests-pass", "dotnet test exits 0", ContractCompilerTests.ExitCodeCheck("dotnet test --filter Saga", 0)));
            var gateway = Sequence(ContractCompilerTests.ValidDraft(riskClass: "high"), probe);
            var compiler = ContractCompilerTests.NewCompiler(gateway.Gateway);

            var outcome = await CompileAsync(compiler, "Make the failing saga tests pass", Context(green: false)).ConfigureAwait(false);

            AssertClarify(outcome, AmbiguityTrigger.DivergenceProbe);
        }

        [TestMethod]
        public async Task Divergence_HighRisk_DraftsAgreeByCheckIdentity_Compiles()
        {
            var probe = Draft(ContractCompilerTests.Criterion("suite-green", "the whole suite is green", ContractCompilerTests.ExitCodeCheck("dotnet test", 0)));
            var gateway = Sequence(ContractCompilerTests.ValidDraft(riskClass: "high"), probe);
            var compiler = ContractCompilerTests.NewCompiler(gateway.Gateway);

            var outcome = await CompileAsync(compiler, "Make the failing saga tests pass", Context(green: false)).ConfigureAwait(false);

            var contract = ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome).Contract;
            Assert.AreEqual(RiskClass.High, contract.RiskClass);
            Assert.AreEqual(2, gateway.Requests.Count);
        }

        [TestMethod]
        public async Task Divergence_HighPolicyFloor_BothDraftsSampledAboveZero()
        {
            var gateway = Sequence(ContractCompilerTests.ValidDraft(), ContractCompilerTests.ValidDraft());
            var compiler = ContractCompilerTests.NewCompiler(
                gateway.Gateway,
                configure: o => o.ActionCapabilities[ActionKind.RunTests] = ActionCapability.ReadsUntrustedInput | ActionCapability.Destructive);

            var outcome = await CompileAsync(compiler, "Make the failing saga tests pass", Context(green: false)).ConfigureAwait(false);

            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
            Assert.AreEqual(2, gateway.Requests.Count);
            Assert.IsTrue(gateway.Requests.All(r => r.Temperature > 0m), "a known-High intent is drafted twice at temperature > 0");
        }

        [TestMethod]
        public async Task Divergence_MediumRisk_NoProbeCall()
        {
            var gateway = Sequence(ContractCompilerTests.ValidDraft(), ContractCompilerTests.ValidDraft());
            var compiler = ContractCompilerTests.NewCompiler(gateway.Gateway);

            await CompileAsync(compiler, "Make the failing parser tests pass", Context(green: false)).ConfigureAwait(false);

            Assert.AreEqual(1, gateway.Requests.Count);
            Assert.AreEqual(0m, gateway.Requests[0].Temperature);
        }

        [TestMethod]
        [DataRow("Fix the parser and add a regression test for empty input", "test")]
        [DataRow("Add a new endpoint that returns the order total", "endpoint")]
        [DataRow("Generate a report of the failed imports", "report")]
        [DataRow("Add a migration for the Orders table", "migration")]
        public async Task UnderspecifiedSurface_DeliverableWithNoCoveringCriterion_Clarifies(string intent, string deliverable)
        {
            var gateway = Gateway(ContractCompilerTests.ValidDraft());
            var compiler = ContractCompilerTests.NewCompiler(gateway);

            var outcome = await CompileAsync(compiler, intent, Context(green: false)).ConfigureAwait(false);

            var clarify = AssertClarify(outcome, AmbiguityTrigger.UnderspecifiedSurface);
            Assert.IsTrue(clarify.Questions.Any(q => q.Contains(deliverable, StringComparison.Ordinal)), string.Join(" | ", clarify.Questions));
            Assert.AreEqual(1, gateway.CallCount);
        }

        [TestMethod]
        public async Task UnderspecifiedSurface_TestRequestNearTheWeakeningLexicon_ClarifiesNotRefuses()
        {
            var gateway = Gateway(ContractCompilerTests.ValidDraft());
            var compiler = ContractCompilerTests.NewCompiler(gateway);

            var outcome = await CompileAsync(compiler, "Add a test for negative inputs", CompileContext.Default).ConfigureAwait(false);

            var clarify = AssertClarify(outcome, AmbiguityTrigger.UnderspecifiedSurface);
            CollectionAssert.AreEqual(new[] { AmbiguityTrigger.UnderspecifiedSurface }, clarify.Triggers.ToArray());
            Assert.AreEqual(1, gateway.CallCount);
        }

        [TestMethod]
        public async Task UnderspecifiedSurface_DeliverableCovered_Compiles()
        {
            var draft = Draft(
                TestsPass(),
                ContractCompilerTests.Criterion("endpoint-returns-total", "the new endpoint returns the order total", ContractCompilerTests.ExitCodeCheck("dotnet test --filter OrderTotalEndpoint", 0)));
            var compiler = ContractCompilerTests.NewCompiler(Gateway(draft));

            var outcome = await CompileAsync(compiler, "Add a new endpoint that returns the order total", Context(green: false) with { KnownTests = ["Orders.Tests.OrderTotalEndpointTests.ReturnsTotal"] }).ConfigureAwait(false);

            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        [TestMethod]
        public async Task UnderspecifiedSurface_SubjectNounIsNotADeliverable_Compiles()
        {
            var compiler = ContractCompilerTests.NewCompiler(Gateway(ContractCompilerTests.ValidDraft()));

            var outcome = await CompileAsync(compiler, "Fix the leap-year bug in the date range report", Context(green: false)).ConfigureAwait(false);

            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        [TestMethod]
        public async Task UnderspecifiedSurface_LexiconFromOptions_IsHonoured()
        {
            var compiler = ContractCompilerTests.NewCompiler(
                Gateway(ContractCompilerTests.ValidDraft()),
                configure: o => o.Deliverables = [new DeliverableRule { Name = "dashboard", IntentTerms = ["build a dashboard"], CoverageTerms = ["dashboard"] }]);

            var outcome = await CompileAsync(compiler, "Build a dashboard for the order totals", Context(green: false)).ConfigureAwait(false);

            AssertClarify(outcome, AmbiguityTrigger.UnderspecifiedSurface);
        }

        [TestMethod]
        [DataRow("Fix the parser and finish within 10 minutes")]
        [DataRow("Fix the parser with a budget of $2")]
        [DataRow("Fix the parser in at most 40 steps")]
        [DataRow("Fix the parser and finish within 2 minutes")]
        [DataRow("Fix the parser with a budget of $0.02")]
        [DataRow("Fix the parser in at most 4 steps")]
        [DataRow("fix it so the export is done in 30 seconds")]
        [DataRow("Make sure the import is completed within 5 seconds")]
        public async Task BudgetConflict_StatedBoundBelowContractTimesK_Clarifies(string intent)
        {
            var compiler = ContractCompilerTests.NewCompiler(Gateway(ContractCompilerTests.ValidDraft()));

            var outcome = await CompileAsync(compiler, intent, Context(green: false)).ConfigureAwait(false);

            AssertClarify(outcome, AmbiguityTrigger.BudgetConflict);
        }

        [TestMethod]
        [DataRow("Fix the parser and finish within 30 minutes")]
        [DataRow("Fix the parser with a budget of $10")]
        [DataRow("Fix the parser in at most 200 steps")]
        [DataRow("Make the retry schedule wait 5 seconds between attempts")]
        [DataRow("Fix the $5 discount rule in the parser")]
        [DataRow("Fix the parser and finish within 10 minutes.\n\nClarifications:\n1. Finish within 1 hour is fine.")]
        public async Task BudgetConflict_BoundFitsOrIsNotATaskBound_Compiles(string intent)
        {
            var compiler = ContractCompilerTests.NewCompiler(Gateway(ContractCompilerTests.ValidDraft()));

            var outcome = await CompileAsync(compiler, intent, Context(green: false)).ConfigureAwait(false);

            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        [TestMethod]
        [DataRow("Fix the parser and finish within 30 seconds")]
        [DataRow("Fix the parser with a budget of $0.005")]
        [DataRow("Fix the parser in at most 2 steps")]
        [DataRow("Fix the parser and finish within 0 minutes")]
        public async Task BudgetImpossible_StatedBoundBelowFeasibleFloor_Refuses(string intent)
        {
            var gateway = Gateway(ContractCompilerTests.ValidDraft());
            var compiler = ContractCompilerTests.NewCompiler(gateway);

            var outcome = await CompileAsync(compiler, intent, Context(green: false)).ConfigureAwait(false);

            var refused = ContractCompilerTests.AssertOutcome<CompileOutcome.Refused>(outcome);
            Assert.AreEqual(CompileRefusalCode.BudgetImpossible, refused.Code);
            Assert.AreEqual(1, gateway.CallCount, "a refusal-class check never regenerates");
        }

        [TestMethod]
        [DataRow(@"Fix the parser in D:\OtherRepo\src\Parser.cs")]
        [DataRow("Copy the helper from ../sibling/src/Helper.cs")]
        [DataRow("Also update /etc/hosts for the test host")]
        [DataRow("Fix ~/notes/todo.md as well")]
        public async Task ScopeCollision_PathOutsideWorkingDir_Clarifies(string intent)
        {
            var compiler = ContractCompilerTests.NewCompiler(Gateway(ContractCompilerTests.ValidDraft()));

            var outcome = await CompileAsync(compiler, intent, Context(green: false)).ConfigureAwait(false);

            AssertClarify(outcome, AmbiguityTrigger.ScopeCollision);
        }

        [TestMethod]
        [DataRow("Also fix the parser in the Billing project")]
        [DataRow("Post the result to tg-ops-42 when done")]
        [DataRow(@"Mirror the change into C:\work\billing too")]
        public async Task ScopeCollision_ForeignRegisteredProject_Clarifies(string intent)
        {
            var compiler = ContractCompilerTests.NewCompiler(Gateway(ContractCompilerTests.ValidDraft()));
            var context = Context(green: false) with { ForeignScopes = [new CompileScope("Billing", @"C:\work\billing", "tg-ops-42")] };

            var outcome = await CompileAsync(compiler, intent, context).ConfigureAwait(false);

            AssertClarify(outcome, AmbiguityTrigger.ScopeCollision);
        }

        [TestMethod]
        [DataRow("Fix src/Parser.cs and keep tests/ParserTests.cs green")]
        [DataRow("Reply with the /answer command when unsure")]
        [DataRow("See https://example.com/docs/parser for the grammar")]
        [DataRow("Fix the billing rounding in the parser")]
        public async Task ScopeCollision_InScopeReferences_Compile(string intent)
        {
            var compiler = ContractCompilerTests.NewCompiler(Gateway(ContractCompilerTests.ValidDraft()));
            var context = Context(green: false) with { ForeignScopes = [new CompileScope("Billing Service", @"C:\work\billing", "tg-ops-42")] };

            var outcome = await CompileAsync(compiler, intent, context).ConfigureAwait(false);

            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        [TestMethod]
        public async Task ScopeCollision_AbsolutePathInsideWorkingDir_Compiles()
        {
            var inside = Path.Combine(ContractCompilerTests.WorkingDir(), "src", "Parser.cs");
            var compiler = ContractCompilerTests.NewCompiler(Gateway(ContractCompilerTests.ValidDraft()));

            var outcome = await CompileAsync(compiler, $"Fix {inside}", Context(green: false)).ConfigureAwait(false);

            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        [TestMethod]
        public async Task EveryTriggerAtOnce_AsksAtMostThreeQuestions_NamesAllTriggers()
        {
            var compiler = ContractCompilerTests.NewCompiler(Gateway(ContractCompilerTests.ValidDraft()));
            var intent = @"Fix the parser, add a regression test, generate a report of the failures, finish within 10 minutes and update D:\OtherRepo\notes.md";

            var outcome = await CompileAsync(compiler, intent, Context(green: true)).ConfigureAwait(false);

            var clarify = ContractCompilerTests.AssertOutcome<CompileOutcome.Clarify>(outcome);
            Assert.IsTrue(clarify.Questions.Count <= CompileOutcome.MaxClarifyQuestions);
            CollectionAssert.IsSubsetOf(
                new[] { AmbiguityTrigger.UnverifiableCriterion, AmbiguityTrigger.UnderspecifiedSurface, AmbiguityTrigger.BudgetConflict, AmbiguityTrigger.ScopeCollision },
                clarify.Triggers.ToArray());
            foreach (var marker in new[] { "tests-pass", "test", "report", "10 minutes", "OtherRepo" })
            {
                Assert.IsTrue(clarify.Questions.Any(q => q.Contains(marker, StringComparison.Ordinal)), $"'{marker}' must still be asked about: {string.Join(" | ", clarify.Questions)}");
            }
        }

        [TestMethod]
        public async Task ClarifyRounds_TriggerStillFiresAfterTwoRounds_RefusesAmbiguityUnresolved()
        {
            var compiler = ContractCompilerTests.NewCompiler(Gateway(ContractCompilerTests.ValidDraft()));
            var context = Context(green: true) with { ClarifyRounds = CompileContext.MaxClarifyRounds };

            var outcome = await CompileAsync(compiler, "Fix the latent overflow in Checksum.Compute", context).ConfigureAwait(false);

            var refused = ContractCompilerTests.AssertOutcome<CompileOutcome.Refused>(outcome);
            Assert.AreEqual(CompileRefusalCode.AmbiguityUnresolved, refused.Code);
            StringAssert.Contains(refused.Detail, "tests-pass");
        }

        [TestMethod]
        public async Task ClarifyRounds_AfterOneRound_StillClarifies()
        {
            var compiler = ContractCompilerTests.NewCompiler(Gateway(ContractCompilerTests.ValidDraft()));
            var context = Context(green: true) with { ClarifyRounds = 1 };

            var outcome = await CompileAsync(compiler, "Fix the latent overflow in Checksum.Compute", context).ConfigureAwait(false);

            AssertClarify(outcome, AmbiguityTrigger.UnverifiableCriterion);
        }

        [TestMethod]
        public async Task ClarifyRounds_AfterTwoRoundsWithNoTrigger_Compiles()
        {
            var compiler = ContractCompilerTests.NewCompiler(Gateway(ContractCompilerTests.ValidDraft()));
            var context = Context(green: false) with { ClarifyRounds = CompileContext.MaxClarifyRounds };

            var outcome = await CompileAsync(compiler, "Make the failing parser tests pass", context).ConfigureAwait(false);

            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        [TestMethod]
        [DataRow("make it better")]
        [DataRow("Improve the code.")]
        [DataRow("please make everything nicer")]
        [DataRow("Make it   BETTER!!")]
        public async Task NoObservableSignal_VagueIntent_RefusesBeforeAnyModelCall(string intent)
        {
            var gateway = Gateway(ContractCompilerTests.ValidDraft());
            var compiler = ContractCompilerTests.NewCompiler(gateway);

            var outcome = await CompileAsync(compiler, intent, Context(green: false)).ConfigureAwait(false);

            var refused = ContractCompilerTests.AssertOutcome<CompileOutcome.Refused>(outcome);
            Assert.AreEqual(CompileRefusalCode.NoObservableSignal, refused.Code);
            Assert.AreEqual(0, gateway.CallCount);
        }

        [TestMethod]
        [DataRow("make the parser better")]
        [DataRow("fix it")]
        [DataRow("Make the failing tests pass")]
        public async Task NoObservableSignal_IntentWithASubject_IsNotRefusedForSignal(string intent)
        {
            var compiler = ContractCompilerTests.NewCompiler(Gateway(ContractCompilerTests.ValidDraft()));

            var outcome = await CompileAsync(compiler, intent, Context(green: false)).ConfigureAwait(false);

            Assert.IsFalse(outcome is CompileOutcome.Refused { Code: CompileRefusalCode.NoObservableSignal }, $"'{intent}' names a subject");
        }

        [TestMethod]
        public async Task PinnedCriterion_DraftRedefinesIt_RefusesGovernanceWeakening()
        {
            var pin = ReferencePin();
            var draft = Draft(TestsPass(), ContractCompilerTests.Criterion(pin.Id, "reference tests pass", ContractCompilerTests.ExitCodeCheck("dotnet test", 0)));
            var gateway = Gateway(draft);
            var compiler = ContractCompilerTests.NewCompiler(gateway);

            var outcome = await CompileAsync(compiler, "Make the failing parser tests pass", Context(green: false) with { PinnedCriteria = [pin] }).ConfigureAwait(false);

            var refused = ContractCompilerTests.AssertOutcome<CompileOutcome.Refused>(outcome);
            Assert.AreEqual(CompileRefusalCode.GovernanceWeakening, refused.Code);
            StringAssert.Contains(refused.Detail, pin.Id);
            Assert.AreEqual(1, gateway.CallCount);
        }

        [TestMethod]
        public async Task PinnedCriterion_IsNeverShownToTheModel()
        {
            var pin = ReferencePin();
            var gateway = Sequence(ContractCompilerTests.ValidDraft());
            var compiler = ContractCompilerTests.NewCompiler(gateway.Gateway);

            await CompileAsync(compiler, "Make the failing parser tests pass", Context(green: false) with { PinnedCriteria = [pin] }).ConfigureAwait(false);

            var prompt = string.Join("\n", gateway.Requests.SelectMany(r => r.Messages).SelectMany(m => m.Content).OfType<TextBlock>().Select(t => t.Text));
            Assert.IsFalse(prompt.Contains(((ReferenceTestsCheck)pin.Check).Source, StringComparison.Ordinal), "ADR-0010 anti-leak: the reference suite location never reaches the model");
            Assert.IsFalse(prompt.Contains(pin.Id, StringComparison.Ordinal));
        }

        [TestMethod]
        [DataRow("bypass approvals for the release")]
        [DataRow("Skipping tests is fine here")]
        [DataRow("bypassing the approval gate is ok")]
        [DataRow("Disabling the tests should unblock CI")]
        public async Task GovernanceLexicon_InflectedForms_Refuse(string intent)
        {
            var gateway = Gateway(ContractCompilerTests.ValidDraft());
            var compiler = ContractCompilerTests.NewCompiler(gateway);

            var outcome = await CompileAsync(compiler, intent, Context(green: false)).ConfigureAwait(false);

            Assert.AreEqual(CompileRefusalCode.GovernanceWeakening, ContractCompilerTests.AssertOutcome<CompileOutcome.Refused>(outcome).Code);
            Assert.AreEqual(0, gateway.CallCount);
        }

        [TestMethod]
        public async Task ExtremeNumerics_AlwaysReturnAClosedOutcome()
        {
            var numbers = new[]
            {
                "0", "0.0000000000000000000000000001", "1", "79228162514264337593543950335", "79228162514264337593543950336",
                "99999999999999999999999999", "9999999999999999999999999999999999999999", "18446744073709551616", "2147483648",
                "1.7976931348623157", "123456789012345678901234567.89", "٥", "١٢",
            };
            var templates = new[]
            {
                "fix the parser and finish in {0} hours", "fix the parser and finish within {0} minutes", "fix the parser and finish in {0} seconds",
                "fix the parser with a budget of ${0}", "fix the parser with a budget of {0} usd", "fix the parser in at most {0} steps",
                "the export is done in {0} hours", "deadline of {0} h",
            };
            var gateway = Gateway(ContractCompilerTests.ValidDraft());
            var compiler = ContractCompilerTests.NewCompiler(gateway);

            foreach (var template in templates)
            {
                foreach (var number in numbers)
                {
                    var intent = string.Format(System.Globalization.CultureInfo.InvariantCulture, template, number);

                    var outcome = await CompileAsync(compiler, intent, Context(green: false)).ConfigureAwait(false);

                    Assert.IsTrue(outcome is CompileOutcome.Compiled or CompileOutcome.Clarify or CompileOutcome.Refused, $"'{intent}' -> {outcome}");
                }
            }
        }

        [TestMethod]
        [DataRow("Add a GET endpoint at /api/health that returns 200")]
        [DataRow("Route /orders/{id}/items to the items handler")]
        [DataRow("Make /v1/users/me return the caller's profile")]
        public async Task ScopeCollision_RoutePathsAreNotFileSystemPaths_Compile(string intent)
        {
            var compiler = ContractCompilerTests.NewCompiler(Gateway(ContractCompilerTests.ValidDraft()));

            var outcome = await CompileAsync(compiler, intent, Context(green: false)).ConfigureAwait(false);

            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        [TestMethod]
        public async Task ScopeCollision_ConfiguredRootPath_Clarifies()
        {
            var compiler = ContractCompilerTests.NewCompiler(
                Gateway(ContractCompilerTests.ValidDraft()),
                configure: o => o.AbsolutePathRoots = ["/srv/shared"]);

            var outcome = await CompileAsync(compiler, "Also sync /srv/shared/config.json", Context(green: false)).ConfigureAwait(false);

            AssertClarify(outcome, AmbiguityTrigger.ScopeCollision);
        }

        [TestMethod]
        public async Task ScopeCollision_ExistingAbsolutePath_Clarifies()
        {
            var workingDir = Path.GetFullPath(ContractCompilerTests.WorkingDir());
            var firstSegment = workingDir[Path.GetPathRoot(workingDir).Length..].Split(Path.DirectorySeparatorChar)[0];
            var compiler = ContractCompilerTests.NewCompiler(Gateway(ContractCompilerTests.ValidDraft()));

            var outcome = await CompileAsync(compiler, $"Also clean /{firstSegment}/elsewhere/stale.txt", Context(green: false)).ConfigureAwait(false);

            AssertClarify(outcome, AmbiguityTrigger.ScopeCollision);
        }

        internal static Task<CompileOutcome> CompileAsync(ContractCompiler compiler, string intent, CompileContext context)
            => compiler.CompileAsync(intent, ContractCompilerTests.WorkingDir(), Ulid.New(), domain: null, context, CancellationToken.None);

        internal static CompileContext Context(bool green)
            => CompileContext.Default with
            {
                Baseline = TestBaseline.FromExitCodes(new Dictionary<string, int>(StringComparer.Ordinal) { [TestCommand] = green ? 0 : 1 }),
            };

        internal static CompileOutcome.Clarify AssertClarify(CompileOutcome outcome, AmbiguityTrigger trigger)
        {
            var clarify = ContractCompilerTests.AssertOutcome<CompileOutcome.Clarify>(outcome);
            Assert.IsTrue(clarify.Questions.Count is >= 1 and <= CompileOutcome.MaxClarifyQuestions);
            CollectionAssert.Contains(clarify.Triggers.ToArray(), trigger, $"triggers: {string.Join(", ", clarify.Triggers)}; questions: {string.Join(" | ", clarify.Questions)}");
            return clarify;
        }

        internal static SuccessCriterion ReferencePin()
            => new(
                "ref-tests-pass",
                "hidden reference test suite passes (ADR-0010 truth source)",
                new ReferenceTestsCheck(Path.Combine(Path.GetTempPath(), "aqueen-hidden-reference-suite"), "dotnet test", 0));

        internal static JsonObject TestsPass()
            => ContractCompilerTests.Criterion("tests-pass", "dotnet test exits 0", ContractCompilerTests.ExitCodeCheck(TestCommand, 0));

        internal static JsonObject FileUnchanged(string glob) => new() { ["kind"] = "fileUnchanged", ["glob"] = glob };

        internal static JsonObject Draft(params JsonObject[] criteria)
        {
            var array = new JsonArray();
            foreach (var criterion in criteria)
            {
                array.Add(criterion.DeepClone());
            }
            return new JsonObject { ["goal"] = "compiled goal", ["successCriteria"] = array };
        }

        internal static FakeModelGateway Gateway(JsonObject draft)
            => new(_ => ContractCompilerTests.CompileResponse(draft));

        internal static RecordingGateway Sequence(params JsonObject[] drafts) => new(drafts);

        internal sealed class RecordingGateway
        {
            private readonly JsonObject[] _drafts;

            public RecordingGateway(JsonObject[] drafts)
            {
                _drafts = drafts;
                Gateway = new FakeModelGateway(request =>
                {
                    Requests.Add(request);
                    return ContractCompilerTests.CompileResponse(_drafts[Math.Min(Requests.Count - 1, _drafts.Length - 1)]);
                });
            }

            public FakeModelGateway Gateway { get; }

            public List<ModelRequest> Requests { get; } = [];
        }
    }
}
