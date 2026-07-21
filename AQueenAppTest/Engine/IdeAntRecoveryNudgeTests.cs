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
    // Recovery nudge: when the model returns prose with no tool call while the
    // success criteria still fail, the loop must re-prompt once (bounded) rather
    // than stop at VerificationFailed. A weaker model (qwen2.5-coder:7b) narrates
    // the fix in prose instead of calling edit_file; pre-fix that killed the run
    // at the first prose turn. The cap (MaxConsecutiveNoToolUseNudges = 2) guards
    // against an infinite narrate->nudge loop when the model never acts.
    [TestClass]
    public class IdeAntRecoveryNudgeTests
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
        public async Task RunAsync_NoToolUseWhileFailing_NudgesAndRecovers_RunSucceeds()
        {
            // Turn 1: prose only, no tool call, while tests still fail. Pre-fix
            // this returned Stop(VerificationFailed) on turn 1. Post-fix the loop
            // nudges and continues: turn 2 reads, turn 3 edits the fix, then the
            // post-edit verification finds tests passing and the run succeeds.
            var gateway = new FakeModelGateway(NudgeThenReadThenEditThenStop);
            var ant = BuildAnt(gateway);

            var result = await ant.RunAsync(IdeContract(_fixtureDir), null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Success, result.Result,
                "After the no-tool-use prose turn, the loop must nudge, then dispatch the edit and converge to Success.");
            Assert.IsTrue(gateway.CallCount >= 3,
                $"Run must continue past the turn-1 prose reply (nudge + read + edit). Gateway calls: {gateway.CallCount}. " +
                "Pre-fix the loop terminated at turn 1 with VerificationFailed.");

            // The fix actually landed: the fixture's bug was patched and tests pass.
            var patched = await File.ReadAllTextAsync(_calculatorPath).ConfigureAwait(false);
            StringAssert.Contains(patched, "x + y",
                "The recovered run must have dispatched the edit_file that fixes the operator typo.");
            Assert.IsTrue(result.SuccessCriteria.All(c => c.Status == CriterionStatus.Pass),
                "All success criteria must pass on the recovered run.");

            var editEntry = result.Ledger.FirstOrDefault(e => e.ChosenAction.Kind == ActionKind.EditFile);
            Assert.IsNotNull(editEntry, "Expected an edit_file ledger entry from the recovered dispatch.");
        }

        [TestMethod]
        public async Task RunAsync_NeverEmitsToolCall_StopsAtVerificationFailed_AfterNudgeCap()
        {
            // The model never acts: every turn is prose. The loop nudges up to
            // the cap (MaxConsecutiveNoToolUseNudges = 2), then stops with
            // VerificationFailed instead of looping forever. With the cap at 2,
            // turns 1 and 2 each consume a nudge; turn 3 exhausts the cap and
            // stops — well short of MaxSteps (30).
            var gateway = new FakeModelGateway(_ => TextResponse("I would change the minus to a plus."));
            var ant = BuildAnt(gateway);

            var result = await ant.RunAsync(IdeContract(_fixtureDir), null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Failure, result.Result,
                "A model that never emits a tool call must fail the run.");
            Assert.AreEqual(StopCondition.VerificationFailed, result.FailureHandling?.StopCondition,
                "Stop reason must be VerificationFailed (criteria unmet, nudge cap exhausted) — not MaxStepsExceeded.");
            Assert.AreEqual(3, gateway.CallCount,
                "Bounded: 2 nudges then a terminating turn = exactly 3 gateway calls. The cap prevents an infinite narrate->nudge loop.");

            // The fixture must be untouched — no edit was ever dispatched.
            var afterRun = await File.ReadAllTextAsync(_calculatorPath).ConfigureAwait(false);
            Assert.AreEqual(_originalCalculator, afterRun,
                "No edit was dispatched, so the fixture must remain unchanged.");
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

        // Scripted model that drives off the count of prior tool calls in the
        // conversation (a no-tool-use prose turn adds no ToolUseBlock, so this
        // distinguishes "narrated" turns from "acted" turns):
        //   - 0 prior tool calls + no prior read -> prose, no tool call (the bug).
        //   - 0 prior tool calls + already nudged -> read_file.
        //   - 1 prior tool call (the read)        -> edit_file with the fix.
        //   - 2+ prior tool calls                 -> stop (prose).
        private static ModelResponse NudgeThenReadThenEditThenStop(ModelRequest request)
        {
            var priorToolCalls = request.Messages
                .Where(m => m.Role == MessageRole.Assistant)
                .SelectMany(m => m.Content)
                .OfType<ToolUseBlock>()
                .Count();

            if (priorToolCalls == 0)
            {
                // Has the corrective nudge already been appended? If not, this is
                // turn 1: reply with prose only (the failure mode under test).
                var alreadyNudged = request.Messages
                    .Where(m => m.Role == MessageRole.User)
                    .SelectMany(m => m.Content)
                    .OfType<TextBlock>()
                    .Any(t => t.Text.Contains("contained no tool call", StringComparison.Ordinal));

                if (!alreadyNudged)
                {
                    return TextResponse("I see the bug: Add returns x - y, it should be x + y. I'll fix it.");
                }

                var input = new JsonObject { ["path"] = "src/Calculator.cs" };
                return ToolUseResponse("call-read", "read_file", input, "Reading Calculator.cs to apply the fix.");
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
