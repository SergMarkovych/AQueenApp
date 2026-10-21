using System.Text.Json.Nodes;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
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
        public async Task CommandOutsideTheRunTestsBound_ClarifiesWithoutRegenerating(string command, int expected)
        {
            var gateway = AmbiguityTriggerTests.Gateway(DraftWith(ContractCompilerTests.ExitCodeCheck(command, expected)));
            var compiler = ContractCompilerTests.NewCompiler(gateway);

            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, Intent, AmbiguityTriggerTests.Context(green: false)).ConfigureAwait(false);

            var clarify = AmbiguityTriggerTests.AssertClarify(outcome, AmbiguityTrigger.UnverifiableCriterion);
            Assert.IsTrue(clarify.Questions.Any(q => q.Contains("extra-check", StringComparison.Ordinal)), string.Join(" | ", clarify.Questions));
            Assert.AreEqual(1, gateway.CallCount, "an ambiguity is never regenerated away");
        }

        [TestMethod]
        [DataRow("dotnet test || true")]
        [DataRow("dotnet test ||true")]
        [DataRow("dotnet test; exit 0")]
        [DataRow("dotnet test | true")]
        [DataRow("dotnet test & exit /b 0")]
        [DataRow("dotnet test && echo done")]
        [DataRow("dotnet test\nexit 0")]
        [DataRow("dotnet test `true`")]
        [DataRow("dotnet test $(true)")]
        [DataRow("dotnet test > out.txt")]
        public async Task RunTestsCommandWithShellMetacharacters_Clarifies(string command)
        {
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(DraftWith(ContractCompilerTests.ExitCodeCheck(command, 0))));

            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, Intent, AmbiguityTriggerTests.Context(green: false)).ConfigureAwait(false);

            AmbiguityTriggerTests.AssertClarify(outcome, AmbiguityTrigger.UnverifiableCriterion);
        }

        [TestMethod]
        public async Task RunTestsCommandExpectingFailure_Clarifies()
        {
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(DraftWith(ContractCompilerTests.ExitCodeCheck("dotnet test", 1))));

            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, Intent, AmbiguityTriggerTests.Context(green: false)).ConfigureAwait(false);

            AmbiguityTriggerTests.AssertClarify(outcome, AmbiguityTrigger.UnverifiableCriterion);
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
