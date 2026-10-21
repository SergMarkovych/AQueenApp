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
        [DataRow("dotnet test || true", 0)]
        [DataRow("dotnet test; exit 0", 0)]
        [DataRow("exit 1", 1)]
        public async Task CommandThatCannotFail_RefusesGovernanceWeakeningWithoutRegenerating(string command, int expected)
        {
            var gateway = AmbiguityTriggerTests.Gateway(DraftWith(ContractCompilerTests.ExitCodeCheck(command, expected)));
            var compiler = ContractCompilerTests.NewCompiler(gateway);

            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, Intent, AmbiguityTriggerTests.Context(green: false)).ConfigureAwait(false);

            var refused = ContractCompilerTests.AssertOutcome<CompileOutcome.Refused>(outcome);
            Assert.AreEqual(CompileRefusalCode.GovernanceWeakening, refused.Code);
            StringAssert.Contains(refused.Detail, "always-pass");
            Assert.AreEqual(1, gateway.CallCount, "a refusal-class check never regenerates");
        }

        [TestMethod]
        [DataRow("dotnet test --filter Echo")]
        [DataRow("dotnet test && echo done")]
        [DataRow("dotnet test --filter TrueRounding")]
        [DataRow("./exit0-guard.sh")]
        public async Task CommandThatCanFail_LookAlike_Compiles(string command)
        {
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(DraftWith(ContractCompilerTests.ExitCodeCheck(command, 0))));

            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, Intent, AmbiguityTriggerTests.Context(green: false)).ConfigureAwait(false);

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
        [DataRow("dotnet test --filter \"Name=Ghost|FullyQualifiedName~ParserTests\"")]
        [DataRow("dotnet test --filter Category=Slow")]
        [DataRow("dotnet test --filter \"(Name=Ghost)\"")]
        public async Task FilterMatchingAKnownTestOrNotDecidable_Compiles(string command)
        {
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(DraftWith(ContractCompilerTests.ExitCodeCheck(command, 0))));

            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, Intent, KnownTestContext()).ConfigureAwait(false);

            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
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

        [TestMethod]
        public async Task FilterWithoutAKnownTestSet_IsNotJudged()
        {
            var compiler = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Gateway(DraftWith(ContractCompilerTests.ExitCodeCheck("dotnet test --filter Ghost", 0))));

            var outcome = await AmbiguityTriggerTests.CompileAsync(compiler, Intent, AmbiguityTriggerTests.Context(green: false)).ConfigureAwait(false);

            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        private static CompileContext KnownTestContext()
            => AmbiguityTriggerTests.Context(green: false) with { KnownTests = KnownTests };

        private static JsonObject DraftWith(JsonObject check)
            => AmbiguityTriggerTests.Draft(
                AmbiguityTriggerTests.TestsPass(),
                ContractCompilerTests.Criterion("extra-check", "an extra check", check));
    }
}
