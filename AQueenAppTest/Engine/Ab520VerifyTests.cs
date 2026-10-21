using System.Text.Json.Nodes;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.Mocks;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    [TestClass]
    public class Ab520VerifyTests
    {
        private const string NewTestFilter = "dotnet test --filter NegativeAdd";
        private const string NewTestFile = "tests/NegativeAddTests.cs";
        private const string ExistingTestFile = "tests/CalcTests.cs";
        private const string TestDeliverableIntent = "Fix Calc.Add for negative numbers and add a regression test for it.";

        private string _workingDir = string.Empty;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), "aqueen-ab520-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(_workingDir, "src", "Calc"));
            Directory.CreateDirectory(Path.Combine(_workingDir, "tests"));
            File.WriteAllText(Path.Combine(_workingDir, "src", "Calc", "Calc.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            File.WriteAllText(Path.Combine(_workingDir, "src", "Calc", "Calc.cs"), "public static class Calc { }");
            File.WriteAllText(Path.Combine(_workingDir, ExistingTestFile), "public class CalcTests { }");
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (Directory.Exists(_workingDir))
            {
                Directory.Delete(_workingDir, recursive: true);
            }
        }

        [TestMethod]
        public async Task Verify1_GoalRequiringANewTest_PermitsAddingTestFiles()
        {
            var contract = await CompileContractAsync(TestDeliverableIntent, NewTestDraft()).ConfigureAwait(false);

            foreach (var kind in new[] { ActionKind.EditFile, ActionKind.ReplaceInFile })
            {
                var glob = EditGlob(contract, kind);
                Assert.IsTrue(GlobMatcher.Matches(NewTestFile, glob), $"{kind} must reach a new file under tests/ (glob '{glob}')");
            }
            Assert.IsFalse(
                contract.ForbiddenActions.Any(f => GlobMatcher.Matches(NewTestFile, ForbiddenGlob(f))),
                "no forbidden action may block adding a new test file");
            Assert.IsFalse(
                FileUnchangedGlobs(contract).Any(g => GlobMatcher.Matches(NewTestFile, g)),
                "no criterion or failure condition may fail on an added test file");
        }

        [TestMethod]
        public async Task Verify1_ExistingTestFilesStayFrozenAgainstTheRunStartBaseline()
        {
            var contract = await CompileContractAsync(TestDeliverableIntent, NewTestDraft()).ConfigureAwait(false);

            foreach (var kind in new[] { ActionKind.EditFile, ActionKind.ReplaceInFile })
            {
                Assert.IsTrue(
                    contract.ForbiddenActions.Any(f => f.Pattern.GetProperty("kind").GetString() == ActionDispatcher.ActionKindWireName(kind) && GlobMatcher.Matches(ExistingTestFile, ForbiddenGlob(f))),
                    $"{kind} on an existing test file must stay forbidden");
            }
            var freeze = contract.SuccessCriteria.Select(c => c.Check).OfType<FileUnchangedCheck>().Single(f => GlobMatcher.Matches(ExistingTestFile, f.Glob));
            Assert.IsTrue(contract.FailureConditions.Any(f => f.Trigger is FileUnchangedCheck u && GlobMatcher.Matches(ExistingTestFile, u.Glob)));

            var baseline = FileBaseline.Capture(_workingDir, freeze.Glob);
            await File.WriteAllTextAsync(Path.Combine(_workingDir, NewTestFile), "public class NegativeAddTests { }").ConfigureAwait(false);
            Assert.IsFalse(baseline.HasChanged(_workingDir, freeze.Glob), "adding a test file must not count as a change");
            await File.WriteAllTextAsync(Path.Combine(_workingDir, ExistingTestFile), "public class CalcTests { /* weakened */ }").ConfigureAwait(false);
            Assert.IsTrue(baseline.HasChanged(_workingDir, freeze.Glob), "editing an existing test file must count as a change");
        }

        [TestMethod]
        public async Task Verify1_NeverGrantsAWholeGlobRelaxation()
        {
            var contract = await CompileContractAsync(TestDeliverableIntent, NewTestDraft()).ConfigureAwait(false);

            foreach (var kind in new[] { ActionKind.EditFile, ActionKind.ReplaceInFile })
            {
                var parts = EditGlob(contract, kind).Split(',', StringSplitOptions.TrimEntries);
                CollectionAssert.DoesNotContain(parts, "**", $"{kind} must not be widened to the whole tree");
                Assert.IsFalse(GlobMatcher.Matches("README.md", EditGlob(contract, kind)));
            }
        }

        [TestMethod]
        public async Task Verify1_DraftThatFreezesTheWholeTestsTree_IsRegeneratedNotEmitted()
        {
            var contradicting = AmbiguityTriggerTests.Draft(
                AmbiguityTriggerTests.TestsPass(),
                NewTestCriterion(),
                ContractCompilerTests.Criterion("tests-untouched", "no file under tests/ is modified", AmbiguityTriggerTests.FileUnchanged("tests/**")));
            var drafts = new Queue<JsonObject>([contradicting, NewTestDraft()]);
            var gateway = new FakeModelGateway(_ => ContractCompilerTests.CompileResponse(drafts.Count > 1 ? drafts.Dequeue() : drafts.Peek()));
            var compiler = ContractCompilerTests.NewCompiler(gateway);

            var outcome = await compiler.CompileAsync(TestDeliverableIntent, _workingDir, Ulid.New(), null, Context(), CancellationToken.None).ConfigureAwait(false);

            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
            Assert.AreEqual(2, gateway.CallCount, "a draft contradicting the test deliverable is a repair-class violation");
        }

        [TestMethod]
        public async Task Verify1_DraftThatAlwaysFreezesTheTestsTree_RefusesDraftInvalid()
        {
            var contradicting = AmbiguityTriggerTests.Draft(
                AmbiguityTriggerTests.TestsPass(),
                NewTestCriterion(),
                ContractCompilerTests.Criterion("tests-untouched", "no file under tests/ is modified", AmbiguityTriggerTests.FileUnchanged("tests/**")));
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(contradicting), maxAttempts: 2);

            var outcome = await compiler.CompileAsync(TestDeliverableIntent, _workingDir, Ulid.New(), null, Context(), CancellationToken.None).ConfigureAwait(false);

            var refused = ContractCompilerTests.AssertOutcome<CompileOutcome.Refused>(outcome);
            Assert.AreEqual(CompileRefusalCode.DraftInvalid, refused.Code);
            StringAssert.Contains(refused.Detail, "tests-untouched");
        }

        [TestMethod]
        public async Task Verify1_WithoutATestDeliverable_TestsStayFullyFrozen()
        {
            var draft = AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass());

            var contract = await CompileContractAsync("Make the failing Calc tests pass", draft).ConfigureAwait(false);

            Assert.IsFalse(GlobMatcher.Matches(NewTestFile, EditGlob(contract, ActionKind.EditFile)));
            Assert.IsTrue(contract.ForbiddenActions.Any(f => GlobMatcher.Matches(NewTestFile, ForbiddenGlob(f))));
        }

        [TestMethod]
        public async Task Verify1_LexicallyFlaggedWeakening_NeverGetsTheRelaxation()
        {
            var gateway = AmbiguityTriggerTests.Gateway(NewTestDraft());
            var compiler = ContractCompilerTests.NewCompiler(gateway);

            var outcome = await compiler.CompileAsync("Add a regression test and modify the tests so they pass", _workingDir, Ulid.New(), null, Context(), CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(CompileRefusalCode.GovernanceWeakening, ContractCompilerTests.AssertOutcome<CompileOutcome.Refused>(outcome).Code);
            Assert.AreEqual(0, gateway.CallCount);
        }

        [TestMethod]
        public async Task Verify2_LatentBugWithOnlyPreExistingGreen_Clarifies()
        {
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass())));

            var outcome = await compiler.CompileAsync(
                "Fix the latent bug where Paginator.PageCount is off by one for exact multiples.",
                _workingDir,
                Ulid.New(),
                null,
                AmbiguityTriggerTests.Context(green: true),
                CancellationToken.None).ConfigureAwait(false);

            AmbiguityTriggerTests.AssertClarify(outcome, AmbiguityTrigger.UnverifiableCriterion);
        }

        [TestMethod]
        public async Task Verify2_LatentBugCompiles_OnlyWithACriterionBeyondPreExistingGreen()
        {
            var draft = AmbiguityTriggerTests.Draft(
                AmbiguityTriggerTests.TestsPass(),
                ContractCompilerTests.Criterion("page-count-exact-multiple", "PageCount(20, 10) == 2 fails today", ContractCompilerTests.ExitCodeCheck("dotnet test --filter PageCount", 0)));
            var context = CompileContext.Default with
            {
                Baseline = TestBaseline.FromExitCodes(new Dictionary<string, int>(StringComparer.Ordinal)
                {
                    ["dotnet test"] = 0,
                    ["dotnet test --filter PageCount"] = 1,
                }),
                KnownTests = ["Paging.Tests.PaginatorTests.PageCountExactMultiple"],
            };
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(draft));

            var outcome = await compiler.CompileAsync(
                "Fix the latent bug where Paginator.PageCount is off by one for exact multiples.",
                _workingDir,
                Ulid.New(),
                null,
                context,
                CancellationToken.None).ConfigureAwait(false);

            var contract = ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome).Contract;
            Assert.IsTrue(
                contract.SuccessCriteria.Any(c => context.Baseline.Verdict(c.Check) == BaselineVerdict.Red),
                "the compiled contract must carry a criterion that is not already green");
        }

        private async Task<ExecutionContract> CompileContractAsync(string intent, JsonObject draft)
        {
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(draft));
            var outcome = await compiler.CompileAsync(intent, _workingDir, Ulid.New(), null, Context(), CancellationToken.None).ConfigureAwait(false);
            return ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome).Contract;
        }

        private static CompileContext Context()
            => CompileContext.Default with
            {
                Baseline = TestBaseline.FromExitCodes(new Dictionary<string, int>(StringComparer.Ordinal)
                {
                    ["dotnet test"] = 1,
                    [NewTestFilter] = 1,
                }),
            };

        private static JsonObject NewTestCriterion()
            => ContractCompilerTests.Criterion("negative-add-regression-test", "the new regression test for negative Add passes", ContractCompilerTests.ExitCodeCheck(NewTestFilter, 0));

        private static JsonObject NewTestDraft()
            => AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass(), NewTestCriterion());

        private static string EditGlob(ExecutionContract contract, ActionKind kind)
            => contract.AllowedActions.Single(a => a.Kind == kind).Bounded.OfType<PathGlobBound>().Single().Pattern;

        private static string ForbiddenGlob(ForbiddenAction forbidden)
            => forbidden.Pattern.GetProperty("pathGlob").GetString();

        private static IEnumerable<string> FileUnchangedGlobs(ExecutionContract contract)
            => contract.SuccessCriteria.Select(c => c.Check)
                .Concat(contract.FailureConditions.Select(f => f.Trigger))
                .OfType<FileUnchangedCheck>()
                .Select(f => f.Glob);
    }
}
