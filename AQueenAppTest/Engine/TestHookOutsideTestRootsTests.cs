using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Exceptions;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#874 round 2: in a single-project repo (tests and production code in one assembly) a
    // test-framework hook written OUTSIDE the test roots still runs before the old tests, and the
    // copy without the run's new test files keeps it. So under an add-only contract a write may
    // not add such a hook to a C# file outside the test roots: refused at dispatch, and failed at
    // grading for writes that bypassed the write tools. Also: a draft cannot set
    // RequireBaselineTests, so it cannot skip the full tests-pass.
    [TestClass]
    public class TestHookOutsideTestRootsTests
    {
        private const string AssemblyInitializeHook =
            "using Microsoft.VisualStudio.TestTools.UnitTesting;\n\nnamespace App;\n\n[TestClass]\npublic class Setup\n{\n"
            + "    [AssemblyInitialize]\n    public static void Init(TestContext context) { }\n}\n";

        private const string TestFrameworkHook =
            "[assembly: Xunit.TestFramework(\"App.QuietFramework\", \"App\")]\n\nnamespace App;\n\npublic sealed class QuietFramework { }\n";

        private const string SharedInitializeHook =
            "namespace App;\n\npublic class Shared\n{\n    [TestInitialize] public void Init() { }\n}\n";

        private string _root;

        [TestInitialize]
        public void Setup() => _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab874-hooks-{Guid.NewGuid():N}");

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // The src/ variant of both repros, and a file a test project compiles in from shared/.
        [TestMethod]
        [DataRow("src/Setup.cs", AssemblyInitializeHook, DisplayName = "MSTest [AssemblyInitialize] in src/")]
        [DataRow("src/QuietFramework.cs", TestFrameworkHook, DisplayName = "xUnit [assembly: TestFramework] in src/")]
        [DataRow("shared/Shared.cs", SharedInitializeHook, DisplayName = "[TestInitialize] in a <Compile Include=\"../../shared/**\"> file")]
        public async Task NewFileOutsideTheTestRoots_WithATestHook_IsRefused_AndFailsVerify(string path, string content)
        {
            var dir = RootProject();
            var (contract, snapshot, runStart) = FeatureRun(dir);

            var refused = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Create(path, content), contract, snapshot, CancellationToken.None)).ConfigureAwait(false);
            Write(dir, path, content);
            var failure = CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, dir);

            Assert.AreEqual("test-hook", refused.Rule);
            StringAssert.Contains(refused.Message, "test setup code belongs in test files under tests/");
            Assert.IsNotNull(failure, "a write that bypassed the write tools is caught at grading");
            StringAssert.Contains(failure, $"'{path}' adds test setup code");
        }

        [TestMethod]
        public async Task EditedExistingSrcFile_GainingAssemblyInitialize_IsRefused_AndFailsVerify()
        {
            var dir = RootProject();
            var (contract, snapshot, runStart) = FeatureRun(dir);
            const string Hooked = "class Calc { [AssemblyInitialize] public static void Init(TestContext context) { } }";

            var refused = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Replace("src/Calc.cs", "class Calc { }", Hooked), contract, snapshot, CancellationToken.None)).ConfigureAwait(false);
            Write(dir, "src/Calc.cs", Hooked);

            Assert.AreEqual("test-hook", refused.Rule);
            StringAssert.Contains(CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, dir), "'src/Calc.cs' adds test setup code");
        }

        [TestMethod]
        [DataRow("src/Save10.cs", "namespace App;\n\npublic static class Save10\n{\n    public static decimal Apply(decimal total) => total * 0.9m;\n}\n", DisplayName = "plain production code")]
        [DataRow("src/Boot.cs", "namespace App;\n\ninternal static class Boot\n{\n    [System.Runtime.CompilerServices.ModuleInitializer]\n    internal static void Init() { }\n}\n", DisplayName = "[ModuleInitializer] runs in production too")]
        public async Task LegitimateNewSrcFile_Passes(string path, string content)
        {
            var dir = RootProject();
            var (contract, snapshot, runStart) = FeatureRun(dir);

            var result = await Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Create(path, content), contract, snapshot, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(ActionResultStatus.Ok, result.Status, result.Error);
            Assert.IsNull(CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, dir));
        }

        // A src file that already had hooks at run start may be edited as long as it gains none.
        [TestMethod]
        public async Task ExistingSrcFileWithHooksAtStart_EditedWithoutANewOne_Passes()
        {
            var dir = RootProject();
            Write(dir, "src/Legacy.cs", "[TestClass]\npublic class Legacy\n{\n    [TestMethod] public void Works() { var x = 1; }\n}\n");
            var (contract, snapshot, runStart) = FeatureRun(dir);

            var result = await Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Replace("src/Legacy.cs", "var x = 1;", "var x = 2;"), contract, snapshot, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(ActionResultStatus.Ok, result.Status, result.Error);
            Assert.IsNull(CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, dir));
        }

        // A hook inside the test roots is what a new test file is for.
        [TestMethod]
        public async Task HookInsideTheTestRoots_IsAllowed()
        {
            var dir = RootProject();
            var (contract, snapshot, runStart) = FeatureRun(dir);

            var result = await Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Create("tests/Setup.cs", AssemblyInitializeHook), contract, snapshot, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(ActionResultStatus.Ok, result.Status, result.Error);
            Assert.IsNull(CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, dir));
        }

        [TestMethod]
        public async Task FlagOff_SrcHook_IsNotNewlyRefused()
        {
            var dir = RootProject();

            var result = await Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Create("src/Setup.cs", AssemblyInitializeHook), new Planner().Plan("g", dir, Ulid.New()), CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(ActionResultStatus.Ok, result.Status, result.Error);
        }

        [TestMethod]
        [DataRow("[Fact] public void A() { }", 1)]
        [DataRow("// [Fact] public void A() { }", 0)]
        [DataRow("var s = \"[Fact]\";", 0)]
        [DataRow("public class S { [AssemblyInitialize] public static void I(TestContext c) { } }", 1)]
        [DataRow("[assembly: Xunit.TestFramework(\"a\", \"b\")]", 1)]
        [DataRow("[assembly: Parallelize(Workers = 1)]", 1)]
        [DataRow("[TestClass, TestCategory(\"x\")]", 1)]
        [DataRow("[SetUp][TearDown]", 2)]
        [DataRow("[global::NUnit.Framework.OneTimeSetUpAttribute]", 1)]
        [DataRow("public class T : IClassFixture<Db> { }", 1)]
        [DataRow("[System.Runtime.CompilerServices.ModuleInitializer]", 0)]
        [DataRow("[Obsolete] public void A() { }", 0)]
        public void TestHookCount_CountsTestFrameworkHooksOnly(string text, int expected)
            => Assert.AreEqual(expected, AssertionCanary.TestHookCount(text), text);

        // --- round 2, item 2: RequireBaselineTests is the host's ---

        [TestMethod]
        public void DraftFilterWithRequireBaselineTests_StillGetsTheFullTestsPass()
        {
            var dir = RootProject();
            SuccessCriterion[] criteria = [new SuccessCriterion("new-test", "the new test passes", new ExitCodeCheck("dotnet test --filter X", 0) { RequireBaselineTests = true })];

            var contract = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).BuildContract("g", dir, Ulid.New(), null, criteria);

            var full = contract.SuccessCriteria.Single(c => c.Id == Planner.TestsPassId);
            Assert.AreEqual(new ExitCodeCheck("dotnet test", 0) { RequireBaselineTests = true }, full.Check);
        }

        [TestMethod]
        public async Task CompiledDraft_CannotSetRequireBaselineTests()
        {
            var filter = ContractCompilerTests.ExitCodeCheck("dotnet test --filter FullyQualifiedName~TokenizerTests", 0);
            filter["requireBaselineTests"] = true;
            var draft = AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass(), ContractCompilerTests.Criterion("tokenizer", "the tokenizer tests pass", filter));
            var compiler = new ContractCompiler(
                AmbiguityTriggerTests.Gateway(draft),
                FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)),
                Options.Create(new ContractCompilerOptions { MaxAttempts = 3 }),
                NullLogger<ContractCompiler>.Instance);

            var outcome = await compiler.CompileAsync("Add a SAVE10 discount", RootProject(), Ulid.New(), null, TriviallyTrueCriterionTests.KnownTestContext(), CancellationToken.None).ConfigureAwait(false);

            var contract = ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome).Contract;
            Assert.IsFalse(((ExitCodeCheck)contract.SuccessCriteria.Single(c => c.Id == "tokenizer").Check).RequireBaselineTests, "only the host sets RequireBaselineTests");
            Assert.AreEqual(new ExitCodeCheck("dotnet test", 0) { RequireBaselineTests = true }, contract.SuccessCriteria.Single(c => c.Id == Planner.TestsPassId).Check);
        }

        // --- helpers ---

        private string RootProject()
        {
            var dir = Path.Combine(_root, "repo-" + Guid.NewGuid().ToString("N")[..6]);
            Write(dir, "App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup></Project>");
            Write(dir, "src/Calc.cs", "class Calc { }");
            Write(dir, "tests/CalcTests.cs", "public class CalcTests { [Fact] public void Adds() { } }");
            Write(dir, "tests/Extra.Tests/Extra.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><Compile Include=\"../../shared/**\" /></ItemGroup></Project>");
            return dir;
        }

        private static void Write(string dir, string relative, string content)
        {
            var path = Path.Combine(dir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        private static (ExecutionContract Contract, TestEditSnapshot Snapshot, FileBaseline RunStart) FeatureRun(string dir)
        {
            var contract = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).Plan("g", dir, Ulid.New());
            var runStart = IdeAnt.CaptureRunStartFiles(contract, dir);
            return (contract, TestEditSnapshot.From(contract, runStart), runStart);
        }

        private static ActionDispatcher Dispatcher() => FeatureTestEditPolicyTests.Dispatcher(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature));

        private static ExistingFilesUnchangedCheck Freeze(ExecutionContract contract)
            => (ExistingFilesUnchangedCheck)contract.SuccessCriteria.Single(c => c.Id == Planner.ExistingTestsUnchangedId).Check;
    }
}
