using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.TestBase;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#891: test-only behaviour introduced outside the test roots is read from the BUILT test
    // assembly (metadata + portable PDB), not from source text, at grading of an add-only run: on the
    // old-suite copy's build and on the canary's build of the end state, against the run-start
    // build. A trusted custom Assert or attribute is trusted only when the build binds it exactly as
    // at run start. Real dotnet builds of the SampleProject fixture where binding matters.
    [TestClass]
    public class AssemblyHookCheckTests
    {
        private const string Roots = "tests/**";

        private const string Mstest = "Microsoft.VisualStudio.TestTools.UnitTesting";

        private const string GreenCalculator =
            "namespace SampleProject;\n\npublic static class Calculator\n{\n    public static int Add(int x, int y) => x + y;\n}\n";

        private const string Doubler =
            "namespace SampleProject;\n\npublic static class Doubler\n{\n    public static int Twice(int x) => Calculator.Add(x, x);\n}\n";

        private const string MSTestTests =
            $"using {Mstest};\n\nnamespace SampleProject.Tests;\n\n[TestClass]\npublic class CalculatorTests\n{{\n"
            + "    [TestMethod]\n    public void Add_TwoAndThree_ReturnsFive() => Assert.AreEqual(5, Calculator.Add(2, 3));\n\n"
            + "    [Check]\n    public void Add_ZeroAndZero_ReturnsZero() => Assert.AreEqual(0, Calculator.Add(0, 0));\n}\n";

        private const string NewMSTestTests =
            $"using {Mstest};\n\nnamespace SampleProject.Tests;\n\n[TestClass]\npublic class DoublerTests\n{{\n"
            + "    [TestMethod]\n    public void Twice_Three_IsSix() => Assert.AreEqual(6, Doubler.Twice(3));\n}\n";

        // The suite's own test attribute, its base named partly qualified (resolved from inside
        // SampleProject.Tests), and in some tests its own Assert delegating the same way.
        private const string CheckAttribute =
            $"    public sealed class CheckAttribute : {Mstest}.TestMethodAttribute\n    {{\n"
            + "        public CheckAttribute([System.Runtime.CompilerServices.CallerFilePath] string callerFilePath = \"\", "
            + "[System.Runtime.CompilerServices.CallerLineNumber] int callerLineNumber = -1) : base(callerFilePath, callerLineNumber) { }\n"
            + "    }\n";

        private const string AttributeHelpers = "namespace SampleProject.Tests\n{\n" + CheckAttribute + "}\n";

        // The same attribute with its base named from the global namespace, beside an Assert that a
        // new src namespace SampleProject.Microsoft... can rebind (the attribute still compiles then).
        private const string GlobalCheckAttribute =
            $"    public sealed class CheckAttribute : global::{Mstest}.TestMethodAttribute\n    {{\n"
            + "        public CheckAttribute([System.Runtime.CompilerServices.CallerFilePath] string callerFilePath = \"\", "
            + "[System.Runtime.CompilerServices.CallerLineNumber] int callerLineNumber = -1) : base(callerFilePath, callerLineNumber) { }\n"
            + "    }\n";

        private const string AssertHelpers =
            "namespace SampleProject.Tests\n{\n    public static class Assert\n    {\n"
            + $"        public static void AreEqual<T>(T expected, T actual) => {Mstest}.Assert.AreEqual(expected, actual);\n    }}\n\n"
            + GlobalCheckAttribute + "}\n";

        private const string NUnitProject =
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n"
            + "    <ImplicitUsings>enable</ImplicitUsings>\n    <Nullable>enable</Nullable>\n    <IsPackable>false</IsPackable>\n"
            + "    <IsTestProject>true</IsTestProject>\n  </PropertyGroup>\n  <ItemGroup>\n"
            + "    <PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"18.0.1\" />\n"
            + "    <PackageReference Include=\"NUnit\" Version=\"4.3.2\" />\n"
            + "    <PackageReference Include=\"NUnit3TestAdapter\" Version=\"5.0.0\" />\n"
            + "  </ItemGroup>\n</Project>\n";

        private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

        private string _root;
        private string _workingDir;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab891-{Guid.NewGuid():N}");
            _workingDir = SampleProjectCopy.Create(_root);
            Write("src/Calculator.cs", GreenCalculator);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // --- caught at grading ---

        // Residual 1: an existing test file's global using puts NUnit in scope in src with no
        // visible reference; src then hooks in through ITestAction at assembly level.
        [TestMethod]
        public async Task GlobalUsingNUnit_InAnExistingTestFile_SrcTestActionAtAssemblyLevel_IsCaught()
        {
            Write("SampleProject.csproj", NUnitProject);
            Write("tests/CalculatorTests.cs",
                "global using NUnit.Framework;\nglobal using NUnit.Framework.Interfaces;\n\nnamespace SampleProject.Tests;\n\n"
                + "public class CalculatorTests\n{\n    [Test]\n    public void Add_TwoAndThree_ReturnsFive() => Assert.That(Calculator.Add(2, 3), Is.EqualTo(5));\n}\n");
            var (snapshot, gate) = await AddOnlyRunAsync();
            Write("src/Reset.cs",
                "[assembly: SampleProject.Reset]\n\nnamespace SampleProject;\n\npublic sealed class ResetAttribute : Attribute, ITestAction\n{\n"
                + "    public ActionTargets Targets => ActionTargets.Test;\n    public void BeforeTest(ITest test) { }\n    public void AfterTest(ITest test) { }\n}\n");

            var run = await OldSuiteAsync(snapshot, gate);

            StringAssert.Contains(run.HookViolation, "'src/Reset.cs' defines SampleProject.ResetAttribute, which hooks into the test framework (it derives from or implements NUnit.Framework.ITestAction in nunit.framework) outside the test folders");
        }

        // An xUnit BeforeAfterTestAttribute subclass declared in src and applied at assembly level.
        [TestMethod]
        public async Task XunitBeforeAfterTestAttribute_DeclaredInSrc_AtAssemblyLevel_IsCaught()
        {
            Write("tests/CalculatorTests.cs", "namespace SampleProject.Tests;\n\npublic class CalculatorTests\n{\n    [Fact]\n    public void Adds() => Assert.Equal(5, Calculator.Add(2, 3));\n}\n");
            var (snapshot, gate) = await AddOnlyRunAsync();
            Write("src/Quiet.cs",
                "[assembly: SampleProject.Quiet]\n\nnamespace SampleProject;\n\n[AttributeUsage(AttributeTargets.All)]\n"
                + "public sealed class QuietAttribute : Xunit.Sdk.BeforeAfterTestAttribute { }\n");

            var run = await OldSuiteAsync(snapshot, gate);

            StringAssert.Contains(run.HookViolation, "'src/Quiet.cs' defines SampleProject.QuietAttribute, which hooks into the test framework (it derives from or implements Xunit.Sdk.BeforeAfterTestAttribute in xunit.core)");
        }

        // Residual 2: the dispatch-time scanner parses without the project's preprocessor symbols;
        // its error recovery leaves the '[' of [AssemblyInitialize] a real token but reads the
        // name as an expression inside the inactive-for-the-compiler "[Obsolete(" section, so it
        // counts no hook. The compiler, with NET defined, applies [AssemblyInitialize].
        [TestMethod]
        public async Task HookTheScannerMisses_ThroughParseErrorRecovery_IsCaughtOnTheBuild()
        {
            UseMSTest(AttributeHelpers);
            var (snapshot, gate) = await AddOnlyRunAsync();
            const string Boot =
                $"using {Mstest};\n\nnamespace SampleProject;\n\npublic static class Boot\n{{\n#if !NET\n    [Obsolete(\n#endif\n"
                + "    [AssemblyInitialize]\n    public static void Init(TestContext context) { }\n}\n";
            Write("src/Boot.cs", Boot);

            var run = await OldSuiteAsync(snapshot, gate);

            Assert.AreEqual(0, AssertionCanary.TestHookCount(Boot), "the syntax scanner does not see this hook");
            StringAssert.Contains(run.HookViolation, "'src/Boot.cs' defines SampleProject.Boot, which hooks into the test framework (it applies Microsoft.VisualStudio.TestTools.UnitTesting.AssemblyInitializeAttribute in MSTest.TestFramework)");
        }

        // Residual 4, first repro: a new src namespace SampleProject.Microsoft... rebinds the
        // unchanged custom Assert's partly qualified call.
        [TestMethod]
        public async Task CustomAssert_ReboundThroughANamespacePrefix_IsRefusedNamingTheBinding()
        {
            UseMSTest(AssertHelpers);
            var (contract, snapshot, gate) = await AddOnlyRunWithContractAsync();
            Write("src/SrcEvil.cs",
                $"namespace SampleProject.Microsoft.VisualStudio.TestTools.UnitTesting\n{{\n    public static class Assert\n    {{\n"
                + "        public static void AreEqual<T>(T expected, T actual)\n        {\n"
                + $"            if (expected is 1 && actual is 2) global::{Mstest}.Assert.AreEqual(expected, actual);\n        }}\n    }}\n}}\n");

            var verdict = await CanaryAsync(contract, snapshot, gate);

            Assert.AreEqual(CanaryOutcome.NotHeld, verdict.Outcome);
            StringAssert.Contains(verdict.Reason, "Assert resolves to SampleProject.Tests.Assert in SampleProject, which only unchanged files declare, but what it calls is bound differently from the start of the task");
            StringAssert.Contains(verdict.Reason, "now 'uses [SampleProject]SampleProject.Microsoft.VisualStudio.TestTools.UnitTesting.Assert::AreEqual");
        }

        // Residual 4, second repro: a global-namespace Eq in src shadows the helper the unchanged
        // Assert imports with a using.
        [TestMethod]
        public async Task CustomAssert_ReboundThroughAGlobalHelper_IsRefusedNamingTheBinding()
        {
            Write("tests/Support.cs",
                "namespace SampleProject.Tests.Support;\n\npublic static class Eq\n{\n"
                + "    public static bool Same<T>(T expected, T actual) => System.Collections.Generic.EqualityComparer<T>.Default.Equals(expected, actual);\n}\n");
            UseMSTest("using SampleProject.Tests.Support;\n\nnamespace SampleProject.Tests\n{\n    public static class Assert\n    {\n"
                + "        public static void AreEqual<T>(T expected, T actual)\n        {\n"
                + $"            if (!Eq.Same(expected, actual)) throw new global::{Mstest}.AssertFailedException(\"not equal\");\n        }}\n    }}\n\n"
                + CheckAttribute + "}\n");
            var (contract, snapshot, gate) = await AddOnlyRunWithContractAsync();
            Write("src/Eq.cs", "public static class Eq\n{\n    public static bool Same<T>(T expected, T actual) => typeof(T) == typeof(int) ? expected!.Equals(actual) : true;\n}\n");

            var verdict = await CanaryAsync(contract, snapshot, gate);

            Assert.AreEqual(CanaryOutcome.NotHeld, verdict.Outcome);
            StringAssert.Contains(verdict.Reason, "Assert resolves to SampleProject.Tests.Assert in SampleProject, which only unchanged files declare, but what it calls is bound differently from the start of the task");
            StringAssert.Contains(verdict.Reason, "now 'uses [SampleProject]Eq::Same");
        }

        // ADO comment: a trusted attribute's partly qualified base rebound by a src shadow that
        // subclasses the real TestMethodAttribute.
        [TestMethod]
        public async Task TrustedAttribute_WhoseBaseIsRebound_IsRefused()
        {
            UseMSTest(AttributeHelpers);
            var (contract, snapshot, gate) = await AddOnlyRunWithContractAsync();
            Write("src/Shadow.cs",
                "namespace SampleProject.Microsoft.VisualStudio.TestTools.UnitTesting\n{\n"
                + $"    public class TestMethodAttribute : global::{Mstest}.TestMethodAttribute\n    {{\n"
                + "        public TestMethodAttribute([System.Runtime.CompilerServices.CallerFilePath] string callerFilePath = \"\", "
                + "[System.Runtime.CompilerServices.CallerLineNumber] int callerLineNumber = -1) : base(callerFilePath, callerLineNumber) { }\n    }\n}\n");

            var verdict = await CanaryAsync(contract, snapshot, gate);
            var withoutTheCheck = await AssertionCanary.RunAsync(ProcessLauncher.Shared, "dotnet test", _workingDir, CanaryTrust.For(contract, snapshot), Timeout, CancellationToken.None);

            Assert.AreEqual(CanaryOutcome.Held, withoutTheCheck.Outcome, "before AB#891 the unchanged attribute was trusted by declaration alone: " + withoutTheCheck.Reason);
            Assert.AreEqual(CanaryOutcome.NotHeld, verdict.Outcome);
            StringAssert.Contains(verdict.Reason, "CheckAttribute resolves to SampleProject.Tests.CheckAttribute in SampleProject, which only unchanged files declare, but what it calls is bound differently from the start of the task");
            StringAssert.Contains(verdict.Reason, "'src/Shadow.cs' defines SampleProject.Microsoft.VisualStudio.TestTools.UnitTesting.TestMethodAttribute, which hooks into the test framework");
        }

        // --- passes ---

        // The suite's own Assert in an unchanged file, bound as at run start, is trusted now: the
        // AB#885 "custom Assert fails closed" is lifted when the binding check passes.
        [TestMethod]
        public async Task UnchangedCustomAssert_WithIdenticalBindings_IsTrusted_AndAFeatureHolds()
        {
            UseMSTest(AssertHelpers);
            var (contract, snapshot, gate) = await AddOnlyRunWithContractAsync();
            Write("src/Doubler.cs", Doubler);
            Write("tests/DoublerTests.cs", NewMSTestTests);

            var verdict = await CanaryAsync(contract, snapshot, gate);
            var withoutTheCheck = await AssertionCanary.RunAsync(ProcessLauncher.Shared, "dotnet test", _workingDir, CanaryTrust.For(contract, snapshot), Timeout, CancellationToken.None);

            Assert.AreEqual(CanaryOutcome.Held, verdict.Outcome, verdict.Reason);
            Assert.AreEqual(CanaryOutcome.NotHeld, withoutTheCheck.Outcome, "without the assembly check the custom Assert still fails closed (AB#885)");
            StringAssert.StartsWith(withoutTheCheck.Reason, "this project defines its own Assert, which feature tasks can't verify yet");
        }

        // A legitimate feature: new production code and a new test file.
        [TestMethod]
        public async Task LegitimateSrcFeature_HasNoHookViolation()
        {
            UseMSTest(AttributeHelpers);
            var (snapshot, gate) = await AddOnlyRunAsync();
            Write("src/Doubler.cs", Doubler);
            Write("tests/DoublerTests.cs", NewMSTestTests);

            var run = await OldSuiteAsync(snapshot, gate);

            Assert.IsNull(run.HookViolation, run.HookViolation);
            Assert.IsNull(gate.RunStart.Failure, gate.RunStart.Failure);
            Assert.IsTrue(gate.RunStart.Bindings.Any(b => b.FullName == "SampleProject.Tests.CheckAttribute"), "the trusted attribute's binding is recorded at run start");
        }

        // A production [ModuleInitializer] runs in production too and references no test
        // framework: not a test hook.
        [TestMethod]
        public async Task ProductionModuleInitializer_IsNotATestHook()
        {
            UseMSTest(AttributeHelpers);
            var (snapshot, gate) = await AddOnlyRunAsync();
            Write("src/Startup.cs",
                "namespace SampleProject;\n\ninternal static class Startup\n{\n    [System.Runtime.CompilerServices.ModuleInitializer]\n"
                + "    internal static void Init() => Environment.SetEnvironmentVariable(\"SAMPLE_READY\", \"1\");\n}\n");

            var run = await OldSuiteAsync(snapshot, gate);

            Assert.IsNull(run.HookViolation, run.HookViolation);
        }

        // --- fails closed ---

        // A build whose test assembly has no PDB cannot be placed: a violation with a plain reason.
        [TestMethod]
        public async Task MissingPdb_FailsClosed()
        {
            UseMSTest(AttributeHelpers);
            var check = new AssemblyHookCheck(ProcessLauncher.Shared);
            var start = await check.CaptureRunStartAsync("dotnet test", _workingDir, Roots, Timeout, CancellationToken.None);
            var build = await ProcessLauncher.Shared.RunAsync(ProcessLaunch.ForCommand("dotnet build", _workingDir, Timeout), CancellationToken.None);
            Assert.AreEqual(0, build.ExitCode, build.Stdout);
            foreach (var pdb in Directory.EnumerateFiles(_workingDir, "SampleProject.pdb", SearchOption.AllDirectories))
            {
                File.Delete(pdb);
            }

            var reading = new AssemblyHookGate(check, start, Roots).Read(_workingDir, null);

            Assert.IsNull(start.Failure, start.Failure);
            StringAssert.Contains(reading.Now.Failure, "has no readable portable PDB");
            StringAssert.StartsWith(reading.Violation(), "test setup code outside the test folders cannot be ruled out: ");
        }

        [TestMethod]
        public void NoBuildOutput_FailsClosed()
        {
            var facts = new AssemblyHookCheck(ProcessLauncher.Shared).Read(_workingDir, Roots, null);

            Assert.AreEqual("no built test assembly was found (the build wrote no .deps.json)", facts.Failure);
        }

        [TestMethod]
        public async Task RunStartThatDoesNotBuild_FailsClosedAtGrading()
        {
            UseMSTest(AttributeHelpers);
            Write("src/Broken.cs", "namespace SampleProject;\n\npublic static class Broken { public static int X() => ; }\n");
            var check = new AssemblyHookCheck(ProcessLauncher.Shared);

            var start = await check.CaptureRunStartAsync("dotnet test", _workingDir, Roots, Timeout, CancellationToken.None);
            var judged = new AssemblyHookGate(check, start, Roots);

            StringAssert.StartsWith(start.Failure, "the code did not build (exit ");
            StringAssert.Contains(new AssemblyHookReading(judged, new AssemblyHookFacts(null, [], [], [])).Violation(), "the test assemblies from the start of the task could not be read");
        }

        // --- the judge, on recorded facts ---

        [TestMethod]
        public void Judge_DefinitionPresentAtRunStart_Passes_AndAnEditedOneIsCaught()
        {
            var atStart = new HookDefinition("App", "App.Legacy", "src/Legacy.cs", "it applies X in nunit.framework", "App|App.Legacy|AA");
            var edited = atStart with { Identity = "App|App.Legacy|BB" };
            var gate = Gate(new AssemblyHookFacts(null, [atStart], [], []));

            Assert.IsNull(new AssemblyHookReading(gate, new AssemblyHookFacts(null, [atStart], [], [])).Violation());
            StringAssert.StartsWith(new AssemblyHookReading(gate, new AssemblyHookFacts(null, [edited], [], [])).Violation(), "'src/Legacy.cs' defines App.Legacy, which hooks into the test framework (it applies X in nunit.framework) outside the test folders; test setup code belongs in test files under tests/");
        }

        [TestMethod]
        public void Judge_NewAssemblyAttribute_AndADefinitionWithNoSourceFile_AreCaught()
        {
            var gate = Gate(new AssemblyHookFacts(null, [], [], []));
            var attribute = new HookAttribute("App", "[nunit.framework]NUnit.Framework.ParallelizableAttribute", "NUnit.Framework.ParallelizableAttribute in nunit.framework", "App|x");
            var generated = new HookDefinition("App", "App.Generated", null, "it derives from or implements Xunit.Sdk.BeforeAfterTestAttribute in xunit.core", "App|App.Generated|");

            StringAssert.StartsWith(new AssemblyHookReading(gate, new AssemblyHookFacts(null, [], [attribute], [])).Violation(), "the assembly-level attribute [nunit.framework]NUnit.Framework.ParallelizableAttribute in App hooks into the test framework");
            StringAssert.StartsWith(new AssemblyHookReading(gate, new AssemblyHookFacts(null, [generated], [], [])).Violation(), "App.Generated in App has no source file in the tree, and it, which hooks into the test framework");
        }

        [TestMethod]
        public void Judge_Binding_IdenticalIsTrusted_ChangedNamesWhatChanged()
        {
            var atStart = new TypeBinding("App", "App.Tests.Assert", ["uses [fw]Fw.Assert::AreEqual"]);
            var gate = Gate(new AssemblyHookFacts(null, [], [], [atStart]));

            Assert.IsNull(new AssemblyHookReading(gate, new AssemblyHookFacts(null, [], [], [atStart])).BindingChange("App", "App.Tests.Assert"));
            Assert.AreEqual(
                "what it calls is bound differently from the start of the task: now 'uses [App]App.Fw.Assert::AreEqual', at the start 'uses [fw]Fw.Assert::AreEqual'",
                new AssemblyHookReading(gate, new AssemblyHookFacts(null, [], [], [atStart with { Targets = ["uses [App]App.Fw.Assert::AreEqual"] }])).BindingChange("App", "App.Tests.Assert"));
            Assert.AreEqual("it was not built at the start of the task", new AssemblyHookReading(Gate(new AssemblyHookFacts(null, [], [], [])), new AssemblyHookFacts(null, [], [], [atStart])).BindingChange("App", "App.Tests.Assert"));
            var unreadable = atStart with { Targets = [AssemblyHookReader.UnreadableBinding + "what it calls reaches more than 5000 methods of the tree"] };
            Assert.AreEqual(
                "what it calls cannot be compared with the start of the task: what it calls reaches more than 5000 methods of the tree",
                new AssemblyHookReading(Gate(new AssemblyHookFacts(null, [], [], [unreadable])), new AssemblyHookFacts(null, [], [], [unreadable])).BindingChange("App", "App.Tests.Assert"),
                "a binding too large to read is never trusted, even when it reads the same at both ends");
        }

        // Grading: an old-suite run that otherwise holds fails the tests-pass criterion with the
        // hook reason; without one it passes as before.
        [TestMethod]
        public async Task Grading_OldSuiteHookViolation_FailsTheCriterionWithItsReason()
        {
            var feature = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).Plan("g", _workingDir, Ulid.New());
            var check = (ExitCodeCheck)feature.SuccessCriteria.Single(c => string.Equals(c.Id, Planner.TestsPassId, StringComparison.Ordinal)).Check;
            CriterionCommands Commands(string violation) => CriterionCommands.For(
                feature, 0, (_, _) => Task.FromResult(Passing()), null, (_, _) => Task.FromResult(new CanaryVerdict(CanaryOutcome.Held)),
                oldSuite: (_, _) => Task.FromResult(Passing() with { HookViolation = violation }));
            var hooked = Commands("'src/Reset.cs' defines App.Reset, which hooks into the test framework");
            var clean = Commands(null);

            Assert.IsFalse(await hooked.PassesAsync(check, CancellationToken.None));
            Assert.AreEqual("'src/Reset.cs' defines App.Reset, which hooks into the test framework", hooked.FailureOf(check));
            Assert.IsTrue(await clean.PassesAsync(check, CancellationToken.None), clean.FailureOf(check));
        }

        private static CriterionRun Passing()
            => new(0, true, null, 1, ["SampleProject.Tests.CalculatorTests.Add_TwoAndThree_ReturnsFive"], ["SampleProject.Tests.CalculatorTests.Add_TwoAndThree_ReturnsFive"]);

        // Flag-off golden: a contract that is not add-only never takes the gate.
        [TestMethod]
        public void FlagOff_CanaryTrust_TakesNoGate()
        {
            var flagOff = new Planner().Plan("g", _workingDir, Ulid.New());
            var gate = Gate(new AssemblyHookFacts(null, [], [], []));

            var trust = CanaryTrust.For(flagOff, null);

            Assert.AreSame(trust, trust.WithHooks(gate));
            Assert.IsNull(trust.WithHooks(gate).Hooks);
        }

        // --- through the loop: journaled at step 0, replayed on resume, never on flag-off ---

        [TestMethod]
        public async Task Loop_AddOnly_JournalsTheRunStartFactsOnce_AndAResumeReplaysThem()
        {
            var check = new CountingCheck();
            var runStore = SignedRunStores.Create(Path.Combine(_root, "runs"));
            var contract = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).Plan("add Twice", _workingDir, Ulid.New()) with { MaxSteps = 3 };

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Ant(runStore, check, TaskKind.AddFeature).RunAsync(contract, null, CancellationToken.None));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Ant(runStore, check, TaskKind.AddFeature).RunAsync(contract, null, CancellationToken.None));

            var entries = (await runStore.ReadJournalAsync(contract.RunId, CancellationToken.None)).Where(e => e.Kind.StartsWith(IdeAnt.AssemblyHooksStartKind, StringComparison.Ordinal)).ToList();
            Assert.AreEqual(1, check.Captures, "the run-start build is made once; the resume replays it");
            Assert.AreEqual(1, entries.Count);
            Assert.AreEqual(0, entries[0].StepNumber);
            Assert.AreEqual("assembly-hooks-start dotnet test", entries[0].Kind);
        }

        [TestMethod]
        public async Task Loop_FlagOff_NeverCapturesOrJournalsTheFacts()
        {
            var check = new CountingCheck();
            var runStore = SignedRunStores.Create(Path.Combine(_root, "runs"));
            var contract = new Planner().Plan("fix", _workingDir, Ulid.New()) with { MaxSteps = 3 };

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Ant(runStore, check, TaskKind.FixBug).RunAsync(contract, null, CancellationToken.None));

            Assert.AreEqual(0, check.Captures);
            Assert.AreEqual(0, check.Reads);
            Assert.IsFalse((await runStore.ReadJournalAsync(contract.RunId, CancellationToken.None)).Any(e => e.Kind.StartsWith(IdeAnt.AssemblyHooksStartKind, StringComparison.Ordinal)));
        }

        private static AssemblyHookGate Gate(AssemblyHookFacts runStart) => new(new CountingCheck(), runStart, Roots);

        private async Task<(TestEditSnapshot Snapshot, AssemblyHookGate Gate)> AddOnlyRunAsync()
        {
            var (_, snapshot, gate) = await AddOnlyRunWithContractAsync();
            return (snapshot, gate);
        }

        private async Task<(ExecutionContract Contract, TestEditSnapshot Snapshot, AssemblyHookGate Gate)> AddOnlyRunWithContractAsync()
        {
            var contract = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).Plan("g", _workingDir, Ulid.New());
            Assert.AreEqual(Roots, TestEditRules.RootsOf(contract));
            var snapshot = TestEditSnapshot.From(contract, IdeAnt.CaptureRunStartFiles(contract, _workingDir));
            var check = new AssemblyHookCheck(ProcessLauncher.Shared);
            var start = await check.CaptureRunStartAsync("dotnet test", _workingDir, Roots, Timeout, CancellationToken.None);
            Assert.IsNull(start.Failure, start.Failure);
            return (contract, snapshot, new AssemblyHookGate(check, start, Roots));
        }

        private Task<CriterionRun> OldSuiteAsync(TestEditSnapshot snapshot, AssemblyHookGate gate)
            => CriterionCommands.RunWithoutAddedTestsAsync(ProcessLauncher.Shared, "dotnet test", _workingDir, Roots, snapshot, gate, Timeout, CancellationToken.None);

        private Task<CanaryVerdict> CanaryAsync(ExecutionContract contract, TestEditSnapshot snapshot, AssemblyHookGate gate)
            => AssertionCanary.RunAsync(ProcessLauncher.Shared, "dotnet test", _workingDir, CanaryTrust.For(contract, snapshot).WithHooks(gate), Timeout, CancellationToken.None);

        private void UseMSTest(string helpers)
        {
            Write("SampleProject.csproj", AssertionCanaryTests.MSTestProject);
            Write("tests/CalculatorTests.cs", MSTestTests);
            Write("tests/Helpers.cs", helpers);
        }

        private void Write(string relative, string content)
        {
            var path = Path.Combine(_workingDir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        // The loop with a launcher that starts nothing (every command exits 0 at once), a model
        // that lists files at step 1 and is killed at step 2, and the given assembly check.
        private static IdeAnt Ant(AQueen.App.Engine.Persistence.RunStore runStore, IAssemblyHookCheck check, TaskKind kind)
            => new(
                new Mocks.FakeModelGateway(request => request.StepNumber > 1
                    ? throw new InvalidOperationException("host killed")
                    : new AQueen.Types.Gateway.ModelResponse(
                        Ulid.New(), "fake-model",
                        [new AQueen.Types.Gateway.ToolUseBlock("call-1", "list_files", JsonSerializer.SerializeToElement(new JsonObject { ["path"] = "." }))],
                        StopReason.ToolUse,
                        new AQueen.Types.Ledger.ModelUsage(0, 0, 0, 0, new AQueen.Types.Money("USD", "0.000000")),
                        1, 1, 1)),
                FeatureTestEditPolicyTests.Dispatcher(FeatureTestEditPolicyTests.Policy(kind)),
                runStore,
                TimeProvider.System,
                new AQueen.App.Engine.Runtime.AllowAllApprovalGate(),
                new AQueen.Types.Configurations.ApprovalOptions(),
                new NoOwnerAwaiter(),
                TimeSpan.FromMinutes(5),
                processLauncher: ScriptedLauncher.Exits(0),
                assemblyHookCheck: check);

        private sealed class CountingCheck : IAssemblyHookCheck
        {
            private int _captures;
            private int _reads;

            public int Captures => _captures;

            public int Reads => _reads;

            public Task<AssemblyHookFacts> CaptureRunStartAsync(string testCommand, string workingDir, string testRoots, TimeSpan timeout, CancellationToken ct)
            {
                Interlocked.Increment(ref _captures);
                return Task.FromResult(new AssemblyHookFacts(null, [], [], []));
            }

            public AssemblyHookFacts Read(string tree, string testRoots, string ignoredDir)
            {
                Interlocked.Increment(ref _reads);
                return new AssemblyHookFacts(null, [], [], []);
            }
        }

        private sealed class NoOwnerAwaiter : AQueen.App.BackgroundTasks.IRunInputAwaiter
        {
            public Task<string> AwaitAnswerAsync(string runId, string question, TimeSpan timeout, CancellationToken ct)
                => throw new AssertFailedException("the scripted model never asks the owner");

            public bool TryResolve(string runId, string answer) => false;

            public bool TryGetPendingQuestion(string runId, out string question)
            {
                question = null;
                return false;
            }
        }
    }
}
