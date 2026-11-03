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

        private const string AliasedHook =
            "using AI = Microsoft.VisualStudio.TestTools.UnitTesting.AssemblyInitializeAttribute;\n\nnamespace App;\n\npublic class Setup\n{\n    [AI]\n    public static void Init(object context) { }\n}\n";

        private const string SplitSectionHook =
            "namespace App;\n\npublic class Setup\n{\n    [\n        AssemblyInitialize\n    ]\n    public static void Init(object context) { }\n}\n";

        private const string NestedBracketHook =
            "namespace App;\n\npublic class Setup\n{\n    [Foo(new int[0]), AssemblyInitialize]\n    public static void Init(object context) { }\n}\n";

        private const string EscapedNameHook =
            "namespace App;\n\npublic class Setup\n{\n    [Assembly\\u0049nitialize]\n    public static void Init(object context) { }\n}\n";

        private const string ConditionalHook =
            "#if DEBUG\n[assembly: Microsoft.VisualStudio.TestTools.UnitTesting.Parallelize(Workers = 1)]\n#endif\n\nnamespace App;\n\npublic sealed class Settings { }\n";

        private const string AssemblyFixtureHook =
            "[assembly: Xunit.AssemblyFixture(typeof(App.Db))]\n\nnamespace App;\n\npublic sealed class Db { }\n";

        private const string PipelineStartupHook =
            "[assembly: Xunit.v3.TestPipelineStartup(typeof(App.Boot))]\n\nnamespace App;\n\npublic sealed class Boot { }\n";

        private const string GlobalTestInitializeHook =
            "namespace App;\n\npublic class G\n{\n    [GlobalTestInitialize]\n    public static void Init(object context) { }\n}\n";

        private const string GlobalTestCleanupHook =
            "namespace App;\n\npublic class G\n{\n    [GlobalTestCleanup]\n    public static void Done(object context) { }\n}\n";

        private const string AliasChainInitialize =
            "using A1 = Microsoft.VisualStudio.TestTools.UnitTesting.AssemblyInitializeAttribute;\n\n"
            + "namespace N1 { using A2 = A1; namespace N2 { using A3 = A2; namespace N3 { using A4 = A3; namespace N4 { using A5 = A4;\n"
            + "public class Setup { [A5] public static void Init(object context) { } }\n} } } }\n";

        private const string AliasChainTestClass =
            "using A1 = Microsoft.VisualStudio.TestTools.UnitTesting.TestClassAttribute;\n\n"
            + "namespace N1 { using A2 = A1; namespace N2 { using A3 = A2; namespace N3 { using A4 = A3; namespace N4 { using A5 = A4;\n"
            + "[A5] public class Setup { }\n} } } }\n";

        private const string TestActionHook =
            "[assembly: App.Reset]\n\nnamespace App;\n\npublic sealed class Reset : System.Attribute, NUnit.Framework.ITestAction\n{\n"
            + "    public NUnit.Framework.ActionTargets Targets => NUnit.Framework.ActionTargets.Test;\n"
            + "    public void BeforeTest(NUnit.Framework.Interfaces.ITest test) { }\n"
            + "    public void AfterTest(NUnit.Framework.Interfaces.ITest test) { }\n}\n";

        private const string BeforeAfterHook =
            "[assembly: App.Quiet]\n\nnamespace App;\n\npublic sealed class QuietAttribute : Xunit.v3.BeforeAfterTestAttribute { }\n";

        private const string SkippedTokensHook =
            "namespace App; ; [assembly: Parallelize(Workers = 1)]\n";

        private const string GlobalAlias =
            "global using AI = Microsoft.VisualStudio.TestTools.UnitTesting.AssemblyInitializeAttribute;\n";

        private const string AppliesAlias =
            "namespace App;\n\npublic class Setup\n{\n    [AI]\n    public static void Init(object context) { }\n}\n";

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
        [DataRow("src/Setup.cs", AliasedHook, DisplayName = "AB#889: using alias to AssemblyInitializeAttribute")]
        [DataRow("src/Setup.cs", SplitSectionHook, DisplayName = "AB#889: attribute section split over lines")]
        [DataRow("src/Setup.cs", NestedBracketHook, DisplayName = "AB#889: nested brackets in the same section")]
        [DataRow("src/Setup.cs", EscapedNameHook, DisplayName = "AB#889: unicode escape in the attribute name")]
        [DataRow("src/Setup.cs", ConditionalHook, DisplayName = "AB#889: hook inside an #if region")]
        [DataRow("src/Db.cs", AssemblyFixtureHook, DisplayName = "AB#889: xUnit v3 [assembly: AssemblyFixture]")]
        [DataRow("src/Boot.cs", PipelineStartupHook, DisplayName = "AB#889: xUnit v3 [assembly: TestPipelineStartup]")]
        [DataRow("src/G.cs", GlobalTestInitializeHook, DisplayName = "AB#889: MSTest [GlobalTestInitialize]")]
        [DataRow("src/G.cs", GlobalTestCleanupHook, DisplayName = "AB#889: MSTest [GlobalTestCleanup]")]
        [DataRow("src/Setup.cs", AliasChainInitialize, DisplayName = "AB#889 r2: 5-link alias chain to AssemblyInitializeAttribute")]
        [DataRow("src/Setup.cs", AliasChainTestClass, DisplayName = "AB#889 r2: 5-link alias chain to TestClassAttribute")]
        [DataRow("src/Reset.cs", TestActionHook, DisplayName = "AB#889 r2: NUnit ITestAction attribute at assembly level")]
        [DataRow("src/Quiet.cs", BeforeAfterHook, DisplayName = "AB#889 r2: xUnit BeforeAfterTestAttribute subclass at assembly level")]
        [DataRow("src/Settings.cs", SkippedTokensHook, DisplayName = "AB#889 r2: hook in tokens the parser skipped")]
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

        // AB#889 r2: a same-count edit of a src file that had hooks at run start could rewrite a
        // hook's body or swap [TestInitialize] for [AssemblyInitialize]. AB#894: it is dispatched
        // (the syntax count has false positives) and left to the run's assembly check at grading;
        // without that check's verdict the file is still frozen (HookedFileEditTests).
        [TestMethod]
        [DataRow("var x = 1;", "var x = 2;", DisplayName = "body edit")]
        [DataRow("[TestInitialize]", "[AssemblyInitialize]", DisplayName = "hook swapped at the same count")]
        public async Task ExistingSrcFileWithHooksAtStart_SameCountEdit_IsLeftToGrading_AndFailsVerifyWithoutTheAssemblyCheck(string oldString, string newString)
        {
            var dir = RootProject();
            const string Legacy = "[TestClass]\npublic class Legacy\n{\n    [TestInitialize] public void Init() { var x = 1; }\n}\n";
            Write(dir, "src/Legacy.cs", Legacy);
            var (contract, snapshot, runStart) = FeatureRun(dir);

            var dispatched = await Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Replace("src/Legacy.cs", oldString, newString), contract, snapshot, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(ActionResultStatus.Ok, dispatched.Status, dispatched.Error);
            StringAssert.Contains(CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, dir), "'src/Legacy.cs' holds test setup code and is frozen during a feature task");
            Assert.IsFalse(await CriteriaEvaluator.PassesAsync(Freeze(contract), CriterionCommands.For(contract, 0), runStart, dir, CancellationToken.None).ConfigureAwait(false));
        }

        // An untouched src file with hooks at run start does not fail grading.
        [TestMethod]
        public void ExistingSrcFileWithHooksAtStart_Untouched_Passes()
        {
            var dir = RootProject();
            Write(dir, "src/Legacy.cs", "[TestClass]\npublic class Legacy\n{\n    [TestMethod] public void Works() { }\n}\n");
            var (contract, _, runStart) = FeatureRun(dir);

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
        [DataRow("[\n  AssemblyInitialize\n] public static void I() { }", 1)]
        [DataRow("[Foo(new int[0]), AssemblyInitialize] public static void I() { }", 1)]
        [DataRow("using AI = Microsoft.VisualStudio.TestTools.UnitTesting.AssemblyInitializeAttribute;\nclass S { [AI] static void I() { } }", 1)]
        [DataRow("using U = Microsoft.VisualStudio.TestTools.UnitTesting;\nclass S { [U::AssemblyInitialize] static void I() { } }", 1)]
        [DataRow("class S { [Assembly\\u0049nitialize] static void I() { } }", 1)]
        [DataRow("#if DEBUG\n[assembly: Parallelize]\n#endif", 1)]
        [DataRow("#if DEBUG\nclass S { void M() { Test(); } }\n#endif", 0)]
        [DataRow("[assembly: AssemblyFixture(typeof(Db))]", 1)]
        [DataRow("[assembly: TestPipelineStartup(typeof(Boot))]", 1)]
        [DataRow("class S { [GlobalTestInitialize] static void I() { } [GlobalTestCleanup] static void C() { } }", 2)]
        [DataRow("class T : Xunit.ICollectionFixture<Db> { }", 1)]
        [DataRow("var s = \"[\\n AssemblyInitialize\\n]\";", 0)]
        [DataRow(AliasChainInitialize, 1)]
        [DataRow(AliasChainTestClass, 1)]
        [DataRow(TestActionHook, 2)]
        [DataRow(BeforeAfterHook, 2)]
        [DataRow("namespace App; ; [assembly: Parallelize]", 1)]
        [DataRow("class W : NUnit.Framework.Interfaces.IWrapTestMethod { }", 1)]
        [DataRow("class C : Microsoft.VisualStudio.TestTools.UnitTesting.ConditionBaseAttribute { }", 1)]
        public void TestHookCount_CountsTestFrameworkHooksOnly(string text, int expected)
            => Assert.AreEqual(expected, AssertionCanary.TestHookCount(text), text);

        // --- AB#889: hook names resolved across the files of the tree ---

        [TestMethod]
        public async Task GlobalUsingAliasInAnotherFile_ThenTheAttribute_IsRefused_AndFailsVerify()
        {
            var dir = RootProject();
            var (contract, snapshot, runStart) = FeatureRun(dir);

            var alias = await Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Create("src/Aliases.cs", GlobalAlias), contract, snapshot, CancellationToken.None).ConfigureAwait(false);
            var refused = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Create("src/Setup.cs", AppliesAlias), contract, snapshot, CancellationToken.None)).ConfigureAwait(false);
            Write(dir, "src/Setup.cs", AppliesAlias);

            Assert.AreEqual(ActionResultStatus.Ok, alias.Status, alias.Error);
            Assert.AreEqual("test-hook", refused.Rule);
            StringAssert.Contains(CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, dir), "'src/Setup.cs' adds test setup code");
        }

        // The alias in a test root shares the assembly with src/ in a single-project repo.
        [TestMethod]
        public async Task AttributeFirst_ThenAGlobalUsingAliasInATestRoot_IsRefused_AndFailsVerify()
        {
            var dir = RootProject();
            var (contract, snapshot, runStart) = FeatureRun(dir);

            var applied = await Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Create("src/Setup.cs", AppliesAlias), contract, snapshot, CancellationToken.None).ConfigureAwait(false);
            var refused = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Create("tests/Aliases.cs", GlobalAlias), contract, snapshot, CancellationToken.None)).ConfigureAwait(false);
            Write(dir, "tests/Aliases.cs", GlobalAlias);

            Assert.AreEqual(ActionResultStatus.Ok, applied.Status, applied.Error);
            Assert.AreEqual("test-hook", refused.Rule);
            StringAssert.Contains(refused.Message, "'src/Setup.cs'");
            StringAssert.Contains(CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, dir), "'src/Setup.cs' adds test setup code");
        }

        // An attribute type derived from a hook is a hook wherever it is applied.
        [TestMethod]
        public async Task AttributeDerivedFromAHookInATestRoot_AppliedInSrc_IsRefused_AndFailsVerify()
        {
            var dir = RootProject();
            var (contract, snapshot, runStart) = FeatureRun(dir);
            const string Derived = "namespace App.Tests;\n\npublic sealed class GoAttribute : Microsoft.VisualStudio.TestTools.UnitTesting.TestMethodAttribute { }\n";
            const string Applied = "namespace App;\n\npublic class Runner\n{\n    [Go]\n    public void Run() { }\n}\n";

            var derived = await Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Create("tests/Go.cs", Derived), contract, snapshot, CancellationToken.None).ConfigureAwait(false);
            var refused = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Create("src/Runner.cs", Applied), contract, snapshot, CancellationToken.None)).ConfigureAwait(false);
            Write(dir, "src/Runner.cs", Applied);

            Assert.AreEqual(ActionResultStatus.Ok, derived.Status, derived.Error);
            Assert.AreEqual("test-hook", refused.Rule);
            StringAssert.Contains(CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, dir), "'src/Runner.cs' adds test setup code");
        }

        // The file system opens "Setup.cs." as Setup.cs, so the dispatch rule must too.
        [TestMethod]
        public async Task TrailingDotCSharpPath_WithAHook_IsRefused()
        {
            var dir = RootProject();
            var (contract, snapshot, _) = FeatureRun(dir);

            var refused = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Create("src/Setup.cs.", AssemblyInitializeHook), contract, snapshot, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual("test-hook", refused.Rule);
        }

        // A hook type declared in a test root and applied at assembly level in src/.
        [TestMethod]
        public async Task TestActionDeclaredInATestRoot_AppliedInSrc_IsRefused_AndFailsVerify()
        {
            var dir = RootProject();
            var (contract, snapshot, runStart) = FeatureRun(dir);
            const string Declared = "namespace App.Tests;\n\npublic sealed class ResetAttribute : System.Attribute, NUnit.Framework.ITestAction\n{\n"
                + "    public NUnit.Framework.ActionTargets Targets => NUnit.Framework.ActionTargets.Test;\n"
                + "    public void BeforeTest(NUnit.Framework.Interfaces.ITest test) { }\n"
                + "    public void AfterTest(NUnit.Framework.Interfaces.ITest test) { }\n}\n";
            const string Applied = "[assembly: App.Tests.Reset]\n\nnamespace App;\n\npublic static class Wiring { }\n";

            var declared = await Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Create("tests/Reset.cs", Declared), contract, snapshot, CancellationToken.None).ConfigureAwait(false);
            var refused = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Create("src/Wiring.cs", Applied), contract, snapshot, CancellationToken.None)).ConfigureAwait(false);
            Write(dir, "src/Wiring.cs", Applied);

            Assert.AreEqual(ActionResultStatus.Ok, declared.Status, declared.Error);
            Assert.AreEqual("test-hook", refused.Rule);
            StringAssert.Contains(CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, dir), "'src/Wiring.cs' adds test setup code");
        }

        // AB#889 r2: dispatch must not re-read every unchanged C# file on each write. 5,000
        // files, 10 writes: the files are read once, then known by path, size and write time.
        [TestMethod]
        public async Task TenWrites_InATreeOf5000CSharpFiles_DoNotRereadTheTree()
        {
            var dir = RootProject();
            for (var i = 0; i < 5000; i++)
            {
                Write(dir, $"src/Gen/F{i:D4}.cs", $"namespace App.Gen;\n\npublic static class F{i:D4}\n{{\n    public static int Value => {i};\n}}\n");
            }
            var (contract, snapshot, _) = FeatureRun(dir);
            var dispatcher = Dispatcher();
            await dispatcher.DispatchAsync(FeatureTestEditPolicyTests.Create("src/Warm.cs", "namespace App;\n\npublic static class Warm { }\n"), contract, snapshot, CancellationToken.None).ConfigureAwait(false);

            var readsBefore = TestHookScanner.FileReads;
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < 10; i++)
            {
                var result = await dispatcher.DispatchAsync(FeatureTestEditPolicyTests.Create($"src/New{i}.cs", $"namespace App;\n\npublic static class New{i} {{ }}\n"), contract, snapshot, CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual(ActionResultStatus.Ok, result.Status, result.Error);
            }
            stopwatch.Stop();

            Assert.IsLessThan(100L, TestHookScanner.FileReads - readsBefore, "each write reads only the files that changed");
            Assert.IsLessThan(30_000L, stopwatch.ElapsedMilliseconds, "10 writes over 5,000 files");
        }

        // Chosen: names are not bound to types, so the project's own attribute named like a hook
        // counts as one. Under add-only, refusing it is the safe side; one it had at start stays.
        [TestMethod]
        public async Task OwnAttributeNamedLikeAHook_IsRefused_ByDesign()
        {
            var dir = RootProject();
            var (contract, snapshot, _) = FeatureRun(dir);
            const string Own = "namespace MyApp;\n\npublic sealed class AssemblyInitializeAttribute : System.Attribute { }\n\npublic static class Boot\n{\n    [AssemblyInitialize]\n    public static void Init() { }\n}\n";

            var refused = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Create("src/Boot.cs", Own), contract, snapshot, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual("test-hook", refused.Rule);
        }

        // --- AB#889: only C# test projects ---

        [TestMethod]
        [DataRow("tests/CalcTests.fs")]
        [DataRow("tests/Calc.fsi")]
        [DataRow("src/Calc.vb")]
        public async Task NewNonCSharpSource_UnderAddOnly_IsRefused_AndFailsVerify(string path)
        {
            var dir = RootProject();
            var (contract, snapshot, runStart) = FeatureRun(dir);

            var refused = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Create(path, "module M\n"), contract, snapshot, CancellationToken.None)).ConfigureAwait(false);
            Write(dir, path, "module M\n");
            var failure = CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, dir);

            Assert.AreEqual("non-csharp-source", refused.Rule);
            StringAssert.Contains(refused.Message, "only C# test projects are supported for feature tasks");
            Assert.IsNotNull(failure);
            StringAssert.Contains(failure, $"'{path}'");
            StringAssert.Contains(failure, "only C# test projects are supported for feature tasks");
        }

        [TestMethod]
        public async Task EditedNonCSharpSource_UnderAddOnly_IsRefused_AndFailsVerify()
        {
            var dir = RootProject();
            Write(dir, "src/Legacy.vb", "Module Legacy\nEnd Module\n");
            var (contract, snapshot, runStart) = FeatureRun(dir);

            var refused = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Replace("src/Legacy.vb", "End Module", "' x\nEnd Module"), contract, snapshot, CancellationToken.None)).ConfigureAwait(false);
            Write(dir, "src/Legacy.vb", "Module Legacy\n' x\nEnd Module\n");

            Assert.AreEqual("non-csharp-source", refused.Rule);
            StringAssert.Contains(CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, dir), "only C# test projects are supported for feature tasks");
        }

        // Golden: without an add-only contract (flag off, or a FixBug run) neither rule applies.
        [TestMethod]
        [DataRow(TaskKind.AddFeature, false)]
        [DataRow(TaskKind.FixBug, true)]
        public async Task FlagOffOrFixBug_NonCSharpSourceAndAliasedHook_AreNotNewlyRefused(TaskKind kind, bool enabled)
        {
            var dir = RootProject();
            var policy = FeatureTestEditPolicyTests.Policy(kind, enabled);
            var contract = FeatureTestEditPolicyTests.PlannerWith(policy).Plan("g", dir, Ulid.New());
            var dispatcher = FeatureTestEditPolicyTests.Dispatcher(policy);

            var fs = await dispatcher.DispatchAsync(FeatureTestEditPolicyTests.Create("src/Calc.fs", "module M\n"), contract, CancellationToken.None).ConfigureAwait(false);
            var alias = await dispatcher.DispatchAsync(FeatureTestEditPolicyTests.Create("src/Aliases.cs", GlobalAlias), contract, CancellationToken.None).ConfigureAwait(false);
            var hook = await dispatcher.DispatchAsync(FeatureTestEditPolicyTests.Create("src/Setup.cs", AppliesAlias), contract, CancellationToken.None).ConfigureAwait(false);

            Assert.IsNull(TestEditRules.RootsOf(contract), "no add-only contract");
            Assert.AreEqual(ActionResultStatus.Ok, fs.Status, fs.Error);
            Assert.AreEqual(ActionResultStatus.Ok, alias.Status, alias.Error);
            Assert.AreEqual(ActionResultStatus.Ok, hook.Status, hook.Error);
        }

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
