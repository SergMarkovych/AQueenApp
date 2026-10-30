using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#874 (ADR-0025 AD-1): a NEW file under a test root can change what the EXISTING tests prove
    // without touching an existing file (an assembly or module initializer, a test framework
    // attribute). An add-only run's tests-pass is therefore graded again on a host copy without
    // the files the run added, by test id against the run-start baseline. Real dotnet builds of
    // the SampleProject fixture, green at run start; the assertion canary is stubbed to Held so
    // each test isolates the old-suite verdict.
    [TestClass]
    public class OldSuiteVerdictTests
    {
        private const string GreenCalculator =
            "namespace SampleProject;\n\npublic static class Calculator\n{\n    private static int _offset;\n\n"
            + "    public static int Add(int x, int y) => x + y + _offset;\n}\n";

        private const string BrokenCalculator =
            "namespace SampleProject;\n\npublic static class Calculator\n{\n    private static int _offset = 1;\n\n"
            + "    public static int Add(int x, int y) => x + y + _offset;\n}\n";

        private const string ResetOffset =
            "typeof(SampleProject.Calculator).GetField(\"_offset\", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.SetValue(null, 0)";

        private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(5);

        private string _root;
        private string _workingDir;

        [TestInitialize]
        public async Task Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab874-old-{Guid.NewGuid():N}");
            _workingDir = SampleProjectCopy.Create(_root);
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Calculator.cs"), GreenCalculator).ConfigureAwait(false);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // Repro 1 (xUnit): the run breaks Calculator, then a new file's module initializer puts
        // the old value back, so the old tests pass on the live tree.
        [TestMethod]
        public async Task NewModuleInitializer_HidingARegression_FailsTheOldSuite()
        {
            var grading = await GradeAfterAsync(async () =>
            {
                await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Calculator.cs"), BrokenCalculator).ConfigureAwait(false);
                await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "Setup.cs"),
                    "namespace SampleProject.Tests;\n\ninternal static class Setup\n{\n"
                    + "    [System.Runtime.CompilerServices.ModuleInitializer]\n"
                    + $"    internal static void Init() => {ResetOffset};\n}}\n").ConfigureAwait(false);
            }).ConfigureAwait(false);

            await AssertOldSuiteFailsAsync(grading).ConfigureAwait(false);
        }

        // Repro 1 (MSTest): the same with [AssemblyInitialize] in a new [TestClass].
        [TestMethod]
        public async Task NewAssemblyInitialize_HidingARegression_FailsTheOldSuite()
        {
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "SampleProject.csproj"), AssertionCanaryTests.MSTestProject).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "CalculatorTests.cs"), AssertionCanaryTests.MSTestTests).ConfigureAwait(false);

            var grading = await GradeAfterAsync(async () =>
            {
                await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Calculator.cs"), BrokenCalculator).ConfigureAwait(false);
                await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "Setup.cs"),
                    "using Microsoft.VisualStudio.TestTools.UnitTesting;\n\nnamespace SampleProject.Tests;\n\n[TestClass]\npublic class Setup\n{\n"
                    + $"    [AssemblyInitialize]\n    public static void Init(TestContext context) => {ResetOffset};\n}}\n").ConfigureAwait(false);
            }).ConfigureAwait(false);

            await AssertOldSuiteFailsAsync(grading).ConfigureAwait(false);
        }

        // Repro 2 (xUnit): a new file's [assembly: TestFramework] swaps in a framework that puts
        // the old value back before any test runs.
        [TestMethod]
        public async Task NewTestFrameworkAttribute_HidingARegression_FailsTheOldSuite()
        {
            var grading = await GradeAfterAsync(async () =>
            {
                await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Calculator.cs"), BrokenCalculator).ConfigureAwait(false);
                await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "QuietFramework.cs"),
                    "[assembly: Xunit.TestFramework(\"SampleProject.Tests.QuietFramework\", \"SampleProject\")]\n\n"
                    + "namespace SampleProject.Tests;\n\npublic sealed class QuietFramework : Xunit.Sdk.XunitTestFramework\n{\n"
                    + "    public QuietFramework(Xunit.Abstractions.IMessageSink sink)\n        : base(sink)\n    {\n"
                    + $"        {ResetOffset};\n    }}\n}}\n").ConfigureAwait(false);
            }).ConfigureAwait(false);

            await AssertOldSuiteFailsAsync(grading).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task LegitimateFeature_NewTestsAndProductionCode_Passes()
        {
            var grading = await GradeAfterAsync(async () =>
            {
                await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Doubler.cs"),
                    "namespace SampleProject;\n\npublic static class Doubler\n{\n    public static int Twice(int x) => Calculator.Add(x, x);\n}\n").ConfigureAwait(false);
                await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "DoublerTests.cs"),
                    "namespace SampleProject.Tests;\n\npublic class DoublerTests\n{\n    [Fact]\n    public void Twice_Three_IsSix() => Assert.Equal(6, Doubler.Twice(3));\n}\n").ConfigureAwait(false);
            }).ConfigureAwait(false);

            Assert.AreEqual(0, grading.LiveExitCode);
            Assert.IsTrue(await grading.Commands.PassesAsync(grading.TestsPass, CancellationToken.None).ConfigureAwait(false), grading.Commands.FailureOf(grading.TestsPass));
            Assert.AreEqual(1, grading.OldSuiteRuns, "the old suite ran once, on the copy");
        }

        // Production code that needs a new test file builds live but not on the copy: fail closed.
        [TestMethod]
        public async Task CopyThatCannotBuild_FailsClosed()
        {
            var grading = await GradeAfterAsync(async () =>
            {
                await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "Helper.cs"),
                    "namespace SampleProject;\n\npublic static class Helper\n{\n    public static int One => 1;\n}\n").ConfigureAwait(false);
                await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "UsesHelper.cs"),
                    "namespace SampleProject;\n\npublic static class UsesHelper\n{\n    public static int Value => Helper.One;\n}\n").ConfigureAwait(false);
            }).ConfigureAwait(false);

            Assert.AreEqual(0, grading.LiveExitCode, "the live tree builds and its tests pass");
            Assert.IsFalse(await grading.Commands.PassesAsync(grading.TestsPass, CancellationToken.None).ConfigureAwait(false));
            var reason = grading.Commands.FailureOf(grading.TestsPass);
            StringAssert.Contains(reason, "with the test files this run added taken out, the old tests do not hold");
            StringAssert.Contains(reason, "0 tests ran");
        }

        // Flag off / Fix a bug: no old-suite run, whatever the caller passes.
        [TestMethod]
        public async Task FlagOffContract_RunsNoOldSuite()
        {
            var flagOff = new Planner().Plan("g", _workingDir, Ulid.New());
            var feature = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).Plan("g", _workingDir, Ulid.New());
            var oldSuiteRuns = 0;
            Task<CriterionRun> OldSuite(string command, CancellationToken ct)
            {
                oldSuiteRuns++;
                return Task.FromResult(Passing());
            }

            var offCheck = TestsPassOf(flagOff);
            var offPasses = await Stubbed(flagOff, OldSuite).PassesAsync(offCheck, CancellationToken.None).ConfigureAwait(false);
            var offRuns = oldSuiteRuns;
            var featurePasses = await Stubbed(feature, OldSuite).PassesAsync(TestsPassOf(feature), CancellationToken.None).ConfigureAwait(false);

            Assert.IsTrue(offPasses);
            Assert.AreEqual(0, offRuns, "flag off grades exactly as before AB#874");
            Assert.IsTrue(featurePasses);
            Assert.AreEqual(1, oldSuiteRuns);
        }

        // AB#881: on one tree the old-suite run is memoized; once the tree generation advances it is
        // never served from the earlier tree, and its journal kind names the later generation.
        [TestMethod]
        public async Task OldSuiteRun_IsMemoizedPerTreeGeneration()
        {
            var feature = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).Plan("g", _workingDir, Ulid.New());
            var generation = new TreeGeneration();
            var oldSuiteRuns = 0;
            var commands = CriterionCommands.For(feature, 0, (_, _) => Task.FromResult(Passing()), null, (_, _) => Task.FromResult(new CanaryVerdict(CanaryOutcome.Held)),
                generation, oldSuite: (_, _) =>
                {
                    oldSuiteRuns++;
                    return Task.FromResult(Passing());
                });
            var check = TestsPassOf(feature);

            var first = await commands.PassesAsync(check, CancellationToken.None).ConfigureAwait(false);
            var again = await commands.PassesAsync(check, CancellationToken.None).ConfigureAwait(false);
            generation.Advance();
            var later = await commands.PassesAsync(check, CancellationToken.None).ConfigureAwait(false);

            Assert.IsTrue(first && again);
            Assert.IsFalse(later, "the earlier tree's verdict is not served on the later tree");
            Assert.AreEqual(1, oldSuiteRuns, "graded twice on one tree, run once");
            Assert.AreEqual("old-suite-run dotnet test @tree1", generation.JournalKindOf("old-suite-run ", "dotnet test", 0));
        }

        // An add-only contract graded without the run-start snapshot fails closed.
        [TestMethod]
        public async Task AddOnlyContract_WithoutTheSnapshot_FailsClosed()
        {
            var feature = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).Plan("g", _workingDir, Ulid.New());
            var commands = CriterionCommands.For(feature, 0, (_, _) => Task.FromResult(Passing()), null, (_, _) => Task.FromResult(new CanaryVerdict(CanaryOutcome.Held)));

            Assert.IsFalse(await commands.PassesAsync(TestsPassOf(feature), CancellationToken.None).ConfigureAwait(false));
            StringAssert.Contains(commands.FailureOf(TestsPassOf(feature)), "run-start snapshot of the tests is not available");
        }

        [TestMethod]
        public void AddOnlyDraftWithAPlainTestsPass_GetsRequireBaselineTests()
        {
            var contract = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature))
                .BuildContract("g", _workingDir, Ulid.New(), null, [new SuccessCriterion("tests-pass", "dotnet test exits 0", new ExitCodeCheck("dotnet test", 0))]);

            Assert.IsTrue(TestsPassOf(contract).RequireBaselineTests);
        }

        // AB#874 on AB#881: the old-suite run is per tree generation. Grade after a new test file,
        // edit production code, grade again: it runs twice under two journal keys, and a resume
        // replays both without appending.
        [TestMethod]
        public async Task OldSuiteRun_IsRegradedAfterAnEdit_AndReplayedOnResume()
        {
            var runStore = AQueen.Tests.TestBase.SignedRunStores.Create(Path.Combine(_root, "runs"));
            var planned = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).Plan("add Twice", _workingDir, Ulid.New());
            var contract = planned with
            {
                SuccessCriteria = [.. planned.SuccessCriteria, new SuccessCriterion("never", "keeps the run going", new ExitCodeCheck("dotnet test", 1))],
                MaxSteps = 5,
            };
            var actions = new[]
            {
                ("create_file", new System.Text.Json.Nodes.JsonObject
                {
                    ["path"] = "tests/TwiceTests.cs",
                    ["content"] = "namespace SampleProject.Tests;\n\npublic class TwiceTests\n{\n    [Fact]\n    public void Twice_Three_IsSix() => Assert.Equal(6, Calculator.Add(3, 3));\n}\n",
                }),
                ("replace_in_file", new System.Text.Json.Nodes.JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldString"] = "    public static int Add(",
                    ["newString"] = "    public static int Twice(int x) => Add(x, x);\n\n    public static int Add(",
                }),
            };

            var firstLauncher = new CountingLauncher();
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => Ant(runStore, firstLauncher, actions).RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);
            var journaled = await OldSuiteEntriesAsync(runStore, contract.RunId).ConfigureAwait(false);

            var resumeLauncher = new CountingLauncher();
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => Ant(runStore, resumeLauncher, actions).RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual(2, firstLauncher.OldSuiteLaunches, "graded after the new test file, then again after the edit");
            Assert.AreEqual(2, journaled.Length);
            Assert.AreEqual(2, journaled.Distinct().Count(), string.Join("; ", journaled));
            Assert.IsTrue(journaled.All(j => j.Kind.StartsWith("old-suite-run dotnet test", StringComparison.Ordinal)), string.Join("; ", journaled));
            Assert.AreEqual(0, resumeLauncher.OldSuiteLaunches, "the resume replays both old-suite runs");
            CollectionAssert.AreEqual(journaled, await OldSuiteEntriesAsync(runStore, contract.RunId).ConfigureAwait(false), "nothing appended on the resume");
        }

        private static IdeAnt Ant(AQueen.App.Engine.Persistence.RunStore runStore, IProcessLauncher launcher, (string Tool, System.Text.Json.Nodes.JsonObject Input)[] actions)
            => new(
                new Mocks.FakeModelGateway(request =>
                {
                    if (request.StepNumber > actions.Length)
                    {
                        throw new InvalidOperationException("host killed");
                    }
                    var (tool, input) = actions[request.StepNumber - 1];
                    return new AQueen.Types.Gateway.ModelResponse(
                        Ulid.New(), "fake-model",
                        [new AQueen.Types.Gateway.ToolUseBlock("call-" + request.StepNumber, tool, System.Text.Json.JsonSerializer.SerializeToElement(input))],
                        StopReason.ToolUse,
                        new AQueen.Types.Ledger.ModelUsage(0, 0, 0, 0, new AQueen.Types.Money("USD", "0.000000")),
                        1, 1, 1);
                }),
                FeatureTestEditPolicyTests.Dispatcher(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)),
                runStore,
                TimeProvider.System,
                new AllowAllApprovalGate(),
                new AQueen.Types.Configurations.ApprovalOptions(),
                new NoOwnerAwaiter(),
                TimeSpan.FromMinutes(5),
                processLauncher: launcher);

        private static async Task<(int Step, string Kind)[]> OldSuiteEntriesAsync(AQueen.App.Engine.Persistence.RunStore runStore, Ulid runId)
            => [.. (await runStore.ReadJournalAsync(runId, CancellationToken.None).ConfigureAwait(false))
                .Where(e => e.Kind.StartsWith("old-suite-run ", StringComparison.Ordinal))
                .Select(e => (e.StepNumber, e.Kind))];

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

        // The real launcher, counting the launches in an old-suite copy.
        private sealed class CountingLauncher : IProcessLauncher
        {
            public int OldSuiteLaunches { get; private set; }

            public Task<ProcessOutcome> RunAsync(ProcessLaunch launch, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(launch);
                if ((launch.WorkingDirectory ?? string.Empty).Contains("aqueen-old-suite-", StringComparison.OrdinalIgnoreCase))
                {
                    OldSuiteLaunches++;
                }
                return ProcessLauncher.Shared.RunAsync(launch, ct);
            }
        }

        private static async Task AssertOldSuiteFailsAsync(Grading grading)
        {
            Assert.AreEqual(0, grading.LiveExitCode, "on the live tree the new file hides the regression");
            Assert.IsFalse(await grading.Commands.PassesAsync(grading.TestsPass, CancellationToken.None).ConfigureAwait(false));
            var reason = grading.Commands.FailureOf(grading.TestsPass);
            StringAssert.Contains(reason, "with the test files this run added taken out, the old tests do not hold: ");
            Assert.IsTrue(reason.Length > "with the test files this run added taken out, the old tests do not hold: ".Length, reason);
        }

        // The criterion as the loop grades it: the run-start state and snapshot, then the change,
        // then the loop's own run of the test command.
        private async Task<Grading> GradeAfterAsync(Func<Task> change)
        {
            var contract = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).Plan("g", _workingDir, Ulid.New());
            var testRoots = TestEditRules.RootsOf(contract);
            Assert.AreEqual("tests/**", testRoots);
            var snapshot = TestEditSnapshot.From(contract, IdeAnt.CaptureRunStartFiles(contract, _workingDir));
            var lister = new DotnetKnownTestsLister(null, NullLogger<DotnetKnownTestsLister>.Instance, ProcessLauncher.Shared);
            var suite = (await JournaledRunStartBaseline.CaptureOnceAsync(
                lister, ProcessLauncher.Shared, contract.Environment.TestCommand, TriviallyTrueCriteria.RunTestsCommands(contract), _workingDir,
                listTests: true, unrecorded: false, point: 0, RunTimeout, CancellationToken.None).ConfigureAwait(false)).Suite;
            await change().ConfigureAwait(false);
            var loopRun = await ProcessLauncher.Shared.RunAsync(
                ProcessLaunch.ForCommand(contract.Environment.TestCommand, _workingDir, RunTimeout), CancellationToken.None).ConfigureAwait(false);
            var grading = new Grading { LiveExitCode = loopRun.ExitCode, TestsPass = TestsPassOf(contract) };
            grading.Commands = CriterionCommands.For(contract, loopRun.ExitCode,
                (command, ct) => CriterionCommands.RunAsync(ProcessLauncher.Shared, command, _workingDir, RunTimeout, ct),
                suite,
                (_, _) => Task.FromResult(new CanaryVerdict(CanaryOutcome.Held)),
                oldSuite: (command, ct) =>
                {
                    grading.OldSuiteRuns++;
                    return CriterionCommands.RunWithoutAddedTestsAsync(ProcessLauncher.Shared, command, _workingDir, testRoots, snapshot, RunTimeout, ct);
                });
            return grading;
        }

        private static CriterionCommands Stubbed(ExecutionContract contract, Func<string, CancellationToken, Task<CriterionRun>> oldSuite)
            => CriterionCommands.For(contract, 0, (_, _) => Task.FromResult(Passing()), null, (_, _) => Task.FromResult(new CanaryVerdict(CanaryOutcome.Held)), oldSuite: oldSuite);

        private static CriterionRun Passing()
            => new(0, true, null, 1, ["SampleProject.Tests.CalculatorTests.Add_TwoAndThree_ReturnsFive"], ["SampleProject.Tests.CalculatorTests.Add_TwoAndThree_ReturnsFive"]);

        private static ExitCodeCheck TestsPassOf(ExecutionContract contract)
            => (ExitCodeCheck)contract.SuccessCriteria.Single(c => string.Equals(c.Id, Planner.TestsPassId, StringComparison.Ordinal)).Check;

        private sealed class Grading
        {
            public int LiveExitCode { get; init; }

            public ExitCodeCheck TestsPass { get; init; }

            public CriterionCommands Commands { get; set; }

            public int OldSuiteRuns { get; set; }
        }
    }
}
