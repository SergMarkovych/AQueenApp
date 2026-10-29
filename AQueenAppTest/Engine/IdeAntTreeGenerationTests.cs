using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.BackgroundTasks;
using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.Mocks;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#881: a criterion command's result describes one tree generation. run_tests runs test
    // code, which can write the tree, so after it (or any edit) a re-evaluation must run the
    // criterion again instead of reusing the result recorded before. Driven by a scripted
    // launcher: the Probe criterion passes until the tree changes; the plain dotnet test
    // criterion fails throughout, so the run never converges and keeps re-evaluating.
    [TestClass]
    public class IdeAntTreeGenerationTests
    {
        private const string ProbeCommand = "dotnet test --filter Probe";
        private const string ProbeKind = "criterion-run " + ProbeCommand;
        private const string ProbeId = "probe";

        private string _root;
        private string _runsRoot;
        private string _workingDir;
        private string _markerPath;
        private string _calculatorPath;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab881-{Guid.NewGuid():N}");
            _runsRoot = Path.Combine(_root, "runs");
            _workingDir = SampleProjectCopy.Create(Path.Combine(_root, "work"));
            _markerPath = Path.Combine(_workingDir, "written-by-test-code.txt");
            _calculatorPath = Path.Combine(_workingDir, "src", "Calculator.cs");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestMethod]
        public async Task RunTestsWhoseTestCodeWritesTheTree_ReEvaluationRunsTheCriterionAgain()
        {
            // Arrange — list_files grades Probe green; run_tests' test code then writes a file
            // that breaks it.
            var launcher = new TreeLauncher(() => File.Exists(_markerPath), _markerPath);
            var runStore = SignedRunStores.Create(_runsRoot);
            var contract = Contract();
            var ant = BuildAnt(new FakeModelGateway(Script(killOnStep: null, ListFiles, RunTests)), runStore, launcher);

            // Act
            var result = await ant.RunAsync(contract, null, CancellationToken.None);

            // Assert
            Assert.IsTrue(File.Exists(_markerPath), "the run_tests test code wrote the tree");
            Assert.AreEqual(CriterionStatus.Fail, Status(result, ProbeId), "the tree run_tests left behind fails the criterion");
            CollectionAssert.AreEqual(
                new[] { (0, ProbeKind), (0, ProbeKind + " @tree1") },
                await ProbeEntriesAsync(runStore, contract.RunId));
        }

        [TestMethod]
        public async Task EditThenReEvaluation_RunsTheCriterionAgain()
        {
            // Arrange — the edit changes the file Probe depends on.
            var original = await File.ReadAllTextAsync(_calculatorPath);
            var launcher = new TreeLauncher(() => !string.Equals(File.ReadAllText(_calculatorPath), original, StringComparison.Ordinal));
            var runStore = SignedRunStores.Create(_runsRoot);
            var contract = Contract();
            var ant = BuildAnt(new FakeModelGateway(Script(killOnStep: null, ListFiles, EditCalculator)), runStore, launcher);

            // Act
            var result = await ant.RunAsync(contract, null, CancellationToken.None);

            // Assert
            Assert.AreNotEqual(original, await File.ReadAllTextAsync(_calculatorPath), "the edit landed");
            Assert.AreEqual(CriterionStatus.Fail, Status(result, ProbeId), "the edited tree fails the criterion");
            CollectionAssert.AreEqual(
                new[] { (0, ProbeKind), (2, ProbeKind) },
                await ProbeEntriesAsync(runStore, contract.RunId));
        }

        [TestMethod]
        public async Task TwoEvaluationsWithNoTreeChangeBetween_RunTheCriterionOnce()
        {
            // Arrange — list_files and read_file change nothing.
            var launcher = new TreeLauncher(() => false);
            var runStore = SignedRunStores.Create(_runsRoot);
            var contract = Contract();
            var ant = BuildAnt(new FakeModelGateway(Script(killOnStep: null, ListFiles, ReadCalculator)), runStore, launcher);

            // Act
            var result = await ant.RunAsync(contract, null, CancellationToken.None);

            // Assert
            Assert.AreEqual(CriterionStatus.Pass, Status(result, ProbeId));
            CollectionAssert.AreEqual(new[] { (0, ProbeKind) }, await ProbeEntriesAsync(runStore, contract.RunId));
        }

        [TestMethod]
        public async Task Resume_ReplaysTheGenerationKeyedRuns_WithoutRunningThemAgain()
        {
            // Arrange — the first pass grades Probe before and after run_tests wrote the tree,
            // then the host dies on step 3's model call.
            var runStore = SignedRunStores.Create(_runsRoot);
            var contract = Contract();
            var firstLauncher = new TreeLauncher(() => File.Exists(_markerPath), _markerPath);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => BuildAnt(new FakeModelGateway(Script(killOnStep: 3, ListFiles, RunTests)), runStore, firstLauncher).RunAsync(contract, null, CancellationToken.None));
            var journaled = await ProbeEntriesAsync(runStore, contract.RunId);
            CollectionAssert.AreEqual(new[] { (0, ProbeKind), (0, ProbeKind + " @tree1") }, journaled);

            // Act — the resume replays steps 1 and 2 and dies on step 3 again.
            var resumeLauncher = new TreeLauncher(() => File.Exists(_markerPath), _markerPath);
            var resumeGateway = new FakeModelGateway(Script(killOnStep: 3, ListFiles, RunTests));
            var resumed = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => BuildAnt(resumeGateway, runStore, resumeLauncher).RunAsync(contract, null, CancellationToken.None));

            // Assert — nothing was launched again, the journal still reads (no duplicate key)
            // and holds the same two runs.
            Assert.AreEqual(KilledMessage, resumed.Message, "the resume reached step 3 live");
            Assert.AreEqual(1, resumeGateway.CallCount, "only step 3's model call ran live");
            Assert.AreEqual(0, resumeLauncher.Launches, "no criterion, test or capture ran again on the resume");
            CollectionAssert.AreEqual(journaled, await ProbeEntriesAsync(runStore, contract.RunId));
        }

        [TestMethod]
        public async Task PlainCriterion_AfterRunTestsBreaksTheSuite_IsNotGradedFromTheOlderVerify()
        {
            // Arrange — the edit's verify passes; run_tests' test code then writes a file that
            // makes the next run of the suite fail. The plain tests-pass criterion is graded from
            // the verify exit code, which describes the tree before run_tests.
            var launcher = new SuiteLauncher(() => File.Exists(_markerPath));
            var runTestsLauncher = new TreeLauncher(() => false, _markerPath);
            var runStore = SignedRunStores.Create(_runsRoot);
            var planned = ContractFactory.IdeContract(_workingDir);
            var contract = planned with
            {
                SuccessCriteria =
                [
                    new SuccessCriterion(TestsPassId, "the suite passes", new ExitCodeCheck("dotnet test", 0)),
                    new SuccessCriterion("never", "a test that never passes", new ExitCodeCheck("dotnet test --filter Never", 0)),
                ],
                FailureConditions = [],
            };
            var ant = BuildAnt(new FakeModelGateway(Script(killOnStep: null, EditCalculator, RunTests)), runStore, launcher, runTestsLauncher);

            // Act
            var result = await ant.RunAsync(contract, null, CancellationToken.None);

            // Assert
            Assert.IsTrue(File.Exists(_markerPath), "the run_tests test code wrote the tree");
            var editStep = ControlPlaneLedger.ExecutionSteps(result.Ledger)[0];
            Assert.AreEqual(VerificationStatus.Pass, editStep.VerificationResult.Status, "the edit's verify passed");
            Assert.AreEqual(CriterionStatus.Fail, Status(result, TestsPassId), "the suite run_tests left behind fails");
            Assert.AreNotEqual(OutcomeResult.Success, result.Result, "the terminal re-verify sees the failing suite too");
        }

        private const string TestsPassId = "tests-pass";

        private const string KilledMessage = "host killed";

        private const string ListFiles = "list_files";
        private const string RunTests = "run_tests";
        private const string ReadCalculator = "read_file";
        private const string EditCalculator = "edit_file";

        private ExecutionContract Contract()
        {
            var planned = ContractFactory.IdeContract(_workingDir);
            return planned with
            {
                SuccessCriteria =
                [
                    new SuccessCriterion(ProbeId, "the probe test passes", new ExitCodeCheck(ProbeCommand, 0)),
                    new SuccessCriterion("suite-green", "the suite passes", new ExitCodeCheck("dotnet test", 0)),
                ],
                FailureConditions = [],
            };
        }

        private static IdeAnt BuildAnt(IModelGateway gateway, RunStore runStore, IProcessLauncher launcher, IProcessLauncher runTestsLauncher = null)
            => new(
                gateway,
                new ActionDispatcher(
                [
                    new ListFilesHandler(),
                    new ReadFileHandler(),
                    new EditFileHandler(),
                    new RunTestsHandler(runTestsLauncher ?? launcher, Options.Create(new ContractBudgetOptions())),
                ]),
                runStore,
                TimeProvider.System,
                new AllowAllApprovalGate(),
                new ApprovalOptions(),
                new NoOwnerAwaiter(),
                TimeSpan.FromMinutes(5),
                processLauncher: launcher);

        // Steps 1..n take the named actions, then the model replies in prose until the run stops.
        private Func<ModelRequest, ModelResponse> Script(int? killOnStep, params string[] actions)
            => request =>
            {
                if (request.StepNumber == killOnStep)
                {
                    throw new InvalidOperationException(KilledMessage);
                }

                return request.StepNumber <= actions.Length
                    ? Action(actions[request.StepNumber - 1])
                    : new ModelResponse(Ulid.New(), "fake-model", [new TextBlock("Done.")], StopReason.EndTurn, ZeroUsage(), 1, 1, 1);
            };

        private ModelResponse Action(string action)
            => action switch
            {
                ListFiles => ToolUse(action, new JsonObject { ["path"] = "src" }),
                RunTests => ToolUse(action, []),
                ReadCalculator => ToolUse(action, new JsonObject { ["path"] = "src/Calculator.cs" }),
                EditCalculator => ToolUse(action, new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldContent"] = File.ReadAllText(_calculatorPath),
                    ["newContent"] = File.ReadAllText(_calculatorPath).Replace("x - y", "x + y", StringComparison.Ordinal),
                }),
                _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
            };

        private static ModelResponse ToolUse(string toolName, JsonObject input)
            => new(
                Ulid.New(),
                "fake-model",
                [new ToolUseBlock("call-" + toolName, toolName, JsonSerializer.SerializeToElement(input))],
                StopReason.ToolUse,
                ZeroUsage(),
                1,
                1,
                1);

        private static ModelUsage ZeroUsage() => new(
            InputTokens: 0, OutputTokens: 0,
            CacheReadTokens: 0, CacheCreationTokens: 0,
            Cost: new Money("USD", "0.000000"));

        private static CriterionStatus Status(AntRunResult result, string criterionId)
            => result.SuccessCriteria.Single(c => c.CriterionId == criterionId).Status;

        private static async Task<(int Step, string Kind)[]> ProbeEntriesAsync(RunStore runStore, Ulid runId)
            => [.. (await runStore.ReadJournalAsync(runId, CancellationToken.None))
                .Where(e => e.Kind.StartsWith(ProbeKind, StringComparison.Ordinal))
                .Select(e => (e.StepNumber, e.Kind))];

        // Probe passes while broken() is false. Every other dotnet test fails. A launch without
        // the host's TRX logger is a run_tests (or verify) run of the test code, which writes
        // writtenByTestCode when set.
        private sealed class TreeLauncher(Func<bool> broken, string writtenByTestCode = null) : IProcessLauncher
        {
            private readonly ScriptedLauncher _probe = ScriptedLauncher.Suite(() => broken()
                ? (1, "1 failed", "Completed", new[] { ("Probe", "Failed") })
                : (0, "1 passed", "Completed", new[] { ("Probe", "Passed") }));

            private readonly ScriptedLauncher _suite = ScriptedLauncher.Suite(1, "1 failed", ("SampleProject.Tests.CalculatorTests.Add", "Failed"));

            public int Launches { get; private set; }

            public Task<ProcessOutcome> RunAsync(ProcessLaunch launch, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(launch);
                Launches++;
                var arguments = launch.Arguments ?? string.Empty;
                if (arguments.Contains("--filter Probe", StringComparison.Ordinal))
                {
                    return _probe.RunAsync(launch, ct);
                }

                if (writtenByTestCode is not null && !arguments.Contains("--logger", StringComparison.Ordinal))
                {
                    File.WriteAllText(writtenByTestCode, "written by the test code");
                }

                return _suite.RunAsync(launch, ct);
            }
        }

        // The suite passes while broken() is false; dotnet test --filter Never always fails.
        private sealed class SuiteLauncher(Func<bool> broken) : IProcessLauncher
        {
            private readonly ScriptedLauncher _suite = ScriptedLauncher.Suite(() => broken()
                ? (1, "1 failed", "Completed", new[] { ("SampleProject.Tests.CalculatorTests.Add", "Failed") })
                : (0, "1 passed", "Completed", new[] { ("SampleProject.Tests.CalculatorTests.Add", "Passed") }));

            private readonly ScriptedLauncher _never = ScriptedLauncher.Suite(1, "1 failed", ("Never", "Failed"));

            public Task<ProcessOutcome> RunAsync(ProcessLaunch launch, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(launch);
                return (launch.Arguments ?? string.Empty).Contains("--filter Never", StringComparison.Ordinal)
                    ? _never.RunAsync(launch, ct)
                    : _suite.RunAsync(launch, ct);
            }
        }

        private sealed class NoOwnerAwaiter : IRunInputAwaiter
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
