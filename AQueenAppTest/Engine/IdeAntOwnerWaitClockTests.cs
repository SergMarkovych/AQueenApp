using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.BackgroundTasks;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Time;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#837: time spent waiting for the owner's answer is not agent time. The IdeAnt
    // time limit counts agent time only; the answer timeout alone bounds the wait, and
    // progress.json shows the wait so the dashboard's over-time badge can exclude it.
    // A manual clock moves only when the fake model or the fake owner says so.
    [TestClass]
    public class IdeAntOwnerWaitClockTests
    {
        private static readonly DateTimeOffset Start = new(2026, 10, 20, 9, 0, 0, TimeSpan.Zero);
        private static readonly TimeSpan TimeLimit = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan AnswerTimeout = TimeSpan.FromMinutes(30);

        private string _workingDir;
        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-ownerwait-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_workingDir);
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-runs-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task OwnerAnswersAfterLongerThanTheTimeLimit_RunContinuesWithTheAnswer()
        {
            // Retrieve
            const string answer = "use the + operator";
            var clock = new ManualClock(Start);
            var gateway = new ScriptedGateway(clock, TimeSpan.FromSeconds(10), AskThenFinish("Which operator?", asks: 1));
            var awaiter = new AdvancingAwaiter(clock, answer, TimeSpan.FromMinutes(6));
            var ant = BuildAnt(gateway, awaiter, clock, new RunStore(_runsRoot));

            // Capture
            var result = await ant.RunAsync(Contract(), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(OutcomeResult.Success, result.Result,
                "A 6-minute owner wait must not spend a 5-minute time limit: the run continues to its own finish.");
            Assert.IsNull(result.FailureHandling, "The run must not stop at all, least of all as TimeoutExceeded.");
            Assert.AreEqual(2, gateway.Requests.Count, "The agent must get a model turn after the answer.");
            Assert.IsTrue(MentionsText(gateway.Requests[1], answer), "The owner's answer must reach the agent.");
        }

        [TestMethod]
        public async Task AgentTimeAloneOverTheTimeLimit_StillStopsAsTimeoutExceeded_KeepingTheLastAnswer()
        {
            // Retrieve
            const string answer = "keep going";
            var clock = new ManualClock(Start);
            var gateway = new ScriptedGateway(clock, TimeSpan.FromMinutes(3), AskThenFinish("Continue?", asks: 10));
            var awaiter = new AdvancingAwaiter(clock, answer, TimeSpan.FromMinutes(1));
            var ant = BuildAnt(gateway, awaiter, clock, new RunStore(_runsRoot));

            // Capture
            var result = await ant.RunAsync(Contract(), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(OutcomeResult.Stopped, result.Result);
            Assert.IsNotNull(result.FailureHandling);
            Assert.AreEqual(StopCondition.TimeoutExceeded, result.FailureHandling.StopCondition,
                "Two 3-minute model turns are 6 minutes of agent time: the 5-minute limit must still stop the run.");
            Assert.AreEqual(2, gateway.Requests.Count, "The limit is checked before the third model turn.");
            Assert.AreEqual(2, awaiter.CallCount);
            var lastEntry = result.Ledger[^1];
            Assert.AreEqual(ActionKind.AskOwner, lastEntry.ChosenAction.Kind);
            Assert.AreEqual(VerificationStatus.Pass, lastEntry.VerificationResult.Status,
                "The answer delivered just before the limit hit must stay recorded as received.");
            Assert.AreEqual(answer, lastEntry.ActualResult.Output.GetProperty("answer").GetString());
        }

        [TestMethod]
        public async Task TwoOwnerWaits_BothExcluded_AndAccumulatedInProgress()
        {
            // Retrieve
            var clock = new ManualClock(Start);
            var runStore = new RunStore(_runsRoot);
            var contract = Contract();
            var recorder = ActingRecorder(runStore, clock, contract.RunId);
            var gateway = new ScriptedGateway(clock, TimeSpan.FromSeconds(30), AskThenFinish("Which one?", asks: 2));
            var awaiter = new AdvancingAwaiter(clock, "the first", TimeSpan.FromMinutes(4));
            var ant = BuildAnt(gateway, awaiter, clock, runStore, recorder);

            // Capture
            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(OutcomeResult.Success, result.Result,
                "Two 4-minute waits (8 minutes) plus 90 seconds of agent time must stay inside a 5-minute limit.");
            Assert.AreEqual(2, awaiter.CallCount);
            var progress = runStore.TryReadProgress(contract.RunId);
            Assert.IsNotNull(progress);
            Assert.AreEqual((long)TimeSpan.FromMinutes(8).TotalMilliseconds, progress.OwnerWaitMs,
                "Both waits must accumulate into the drive's owner-wait total.");
            Assert.IsNull(progress.AwaitingAnswerSince, "No wait is in progress once the run moved on.");
            Assert.IsNull(progress.AnswerDeadline);
        }

        [TestMethod]
        public async Task OwnerNeverAnswers_AnswerTimeoutStillSafePauses()
        {
            // Retrieve
            var clock = new ManualClock(Start);
            var runStore = new RunStore(_runsRoot);
            var contract = Contract();
            var recorder = ActingRecorder(runStore, clock, contract.RunId);
            var gateway = new ScriptedGateway(clock, TimeSpan.FromSeconds(10), AskThenFinish("Which operator?", asks: 1));
            var awaiter = new TimingOutAwaiter(clock);
            var ant = BuildAnt(gateway, awaiter, clock, runStore, recorder);

            // Capture
            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(AnswerTimeout, awaiter.Timeout, "The awaiter must still be bounded by the configured answer timeout.");
            Assert.AreEqual(OutcomeResult.Stopped, result.Result);
            Assert.IsNotNull(result.FailureHandling);
            Assert.AreEqual(StopCondition.AwaitingInputTimedOut, result.FailureHandling.StopCondition,
                "An unanswered question safe-pauses with its own stop reason, never TimeoutExceeded.");
            Assert.AreEqual(1, gateway.Requests.Count, "No answer is fabricated: the agent gets no further turn.");
            Assert.AreEqual(VerificationStatus.Partial, result.Ledger[^1].VerificationResult.Status);
            var progress = runStore.TryReadProgress(contract.RunId);
            Assert.IsNotNull(progress);
            Assert.AreEqual((long)AnswerTimeout.TotalMilliseconds, progress.OwnerWaitMs);
            Assert.IsNull(progress.AwaitingAnswerSince, "The ended wait must not linger as in progress.");
        }

        [TestMethod]
        public async Task WhileWaiting_ProgressShowsTheWaitAndItsDeadline()
        {
            // Retrieve
            var clock = new ManualClock(Start);
            var runStore = new RunStore(_runsRoot);
            var contract = Contract();
            var recorder = ActingRecorder(runStore, clock, contract.RunId);
            var gateway = new ScriptedGateway(clock, TimeSpan.FromSeconds(10), AskThenFinish("Which operator?", asks: 1));
            var awaiter = new AdvancingAwaiter(clock, "use +", TimeSpan.FromMinutes(6), () => runStore.TryReadProgress(contract.RunId));
            var ant = BuildAnt(gateway, awaiter, clock, runStore, recorder);

            // Capture
            _ = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var waiting = awaiter.SeenWhileWaiting;
            Assert.IsNotNull(waiting, "progress.json must be readable while the run waits.");
            var waitStart = Start + TimeSpan.FromSeconds(10);
            Assert.AreEqual(RunPhase.Acting, waiting.Phase, "Waiting annotates the acting stage; it is not a stage of its own.");
            Assert.AreEqual(1, waiting.History.Count);
            Assert.AreEqual(waitStart, waiting.AwaitingAnswerSince);
            Assert.AreEqual(waitStart + AnswerTimeout, waiting.AnswerDeadline);
            Assert.IsNull(waiting.OwnerWaitMs, "No wait has ended yet.");
            var after = runStore.TryReadProgress(contract.RunId);
            Assert.IsNotNull(after);
            Assert.AreEqual((long)TimeSpan.FromMinutes(6).TotalMilliseconds, after.OwnerWaitMs);
            Assert.IsNull(after.AwaitingAnswerSince);
            Assert.IsNull(after.AnswerDeadline);
        }

        private IdeAnt BuildAnt(IModelGateway gateway, IRunInputAwaiter awaiter, TimeProvider clock, RunStore runStore, IRunPhaseRecorder recorder = null)
            => new(
                gateway,
                new ActionDispatcher([]),
                runStore,
                clock,
                new AllowAllApprovalGate(),
                new ApprovalOptions(),
                awaiter,
                AnswerTimeout,
                phaseRecorder: recorder);

        private static RunPhaseRecorder ActingRecorder(RunStore runStore, TimeProvider clock, Ulid runId)
        {
            var recorder = new RunPhaseRecorder(runStore, clock, NullLogger<RunPhaseRecorder>.Instance);
            recorder.Enter(runId, RunPhase.Acting);
            return recorder;
        }

        private ExecutionContract Contract()
        {
            // "dotnet --version" stands in for a green suite in an empty working dir. It runs no
            // test, so tests-pass is graded on its exit code alone, without the run-start test
            // check of AB#861 (TestsPassNeverFewerTests covers that).
            var planned = new Planner().Plan("make the failing test pass", _workingDir, Ulid.New());
            return planned with
            {
                Environment = planned.Environment with { TestCommand = "dotnet --version" },
                SuccessCriteria = [.. planned.SuccessCriteria.Select(c => c.Check is ExitCodeCheck exitCode ? c with { Check = exitCode with { RequireBaselineTests = false } } : c)],
                Timeout = new Duration(TimeLimit),
                MaxSteps = 10,
            };
        }

        private static Func<ModelRequest, ModelResponse> AskThenFinish(string question, int asks) => request =>
        {
            var priorAsks = request.Messages
                .Where(m => m.Role == MessageRole.Assistant)
                .SelectMany(m => m.Content)
                .OfType<ToolUseBlock>()
                .Count();
            return priorAsks < asks
                ? ToolUseResponse($"call-ask-{priorAsks}", "ask_owner", new JsonObject { ["question"] = question })
                : TextResponse("The tests pass.");
        };

        private static bool MentionsText(ModelRequest request, string text) => request.Messages
            .SelectMany(m => m.Content)
            .OfType<TextBlock>()
            .Any(t => t.Text.Contains(text, StringComparison.Ordinal));

        private static ModelResponse ToolUseResponse(string toolCallId, string toolName, JsonObject input)
            => new(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content:
                [
                    new TextBlock("I need the owner's input."),
                    new ToolUseBlock(toolCallId, toolName, JsonSerializer.SerializeToElement(input)),
                ],
                StopReason: StopReason.ToolUse,
                Usage: ZeroUsage(),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);

        private static ModelResponse TextResponse(string text)
            => new(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content: [new TextBlock(text)],
                StopReason: StopReason.EndTurn,
                Usage: ZeroUsage(),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);

        private static ModelUsage ZeroUsage() => new(
            InputTokens: 0, OutputTokens: 0,
            CacheReadTokens: 0, CacheCreationTokens: 0,
            Cost: new Money("USD", "0.000000"));

        private sealed class ManualClock(DateTimeOffset start) : TimeProvider
        {
            private DateTimeOffset _now = start;

            public void Advance(TimeSpan by) => _now += by;

            public override DateTimeOffset GetUtcNow() => _now;
        }

        // Each model turn costs `turn` of agent time.
        private sealed class ScriptedGateway(ManualClock clock, TimeSpan turn, Func<ModelRequest, ModelResponse> respond) : IModelGateway
        {
            public List<ModelRequest> Requests { get; } = [];

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                Requests.Add(request);
                clock.Advance(turn);
                return Task.FromResult(respond(request));
            }
        }

        // The owner takes `wait` to answer.
        private sealed class AdvancingAwaiter(ManualClock clock, string answer, TimeSpan wait, Func<RunProgress> observe = null) : IRunInputAwaiter
        {
            public int CallCount { get; private set; }

            public RunProgress SeenWhileWaiting { get; private set; }

            public Task<string> AwaitAnswerAsync(string runId, string question, TimeSpan timeout, CancellationToken ct)
            {
                CallCount++;
                SeenWhileWaiting ??= observe?.Invoke();
                clock.Advance(wait);
                return Task.FromResult(answer);
            }

            public bool TryResolve(string runId, string answer) => false;

            public bool TryGetPendingQuestion(string runId, out string question)
            {
                question = null;
                return false;
            }
        }

        // The owner never answers: the whole answer timeout passes, as RunInputAwaiter does.
        private sealed class TimingOutAwaiter(ManualClock clock) : IRunInputAwaiter
        {
            public TimeSpan Timeout { get; private set; }

            public Task<string> AwaitAnswerAsync(string runId, string question, TimeSpan timeout, CancellationToken ct)
            {
                Timeout = timeout;
                clock.Advance(timeout);
                return Task.FromException<string>(new TimeoutException($"No answer for run {runId} within {timeout.TotalSeconds:0.#}s; safe-pausing (no guessed answer)."));
            }

            public bool TryResolve(string runId, string answer) => false;

            public bool TryGetPendingQuestion(string runId, out string question)
            {
                question = null;
                return false;
            }
        }
    }
}
