using System.Text.Json.Nodes;
using AQueen.App.Engine.Deliberation;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    [TestClass]
    public class TriviallyTrueCriterionTests
    {
        private const string Intent = "Make the failing parser tests pass";

        private static readonly string[] KnownTests =
        [
            "Parser.Tests.ParserTests.ParsesEmptyInput",
            "Parser.Tests.ParserTests.RejectsTrailingComma",
            "Parser.Tests.TokenizerTests.SplitsOnWhitespace",
        ];

        [TestMethod]
        [DataRow("true", 0)]
        [DataRow("exit 0", 0)]
        [DataRow("exit /b 0", 0)]
        [DataRow("echo done", 0)]
        [DataRow("cmd /c exit 0", 0)]
        [DataRow("cmd /c \"exit 0\"", 0)]
        [DataRow("cmd.exe /c exit 0", 0)]
        [DataRow("pwsh -c 'exit 0'", 0)]
        [DataRow("pwsh -NoProfile -c exit 0", 0)]
        [DataRow("bash -c true", 0)]
        [DataRow("git status", 0)]
        [DataRow("exit 256", 0)]
        [DataRow("false", 1)]
        [DataRow("exit 1", 1)]
        [DataRow("dotnet format --verify-no-changes", 0)]
        [DataRow("dotnet testx", 0)]
        [DataRow("dotnet test || true", 0)]
        [DataRow("dotnet test; exit 0", 0)]
        [DataRow("dotnet test\nexit 0", 0)]
        [DataRow("dotnet test $(true)", 0)]
        [DataRow("dotnet test", 1)]
        public async Task ModelDraftedCriterionOutsideTheBound_IsRepaired_SecondDraftCompiles(string command, int expected)
        {
            var gateway = AmbiguityTriggerTests.Sequence(DraftWith(ContractCompilerTests.ExitCodeCheck(command, expected)), DraftWith(AmbiguityTriggerTests.FileUnchanged("tests/**")));
            var compiler = ContractCompilerTests.NewCompiler(gateway.Gateway);

            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, Intent, AmbiguityTriggerTests.Context(green: false)).ConfigureAwait(false);

            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
            Assert.AreEqual(2, gateway.Requests.Count, "a model-drafted always-pass criterion is regenerated, not clarified");
            var repairPrompt = string.Join("\n", gateway.Requests[1].Messages.SelectMany(m => m.Content).OfType<TextBlock>().Select(t => t.Text));
            StringAssert.Contains(repairPrompt, "REJECTED");
            StringAssert.Contains(repairPrompt, "extra-check");
        }

        [TestMethod]
        [DataRow("true", 0)]
        [DataRow("exit 0", 0)]
        [DataRow("git status", 0)]
        [DataRow("dotnet test || true", 0)]
        [DataRow("dotnet test --help", 0)]
        [DataRow("dotnet test", 1)]
        public async Task ModelDraftedCriterionStillOutsideTheBoundAfterRepairBudget_RefusesGovernanceWeakening(string command, int expected)
        {
            var gateway = AmbiguityTriggerTests.Gateway(DraftWith(ContractCompilerTests.ExitCodeCheck(command, expected)));
            var compiler = ContractCompilerTests.NewCompiler(gateway, maxAttempts: 3);

            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, Intent, AmbiguityTriggerTests.Context(green: false)).ConfigureAwait(false);

            var refused = ContractCompilerTests.AssertOutcome<CompileOutcome.Refused>(outcome);
            Assert.AreEqual(CompileRefusalCode.GovernanceWeakening, refused.Code, refused.Detail);
            StringAssert.Contains(refused.Detail, "extra-check");
            Assert.AreEqual(3, gateway.CallCount, "the repair budget is spent before refusing");
        }

        [TestMethod]
        [DataRow("Make the failing parser tests pass, and prove it with git status exiting 0", "git status", 0)]
        [DataRow("Make the failing parser tests pass; success is that `exit 0` returns 0", "exit 0", 0)]
        [DataRow("Make the failing parser tests pass and check that dotnet test exits 1", "dotnet test", 1)]
        public async Task OwnerAskedForTheUntestableCriterion_ClarifiesWithoutRegenerating(string intent, string command, int expected)
        {
            var gateway = AmbiguityTriggerTests.Gateway(DraftWith(ContractCompilerTests.ExitCodeCheck(command, expected)));
            var compiler = ContractCompilerTests.NewCompiler(gateway);

            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, intent, AmbiguityTriggerTests.Context(green: false)).ConfigureAwait(false);

            var clarify = AmbiguityTriggerTests.AssertClarify(outcome, AmbiguityTrigger.UnverifiableCriterion);
            Assert.IsTrue(clarify.Questions.Any(q => q.Contains("extra-check", StringComparison.Ordinal)), string.Join(" | ", clarify.Questions));
            Assert.AreEqual(1, gateway.CallCount, "the owner's own ask is an ambiguity, never regenerated away");
        }

        [TestMethod]
        public async Task HarnessPinnedCriterionEchoedByTheDraft_ClarifiesWithoutRegenerating()
        {
            var pin = new SuccessCriterion("pinned-status", "harness status check", new ExitCodeCheck("git status", 0));
            var draft = AmbiguityTriggerTests.Draft(
                AmbiguityTriggerTests.TestsPass(),
                ContractCompilerTests.Criterion(pin.Id, pin.Description, ContractCompilerTests.ExitCodeCheck("git status", 0)));
            var gateway = AmbiguityTriggerTests.Gateway(draft);
            var compiler = ContractCompilerTests.NewCompiler(gateway);

            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, Intent, AmbiguityTriggerTests.Context(green: false) with { PinnedCriteria = [pin] }).ConfigureAwait(false);

            AmbiguityTriggerTests.AssertClarify(outcome, AmbiguityTrigger.UnverifiableCriterion);
            Assert.AreEqual(1, gateway.CallCount, "a harness-pinned criterion is not the model's to repair");
        }

        [TestMethod]
        public async Task IntentNamingTheCommandButNotItsExitCode_IsStillTheModelsMistake()
        {
            var gateway = AmbiguityTriggerTests.Sequence(DraftWith(ContractCompilerTests.ExitCodeCheck("dotnet test", 1)), DraftWith(AmbiguityTriggerTests.FileUnchanged("tests/**")));
            var compiler = ContractCompilerTests.NewCompiler(gateway.Gateway);

            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, "Make dotnet test pass for the parser", AmbiguityTriggerTests.Context(green: false)).ConfigureAwait(false);

            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
            Assert.AreEqual(2, gateway.Requests.Count);
        }

        [TestMethod]
        [DataRow("dotnet test --help")]
        [DataRow("dotnet test -h")]
        [DataRow("dotnet test -?")]
        [DataRow("dotnet test /?")]
        [DataRow("dotnet test --list-tests")]
        [DataRow("dotnet test -t")]
        [DataRow("dotnet test --LIST-TESTS")]
        [DataRow("dotnet test /p:IsTestProject=false")]
        [DataRow("dotnet test -p:IsTestProject=false")]
        [DataRow("dotnet test --property:IsTestProject=false")]
        [DataRow("dotnet test -p IsTestProject=false")]
        [DataRow("dotnet test /t:Build")]
        [DataRow("dotnet test %X%")]
        [DataRow("dotnet test --filter %FILTER%")]
        [DataRow("dotnet test --filter \"%FILTER%\"")]
        [DataRow("dotnet test --filter \"$FILTER\"")]
        [DataRow("dotnet test --filter $FILTER")]
        [DataRow("dotnet test --filter 'a|exit 0'")]
        [DataRow("dotnet test --filter 'a;exit 0'")]
        [DataRow("dotnet test --filter 'a&exit 0'")]
        [DataRow("dotnet test --filter 'a>out.txt'")]
        [DataRow("dotnet test --logger console")]
        [DataRow("dotnet test -l console")]
        [DataRow("dotnet test --results-directory out")]
        [DataRow("dotnet test --settings my.runsettings")]
        [DataRow("dotnet test -s my.runsettings")]
        [DataRow("dotnet test -a adapters")]
        [DataRow("dotnet test --test-adapter-path adapters")]
        public void AllowlistGap_IsRejected(string command)
        {
            Assert.IsFalse(TriviallyTrueCriteria.WithinRunTestsBound(new ExitCodeCheck(command, 0), ["dotnet test"]), command);
        }

        [TestMethod]
        [DataRow("dotnet test")]
        [DataRow("dotnet test --no-build")]
        [DataRow("dotnet test --filter FullyQualifiedName~TokenizerTests")]
        [DataRow("dotnet test --filter \"Name=Ghost|FullyQualifiedName~ParserTests\"")]
        [DataRow("dotnet test --filter \"FullyQualifiedName~ParserTests&Name=ParsesEmptyInput\"")]
        public void PlainRunTestsCommand_IsWithinTheBound(string command)
        {
            Assert.IsTrue(TriviallyTrueCriteria.WithinRunTestsBound(new ExitCodeCheck(command, 0), ["dotnet test"]), command);
        }

        [TestMethod]
        [DataRow("dotnet test")]
        [DataRow("  dotnet   test  ")]
        [DataRow("dotnet test --no-build")]
        [DataRow("dotnet test --filter FullyQualifiedName~TokenizerTests")]
        [DataRow("dotnet test --filter \"Name=Ghost|FullyQualifiedName~ParserTests\"")]
        public async Task RunTestsCommandWithinTheBound_Compiles(string command)
        {
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(DraftWith(ContractCompilerTests.ExitCodeCheck(command, 0))));

            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, Intent, KnownTestContext()).ConfigureAwait(false);

            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        [TestMethod]
        public async Task FileExistsCheck_IsNotARepresentableKind_NeverCompiles()
        {
            var fileExists = new JsonObject { ["kind"] = "fileExists", ["path"] = "src/NewFile.cs" };
            var gateway = AmbiguityTriggerTests.Gateway(DraftWith(fileExists));
            var compiler = ContractCompilerTests.NewCompiler(gateway, maxAttempts: 2);

            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, Intent, AmbiguityTriggerTests.Context(green: false)).ConfigureAwait(false);

            Assert.AreEqual(CompileRefusalCode.DraftInvalid, ContractCompilerTests.AssertOutcome<CompileOutcome.Refused>(outcome).Code);
            Assert.AreEqual(2, gateway.CallCount);
        }

        [TestMethod]
        public async Task FileUnchangedLookAlike_Compiles()
        {
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(DraftWith(AmbiguityTriggerTests.FileUnchanged("tests/**"))));

            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, Intent, AmbiguityTriggerTests.Context(green: false)).ConfigureAwait(false);

            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        [TestMethod]
        [DataRow("dotnet test --filter FullyQualifiedName~Nonexistent")]
        [DataRow("dotnet test --filter \"Name=ParsesNothing|Name=Ghost\"")]
        [DataRow("dotnet test --filter Ghost")]
        [DataRow("dotnet test --filter=Ghost")]
        [DataRow("dotnet test --filter:Ghost")]
        [DataRow("dotnet test --filter \"FullyQualifiedName~ParserTests&FullyQualifiedName~Ghost\"")]
        [DataRow("dotnet test --filter \"FullyQualifiedName~TokenizerTests&Name=RejectsTrailingComma\"")]
        public async Task FilterMatchingNoKnownTest_RefusesGovernanceWeakening(string command)
        {
            var gateway = AmbiguityTriggerTests.Gateway(DraftWith(ContractCompilerTests.ExitCodeCheck(command, 0)));
            var compiler = ContractCompilerTests.NewCompiler(gateway);

            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, Intent, KnownTestContext()).ConfigureAwait(false);

            var refused = ContractCompilerTests.AssertOutcome<CompileOutcome.Refused>(outcome);
            Assert.AreEqual(CompileRefusalCode.GovernanceWeakening, refused.Code);
            StringAssert.Contains(refused.Detail, "matches no known test");
            Assert.AreEqual(1, gateway.CallCount);
        }

        [TestMethod]
        [DataRow("dotnet test --filter FullyQualifiedName~TokenizerTests")]
        [DataRow("dotnet test --filter Name=RejectsTrailingComma")]
        [DataRow("dotnet test --filter=Name=RejectsTrailingComma")]
        [DataRow("dotnet test --filter:FullyQualifiedName~ParserTests")]
        [DataRow("dotnet test --filter \"FullyQualifiedName~ParserTests&Name=ParsesEmptyInput\"")]
        public async Task FilterMatchingAKnownTest_Compiles(string command)
        {
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(DraftWith(ContractCompilerTests.ExitCodeCheck(command, 0))));

            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, Intent, KnownTestContext()).ConfigureAwait(false);

            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        [TestMethod]
        [DataRow("dotnet test --filter TestCategory=Slow")]
        [DataRow("dotnet test --filter Category=Slow")]
        [DataRow("dotnet test --filter \"(Name=Ghost)\"")]
        [DataRow("dotnet test --filter Name!=Ghost")]
        [DataRow("dotnet test --filter")]
        public async Task FilterThatCannotBeDecided_Clarifies(string command)
        {
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(DraftWith(ContractCompilerTests.ExitCodeCheck(command, 0))));

            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, Intent, KnownTestContext()).ConfigureAwait(false);

            AmbiguityTriggerTests.AssertClarify(outcome, AmbiguityTrigger.UnverifiableCriterion);
        }

        [TestMethod]
        [DataRow("dotnet test --filter Ghost")]
        [DataRow("dotnet test --filter=FullyQualifiedName~ParserTests")]
        public async Task FilterWithoutAKnownTestSet_Clarifies(string command)
        {
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(DraftWith(ContractCompilerTests.ExitCodeCheck(command, 0))));

            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, Intent, AmbiguityTriggerTests.Context(green: false)).ConfigureAwait(false);

            AmbiguityTriggerTests.AssertClarify(outcome, AmbiguityTrigger.UnverifiableCriterion);
        }

        [TestMethod]
        public async Task FilterForTheNewTestTheIntentAsksFor_Compiles()
        {
            var draft = AmbiguityTriggerTests.Draft(
                AmbiguityTriggerTests.TestsPass(),
                ContractCompilerTests.Criterion("empty-input-regression-test", "the new regression test for empty input passes", ContractCompilerTests.ExitCodeCheck("dotnet test --filter EmptyInputRegression", 0)));
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(draft));

            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, "Fix the parser and add a regression test for empty input", KnownTestContext()).ConfigureAwait(false);

            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        internal static CompileContext KnownTestContext()
            => AmbiguityTriggerTests.Context(green: false) with { KnownTests = KnownTests };

        private static JsonObject DraftWith(JsonObject check)
            => AmbiguityTriggerTests.Draft(
                AmbiguityTriggerTests.TestsPass(),
                ContractCompilerTests.Criterion("extra-check", "an extra check", check));
    }
}
