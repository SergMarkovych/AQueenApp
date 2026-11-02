using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.BackgroundTasks;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#449: the AskOwner control-plane action in the IdeAnt loop. The model emits
    // ask_owner with a free-text question; the loop parks on IRunInputAwaiter (the
    // AB#438 seam) until the owner answers via the Comms /answer path, then feeds the
    // answer back as the next observation. A timeout/cancel safe-pauses the run with
    // NO fabricated answer. Drives the real dispatcher + file handlers against the
    // SampleProject fixture with only the LLM and the awaiter faked, so the action's
    // effect on the conversation, ledger, and run outcome is observed end-to-end.
    [TestClass]
    public class IdeAntAskOwnerTests
    {
        private string _sampleRoot;
        private string _fixtureDir;
        private string _calculatorPath;
        private string _originalCalculator;
        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _sampleRoot = Path.Combine(Path.GetTempPath(), $"aqueen-sample-{Guid.NewGuid():N}");
            _fixtureDir = SampleProjectCopy.Create(_sampleRoot);
            _calculatorPath = Path.Combine(_fixtureDir, "src", "Calculator.cs");
            _originalCalculator = File.ReadAllText(_calculatorPath);
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-runs-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_sampleRoot, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task AskOwner_CallsAwaitAnswer_WithQuestionAndRunId()
        {
            // Phase 1 — Retrieve: a contract with a known RunId and an awaiter that
            // captures the call.
            const string question = "Which operator should add use, + or -?";
            var awaiter = new FakeRunInputAwaiter("use +");
            var contract = IdeContract(_fixtureDir);
            var ant = BuildAnt(AskThenStop(question), awaiter);

            // Phase 2 — Capture: run the loop (the script asks once, then stops).
            _ = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            // Phase 3/4 — Action already ran; assert the awaiter was consulted with
            // the model's question and the contract's RunId.
            Assert.AreEqual(1, awaiter.CallCount, "AskOwner should consult the awaiter exactly once.");
            Assert.AreEqual(question, awaiter.LastQuestion, "The owner's question must be the model's question text.");
            Assert.AreEqual(contract.RunId.ToString(), awaiter.LastRunId, "The awaiter must be keyed by the contract's RunId.");
        }

        [TestMethod]
        public async Task AskOwner_Answer_BecomesNextObservation()
        {
            // The owner's answer must be fed back into the loop so the model sees it
            // on the following step. The fake gateway records every request; the
            // post-ask request must carry the answer text.
            const string answer = "use the + operator";
            var awaiter = new FakeRunInputAwaiter(answer);
            var gateway = new RecordingFakeModelGateway(AskThenStop("Which operator?"));
            var ant = BuildAnt(gateway, awaiter);

            _ = await ant.RunAsync(IdeContract(_fixtureDir), null, CancellationToken.None).ConfigureAwait(false);

            // The request AFTER the ask must contain the answer in its messages.
            var sawAnswer = gateway.Requests
                .SelectMany(r => r.Messages)
                .SelectMany(m => m.Content)
                .OfType<TextBlock>()
                .Any(t => t.Text.Contains(answer, StringComparison.Ordinal));
            Assert.IsTrue(sawAnswer, "The owner's answer must be fed back to the model as the next observation.");
        }

        [TestMethod]
        public async Task AskOwner_Timeout_SafePauses_NoFabricatedAnswer()
        {
            // The awaiter throws TimeoutException (no answer arrived). The run must
            // safe-pause: Stopped outcome, AwaitingInputTimedOut, no edit applied,
            // and the loop must NOT continue past the ask (no fabricated answer).
            var awaiter = new ThrowingRunInputAwaiter(new TimeoutException("no answer within 1h; safe-pausing"));
            var gateway = new RecordingFakeModelGateway(AskThenEditThenStop("Which operator?"));
            var ant = BuildAnt(gateway, awaiter);

            var result = await ant.RunAsync(IdeContract(_fixtureDir), null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Stopped, result.Result, "A timed-out AskOwner safe-pauses (Stopped), not failure.");
            Assert.IsNotNull(result.FailureHandling);
            Assert.AreEqual(StopCondition.AwaitingInputTimedOut, result.FailureHandling.StopCondition);

            var afterRun = await File.ReadAllTextAsync(_calculatorPath).ConfigureAwait(false);
            Assert.AreEqual(_originalCalculator, afterRun, "Safe-pause must stop before the scripted edit — no fabricated answer drove an action.");

            // The model was asked exactly once: the initial ask. The loop stopped
            // before re-prompting, so no second request fed any answer back.
            Assert.AreEqual(1, gateway.Requests.Count, "The loop must stop at the ask; it must not continue past a safe-pause.");

            var askEntry = result.Ledger.LastOrDefault(e => e.ChosenAction.Kind == ActionKind.AskOwner);
            Assert.IsNotNull(askEntry, "A ledger entry must record the AskOwner safe-pause.");
            Assert.AreEqual(VerificationStatus.Partial, askEntry.VerificationResult.Status);
        }

        [TestMethod]
        public void Contract_AdvertisesAskOwner_AsToolWithQuestionSchema()
        {
            // The model must see ask_owner among the available actions, with a
            // required `question` field, so it knows the action exists and its shape.
            var contract = IdeContract(_fixtureDir);

            var descriptor = contract.AllowedActions.FirstOrDefault(a => a.Kind == ActionKind.AskOwner);
            Assert.IsNotNull(descriptor, "The contract must advertise AskOwner as an allowed action.");

            var schema = descriptor.Schema;
            Assert.IsTrue(
                schema.TryGetProperty("properties", out var props) && props.TryGetProperty("question", out _),
                "The AskOwner schema must declare a 'question' property.");
            Assert.IsTrue(
                schema.TryGetProperty("required", out var required)
                    && required.EnumerateArray().Any(e => e.GetString() == "question"),
                "The AskOwner schema must require 'question'.");
        }

        [TestMethod]
        public async Task AskOwner_AdvertisedAsTool_ToTheModel()
        {
            // The advertised tool list the model actually receives must include
            // ask_owner — assert against the live ModelRequest.Tools.
            var awaiter = new FakeRunInputAwaiter("use +");
            var gateway = new RecordingFakeModelGateway(AskThenStop("Which operator?"));
            var ant = BuildAnt(gateway, awaiter);

            _ = await ant.RunAsync(IdeContract(_fixtureDir), null, CancellationToken.None).ConfigureAwait(false);

            var firstRequest = gateway.Requests[0];
            Assert.IsTrue(
                firstRequest.Tools.Any(t => t.Name == "ask_owner"),
                "The model's advertised tool list must include ask_owner.");
        }

        private IdeAnt BuildAnt(Func<ModelRequest, ModelResponse> respond, IRunInputAwaiter awaiter)
            => BuildAnt(new RecordingFakeModelGateway(respond), awaiter);

        private IdeAnt BuildAnt(IModelGateway gateway, IRunInputAwaiter awaiter)
        {
            var runStore = new RunStore(_runsRoot);
            var dispatcher = new ActionDispatcher(
            [
                new ListFilesHandler(),
                new ReadFileHandler(),
                new EditFileHandler(),
                new RunTestsHandler(),
            ]);
            return new IdeAnt(
                gateway,
                dispatcher,
                runStore,
                TimeProvider.System,
                new AllowAllApprovalGate(),
                new AQueen.Types.Configurations.ApprovalOptions(),
                awaiter,
                TimeSpan.FromMinutes(5));
        }

        private static ExecutionContract IdeContract(string workingDir)
            => ContractFactory.IdeContract(workingDir);

        // Scripted model: ask the owner a question, then stop with no tool call once
        // the answer has been observed.
        private static Func<ModelRequest, ModelResponse> AskThenStop(string question) => request =>
        {
            var priorToolCalls = PriorToolCalls(request);
            if (priorToolCalls == 0)
            {
                var input = new JsonObject { ["question"] = question };
                return ToolUseResponse("call-ask", "ask_owner", input, "I need the owner's input.");
            }
            return TextResponse("Thanks, proceeding.");
        };

        // Scripted model: ask, then (if it ever resumes) edit. Used by the timeout
        // test to prove the loop NEVER reaches the edit on a safe-pause.
        private static Func<ModelRequest, ModelResponse> AskThenEditThenStop(string question) => request =>
        {
            var priorToolCalls = PriorToolCalls(request);
            if (priorToolCalls == 0)
            {
                var input = new JsonObject { ["question"] = question };
                return ToolUseResponse("call-ask", "ask_owner", input, "I need the owner's input.");
            }
            if (priorToolCalls == 1)
            {
                var fixedContent = File.ReadAllText(Path.Combine(LocateFixture(), "src", "Calculator.cs"))
                    .Replace("x - y", "x + y", StringComparison.Ordinal);
                var input = new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldContent"] = "ignored-should-never-run",
                    ["newContent"] = fixedContent,
                };
                return ToolUseResponse("call-edit", "edit_file", input, "Applying the fix.");
            }
            return TextResponse("Done.");
        };

        private static int PriorToolCalls(ModelRequest request) => request.Messages
            .Where(m => m.Role == MessageRole.Assistant)
            .SelectMany(m => m.Content)
            .OfType<ToolUseBlock>()
            .Count();

        private static ModelResponse ToolUseResponse(string toolCallId, string toolName, JsonObject input, string thought)
            => new(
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

        // Records every request so a test can inspect the advertised tools and the
        // messages fed back after an action.
        private sealed class RecordingFakeModelGateway(Func<ModelRequest, ModelResponse> respond) : IModelGateway
        {
            public List<ModelRequest> Requests { get; } = [];

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                Requests.Add(request);
                return Task.FromResult(respond(request));
            }
        }

        // Captures the AwaitAnswerAsync arguments and returns a scripted answer.
        private sealed class FakeRunInputAwaiter(string answer) : IRunInputAwaiter
        {
            public int CallCount { get; private set; }
            public string LastRunId { get; private set; } = string.Empty;
            public string LastQuestion { get; private set; } = string.Empty;

            public Task<string> AwaitAnswerAsync(string runId, string question, TimeSpan timeout, CancellationToken ct)
            {
                CallCount++;
                LastRunId = runId;
                LastQuestion = question;
                return Task.FromResult(answer);
            }

            public bool TryResolve(string runId, string answer) => false;

            public bool TryGetPendingQuestion(string runId, out string question)
            {
                question = null;
                return false;
            }
        }

        // Throws on await (timeout/cancel) to drive the safe-pause path.
        private sealed class ThrowingRunInputAwaiter(Exception toThrow) : IRunInputAwaiter
        {
            public Task<string> AwaitAnswerAsync(string runId, string question, TimeSpan timeout, CancellationToken ct)
                => Task.FromException<string>(toThrow);

            public bool TryResolve(string runId, string answer) => false;

            public bool TryGetPendingQuestion(string runId, out string question)
            {
                question = null;
                return false;
            }
        }
    }
}
