using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.Mocks;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#314: when a run Stops as Failure AFTER a verification where the test
    // command exited 0, the returned AntRunResult.SuccessCriteria must reflect
    // the REAL exit code. Pre-fix, Stop recomputed criteria with
    // lastTestExitCode: null + a fresh-vs-fresh baseline, so ExitCodeCheck
    // reported a spurious FAIL even though the last test run exited 0 — the
    // outcome contradicted the post-edit verification recorded in the ledger.
    [TestClass]
    public class IdeAntStopCriteriaTests
    {
        private string _fixtureDir;
        private string _calculatorPath;
        private string _originalCalculator;
        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _fixtureDir = LocateFixture();
            _calculatorPath = Path.Combine(_fixtureDir, "src", "Calculator.cs");
            _originalCalculator = File.ReadAllText(_calculatorPath);
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-runs-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            // Restore the fixture's deliberate bug so the repo fixture stays buggy.
            File.WriteAllText(_calculatorPath, _originalCalculator);
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task RunAsync_StopsAsFailure_AfterExitZeroVerification_ReportsTestsPassNotSpuriousFail()
        {
            // Contract override that forces a Stop(ContractViolated, Failure)
            // right after the post-edit verification: the model's correct fix
            // makes `dotnet test` exit 0 (tests-pass should PASS), but editing
            // src/** trips a FailureCondition on src/**, so the loop Stops as
            // Failure with lastTestExitCode == 0 in scope. Baseline glob is
            // src/** so the run-start capture matches the failure trigger.
            var contract = IdeContract(_fixtureDir) with
            {
                SuccessCriteria =
                [
                    new SuccessCriterion("tests-pass", "dotnet test exits 0", new ExitCodeCheck("dotnet test", 0)),
                    new SuccessCriterion("src-untouched", "no file under src/ is modified", new FileUnchangedCheck("src/**")),
                ],
                FailureConditions =
                [
                    new FailureCondition("edit-src", "src/** modified", new FileUnchangedCheck("src/**")),
                ],
            };

            var gateway = new FakeModelGateway(ReadThenEditThenStop);
            var ant = BuildAnt(gateway);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            // The run stopped as a Failure via the src/** FailureCondition.
            Assert.AreEqual(OutcomeResult.Failure, result.Result,
                $"Expected Failure via the src/** FailureCondition; got {result.Result}.");
            Assert.AreEqual(StopCondition.ContractViolated, result.FailureHandling?.StopCondition);

            // The post-edit verification ran `dotnet test` and it exited 0 — the
            // ledger records that. The outcome's tests-pass criterion must agree:
            // it must NOT be a spurious FAIL caused by Stop using a null exit code.
            var testsPass = result.SuccessCriteria.Single(c => c.CriterionId == "tests-pass");
            Assert.AreEqual(CriterionStatus.Pass, testsPass.Status,
                "tests-pass must reflect the REAL last test exit code (0), not a null-induced spurious FAIL.");

            // And the file-change criterion must honestly reflect that src WAS
            // modified vs the run-start baseline (fresh-vs-fresh would mask this).
            var srcUntouched = result.SuccessCriteria.Single(c => c.CriterionId == "src-untouched");
            Assert.AreEqual(CriterionStatus.Fail, srcUntouched.Status,
                "src-untouched must FAIL: the edit changed src/** vs the run-start baseline.");
        }

        private IdeAnt BuildAnt(FakeModelGateway gateway)
        {
            var runStore = new RunStore(_runsRoot);
            var dispatcher = new ActionDispatcher(
            [
                new ListFilesHandler(),
                new ReadFileHandler(),
                new EditFileHandler(),
                new RunTestsHandler(),
            ]);
            return new IdeAnt(gateway, dispatcher, runStore);
        }

        private static ExecutionContract IdeContract(string workingDir)
            => ContractFactory.IdeContract(workingDir);

        // read_file -> edit_file (the correct operator fix) -> stop. The edit
        // makes the fixture's test pass (dotnet test exit 0) AND mutates src/**,
        // which trips the overridden FailureCondition before the loop reports
        // success.
        private static ModelResponse ReadThenEditThenStop(ModelRequest request)
        {
            var priorToolCalls = request.Messages
                .Where(m => m.Role == MessageRole.Assistant)
                .SelectMany(m => m.Content)
                .OfType<ToolUseBlock>()
                .Count();

            if (priorToolCalls == 0)
            {
                var input = new JsonObject { ["path"] = "src/Calculator.cs" };
                return ToolUseResponse("call-read", "read_file", input, "Reading Calculator.cs.");
            }

            if (priorToolCalls == 1)
            {
                var readContent = request.Messages
                    .SelectMany(m => m.Content)
                    .OfType<ToolResultBlock>()
                    .Last()
                    .Output
                    .GetProperty("content")
                    .GetString() ?? string.Empty;

                var fixedContent = readContent.Replace("x - y", "x + y", StringComparison.Ordinal);
                var input = new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldContent"] = readContent,
                    ["newContent"] = fixedContent,
                };
                return ToolUseResponse("call-edit", "edit_file", input, "Fixing the operator typo.");
            }

            return TextResponse("Done.");
        }

        private static ModelResponse ToolUseResponse(string toolCallId, string toolName, JsonObject input, string thought)
        {
            return new ModelResponse(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content:
                [
                    new TextBlock(thought),
                    new ToolUseBlock(toolCallId, toolName, JsonSerializer.SerializeToElement(input)),
                ],
                StopReason: StopReason.ToolUse,
                Usage: ZeroUsage(),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);
        }

        private static ModelResponse TextResponse(string text)
        {
            return new ModelResponse(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content: [new TextBlock(text)],
                StopReason: StopReason.EndTurn,
                Usage: ZeroUsage(),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);
        }

        private static ModelUsage ZeroUsage() => new(
            InputTokens: 0, OutputTokens: 0,
            CacheReadTokens: 0, CacheCreationTokens: 0,
            Cost: new Money("USD", "0.000000"));

        private static string LocateFixture()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AQueenApp.slnx")))
            {
                dir = dir.Parent;
            }
            if (dir is null)
            {
                throw new InvalidOperationException("Could not locate repo root from test base directory.");
            }
            return Path.Combine(dir.FullName, "tests", "Fixtures", "SampleProject");
        }
    }
}
