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
    // AB#542 invalid-tool nudge: when the model emits a tool call with an
    // unknown/null name, the loop must record a non-fatal step error, re-prompt
    // (bounded) with the valid tool names, and recover if the model self-corrects.
    // qwen2.5-coder:14b did real work then emitted a null tool name; pre-fix that
    // aborted the entire run via ContractViolationException at the first bad call.
    // The cap (MaxConsecutiveInvalidToolNudges = 2) guards against an infinite
    // invalid->nudge loop when the model never emits a valid tool.
    [TestClass]
    public class IdeAntInvalidToolNudgeTests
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
            File.WriteAllText(_calculatorPath, _originalCalculator);
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task RunAsync_UnknownToolOnce_NudgesAndRecovers_RunSucceeds()
        {
            // Turn 1: a tool call with an unknown name while tests still fail.
            // Pre-fix this aborted with ContractViolated on turn 1. Post-fix the
            // loop records the bad call, nudges, and continues: turn 2 reads,
            // turn 3 edits the fix, then verification finds tests passing and the
            // run succeeds.
            var gateway = new FakeModelGateway(UnknownThenReadThenEditThenStop);
            var ant = BuildAnt(gateway);

            var result = await ant.RunAsync(IdeContract(_fixtureDir), null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Success, result.Result,
                "After one unknown-tool call, the loop must nudge, then dispatch the edit and converge to Success.");
            Assert.IsTrue(gateway.CallCount >= 3,
                $"Run must continue past the turn-1 unknown tool (nudge + read + edit). Gateway calls: {gateway.CallCount}. " +
                "Pre-fix the loop aborted at turn 1 with ContractViolated.");

            var patched = await File.ReadAllTextAsync(_calculatorPath).ConfigureAwait(false);
            StringAssert.Contains(patched, "x + y",
                "The recovered run must have dispatched the edit_file that fixes the operator typo.");
            Assert.IsTrue(result.SuccessCriteria.All(c => c.Status == CriterionStatus.Pass),
                "All success criteria must pass on the recovered run.");

            var editEntry = result.Ledger.FirstOrDefault(e => e.ChosenAction.Kind == ActionKind.EditFile);
            Assert.IsNotNull(editEntry, "Expected an edit_file ledger entry from the recovered dispatch.");

            var invalidEntry = result.Ledger.FirstOrDefault(
                e => e.ActualResult.Error is not null
                  && e.ActualResult.Error.Contains("unknown tool 'frobnicate'", StringComparison.Ordinal));
            Assert.IsNotNull(invalidEntry,
                "The unknown-tool call must be recorded as a non-fatal step error in the ledger, naming the bad tool.");
        }

        [TestMethod]
        public async Task RunAsync_AlwaysUnknownTool_StopsAtContractViolated_AfterNudgeCap()
        {
            // The model never emits a valid tool: every turn requests an unknown
            // one. The loop records each as a step error and nudges up to the cap
            // (MaxConsecutiveInvalidToolNudges = 2), then stops with
            // ContractViolated instead of looping forever. Turns 1 and 2 each
            // consume a nudge; turn 3 exhausts the cap and stops — short of
            // MaxSteps (30).
            var gateway = new FakeModelGateway(_ =>
                ToolUseResponse("call-bad", "frobnicate", new JsonObject { ["path"] = "src/Calculator.cs" }, "Calling a tool."));
            var ant = BuildAnt(gateway);

            var result = await ant.RunAsync(IdeContract(_fixtureDir), null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Failure, result.Result,
                "A model that only ever requests unknown tools must fail the run.");
            Assert.AreEqual(StopCondition.ContractViolated, result.FailureHandling?.StopCondition,
                "Stop reason must be ContractViolated (unknown tool, nudge cap exhausted) — not MaxStepsExceeded.");
            Assert.AreEqual(3, gateway.CallCount,
                "Bounded: 2 nudges then a terminating turn = exactly 3 gateway calls. The cap prevents an infinite invalid->nudge loop.");

            var afterRun = await File.ReadAllTextAsync(_calculatorPath).ConfigureAwait(false);
            Assert.AreEqual(_originalCalculator, afterRun,
                "No valid edit was dispatched, so the fixture must remain unchanged.");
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

        // Scripted model driven off the count of prior VALID tool calls in the
        // conversation. An unknown-tool turn still emits a ToolUseBlock, so it is
        // distinguished from valid turns by whether the loop already appended the
        // unknown-tool corrective nudge:
        //   - 0 prior valid tool calls + not yet nudged -> unknown tool (the bug).
        //   - 0 prior valid tool calls + already nudged -> read_file.
        //   - 1 prior valid tool call (the read)        -> edit_file with the fix.
        //   - 2+ prior valid tool calls                 -> stop (prose).
        private static ModelResponse UnknownThenReadThenEditThenStop(ModelRequest request)
        {
            var priorValidToolCalls = request.Messages
                .Where(m => m.Role == MessageRole.Assistant)
                .SelectMany(m => m.Content)
                .OfType<ToolUseBlock>()
                .Count(b => b.Name is "read_file" or "edit_file");

            if (priorValidToolCalls == 0)
            {
                var alreadyNudged = request.Messages
                    .Where(m => m.Role == MessageRole.User)
                    .SelectMany(m => m.Content)
                    .OfType<TextBlock>()
                    .Any(t => t.Text.Contains("requested an unknown tool", StringComparison.Ordinal));

                if (!alreadyNudged)
                {
                    return ToolUseResponse("call-bad", "frobnicate",
                        new JsonObject { ["path"] = "src/Calculator.cs" }, "Trying to fix it.");
                }

                var readInput = new JsonObject { ["path"] = "src/Calculator.cs" };
                return ToolUseResponse("call-read", "read_file", readInput, "Reading Calculator.cs to apply the fix.");
            }

            if (priorValidToolCalls == 1)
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

            return TextResponse("Done; tests pass.");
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
