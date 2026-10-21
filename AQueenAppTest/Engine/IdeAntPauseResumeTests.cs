using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.BackgroundTasks;
using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.Mocks;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ADR-0021 D3: the IdeAnt half of a resumable pause. A timed-out ask_owner reports a
    // pause at its step; an answer later written into the journal as that step's
    // ask_owner activity replays with no prompt and no park, the loop continues live, and
    // the paused step's ledger gets the answer after the pause entry, once.
    [TestClass]
    public class IdeAntPauseResumeTests
    {
        private const string Question = "Which option should I use?";
        private const string HmacKey = "pause-resume-test-key-0123456789abcdef";

        private string _workingDir;
        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-pause-wd-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_workingDir);
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-pause-ant-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task TimedOutQuestion_ReportsAPauseAtItsStep_AndJournalsNoAnswer()
        {
            // Arrange
            var runId = Ulid.New();
            var runStore = SignedStore();
            var ant = BuildAnt(new AskOnStepOneGateway(), new CountingAwaiter(timeOut: true), runStore);

            // Act
            var result = await ant.RunAsync(Contract(runId), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(new AntPause(1, Question), result.Pause);
            Assert.AreEqual(StopCondition.AwaitingInputTimedOut, result.FailureHandling.StopCondition);
            var journal = await runStore.ReadJournalAsync(runId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsFalse(journal.Any(e => e.Kind == IdeAnt.AskOwnerKind), "a timed-out question records no answer");
            Assert.IsTrue(journal.Any(e => e.StepNumber == 1 && e.Kind == IdeAnt.AskOwnerPausedKind));
        }

        [TestMethod]
        public async Task AnswerJournaledForThePausedStep_ReplaysWithoutParking_AndTheLedgerGetsItAfterThePause()
        {
            // Arrange — pass 1 pauses on step 1; the owner's answer is then journaled the way
            // RunPauseService writes it.
            var runId = Ulid.New();
            var runStore = SignedStore();
            await BuildAnt(new AskOnStepOneGateway(), new CountingAwaiter(timeOut: true), runStore)
                .RunAsync(Contract(runId), null, CancellationToken.None).ConfigureAwait(false);
            await JournalAnswerAsync(runStore, runId, "use option B").ConfigureAwait(false);
            var awaiter = new CountingAwaiter(timeOut: true);
            var gateway = new AskOnStepOneGateway();

            // Act
            var result = await BuildAnt(gateway, awaiter, runStore)
                .RunAsync(Contract(runId), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, awaiter.CallCount, "the journaled answer replays: no prompt, no park");
            Assert.IsNull(result.Pause, "the resumed run goes past the question");
            Assert.AreEqual(2, gateway.FirstLiveStep, "step 1 replays; the loop continues live at step 2");
            Assert.IsTrue(gateway.SawText("use option B"), "the answer reaches the model as the next observation");
            var stepOne = (await runStore.ReadLedgerAsync(runId, CancellationToken.None).ConfigureAwait(false))
                .Where(e => e.StepNumber == 1)
                .Select(e => e.VerificationResult.Status)
                .ToList();
            CollectionAssert.AreEqual(new[] { VerificationStatus.Partial, VerificationStatus.Pass }, stepOne,
                "the paused step holds the pause, then the answer (the chain still verifies on read)");
        }

        [TestMethod]
        public async Task ASecondResumeAfterTheAnswerWasLedgered_DoesNotLedgerItAgain()
        {
            // Arrange — paused, answered, resumed once already.
            var runId = Ulid.New();
            var runStore = SignedStore();
            await BuildAnt(new AskOnStepOneGateway(), new CountingAwaiter(timeOut: true), runStore)
                .RunAsync(Contract(runId), null, CancellationToken.None).ConfigureAwait(false);
            await JournalAnswerAsync(runStore, runId, "use option B").ConfigureAwait(false);
            await BuildAnt(new AskOnStepOneGateway(killOnStep: 2), new CountingAwaiter(timeOut: true), runStore)
                .RunAsync(Contract(runId), null, CancellationToken.None)
                .ContinueWith(_ => { }, TaskScheduler.Default).ConfigureAwait(false);

            // Act — the host died at step 2; the run is resumed once more.
            await BuildAnt(new AskOnStepOneGateway(), new CountingAwaiter(timeOut: true), runStore)
                .RunAsync(Contract(runId), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var answers = (await runStore.ReadLedgerAsync(runId, CancellationToken.None).ConfigureAwait(false))
                .Count(e => e.StepNumber == 1 && e.VerificationResult.Status == VerificationStatus.Pass);
            Assert.AreEqual(1, answers, "the answer is ledgered once across resumes");
        }

        private RunStore SignedStore()
            => new(_runsRoot, new HmacLedgerChainSigner(new FixedSecretProvider(HmacLedgerChainSigner.KeyName, HmacKey)));

        private static Task JournalAnswerAsync(RunStore runStore, Ulid runId, string answer)
            => runStore.AppendActivityAsync(
                new ActivityJournalEntry(runId, 1, IdeAnt.AskOwnerKind, JsonSerializer.Serialize(answer), DateTimeOffset.UtcNow),
                CancellationToken.None);

        private static IdeAnt BuildAnt(IModelGateway gateway, IRunInputAwaiter awaiter, RunStore runStore)
            => new(
                gateway, new ActionDispatcher([]), runStore, TimeProvider.System,
                new AllowAllApprovalGate(), new ApprovalOptions(),
                awaiter, TimeSpan.FromMinutes(5));

        private ExecutionContract Contract(Ulid runId)
        {
            var contract = new AQueen.App.Engine.Deliberation.Planner().Plan("make the failing test pass", _workingDir, runId);
            return contract with
            {
                Environment = contract.Environment with { TestCommand = "dotnet --version" },
                SuccessCriteria = [],
                FailureConditions = [],
                MaxSteps = 2,
            };
        }

        // Step 1 asks the owner; later steps stop with text. KillOnStep throws on that
        // step's model call, simulating a host that died there.
        private sealed class AskOnStepOneGateway(int? killOnStep = null) : IModelGateway
        {
            private readonly List<ModelRequest> _requests = [];

            public int FirstLiveStep { get; private set; } = -1;

            public bool SawText(string text) => _requests
                .SelectMany(r => r.Messages)
                .SelectMany(m => m.Content)
                .OfType<TextBlock>()
                .Any(t => t.Text.Contains(text, StringComparison.Ordinal));

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                _requests.Add(request);
                if (FirstLiveStep < 0)
                {
                    FirstLiveStep = request.StepNumber;
                }

                if (killOnStep == request.StepNumber)
                {
                    throw new InvalidOperationException("simulated host death");
                }

                return Task.FromResult(request.StepNumber == 1
                    ? Response(new ToolUseBlock("call-ask", "ask_owner", JsonSerializer.SerializeToElement(new JsonObject { ["question"] = Question })), StopReason.ToolUse)
                    : Response(new TextBlock("Done."), StopReason.EndTurn));
            }

            private static ModelResponse Response(ContentBlock block, StopReason stop) => new(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content: [block],
                StopReason: stop,
                Usage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0.000000")),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);
        }

        private sealed class CountingAwaiter(bool timeOut) : IRunInputAwaiter
        {
            public int CallCount { get; private set; }

            public Task<string> AwaitAnswerAsync(string runId, string question, TimeSpan timeout, CancellationToken ct)
            {
                CallCount++;
                return timeOut
                    ? Task.FromException<string>(new TimeoutException("no answer; safe-pausing"))
                    : Task.FromResult("live answer");
            }

            public bool TryResolve(string runId, string answer) => false;

            public bool TryResolveSingle(string answer) => false;

            public bool TryGetPendingQuestion(string runId, out string question)
            {
                question = null;
                return false;
            }
        }
    }
}
