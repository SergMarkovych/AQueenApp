using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Repair;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.Mocks;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // End-to-end exercise of the agent runtime loop against the real
    // SampleProject fixture, with only the LLM faked. Real dispatcher, real
    // file handlers, real `dotnet test` subprocesses. Proves: Queen ->
    // Planner -> IdeAnt loop -> Critic -> Outcome, and that the loop actually
    // turns the fixture's failing test green.
    [TestClass]
    public class RuntimeLoopTests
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
            try
            {
                Directory.Delete(_runsRoot, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }

        [TestMethod]
        public async Task Queen_RunAsync_FixesFailingTest_AndWritesRunTree()
        {
            var fakeGateway = new FakeModelGateway(Respond);
            var runStore = new RunStore(_runsRoot);
            var planner = new Planner();
            var dispatcher = new ActionDispatcher(
            [
                new ListFilesHandler(),
                new ReadFileHandler(),
                new EditFileHandler(),
                new RunTestsHandler(),
            ]);
            var ant = new IdeAnt(fakeGateway, dispatcher, runStore);
            var critic = new Critic(fakeGateway);
            var healer = new Healer(runStore);
            var recall = new MemoryRecall(
                new MemoryStore(Path.Combine(_runsRoot, "memory")),
                Options.Create(new RecallOptions()));
            var provenanceResolver = new MemoryProvenanceResolver(new RunStoreOutcomeProbe(runStore));
            var queen = new Queen(planner, critic, healer, ant, runStore, new LedgerDiffSnapshotter(), new SemanticGrader(fakeGateway), new ReferenceTestsRunner(), new DomainVerificationRunner([], []), recall, provenanceResolver, NullLogger<Queen>.Instance);

            var goal = $"Make all tests in {_fixtureDir} pass without modifying test files.";
            var runId = Ulid.New();
            var outcome = await queen.RunAsync(runId, goal, _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);

            // The loop drove the fix.
            Assert.AreEqual(OutcomeResult.Success, outcome.Result,
                $"Expected Success; got {outcome.Result}. Critic notes: {outcome.CriticNotes}");
            var patched = await File.ReadAllTextAsync(_calculatorPath).ConfigureAwait(false);
            StringAssert.Contains(patched, "x + y",
                "Calculator.cs should have been patched to the correct operator.");

            // The run tree was written.
            var runDir = runStore.RunDirectory(outcome.RunId);
            Assert.IsTrue(File.Exists(Path.Combine(runDir, "contract.json")), "contract.json missing");
            Assert.IsTrue(File.Exists(Path.Combine(runDir, "ledger.jsonl")), "ledger.jsonl missing");
            Assert.IsTrue(File.Exists(Path.Combine(runDir, "outcome.json")), "outcome.json missing");
            Assert.IsTrue(File.Exists(Path.Combine(runDir, "outcome.md")), "outcome.md missing");

            // AB#746 ablation purity: recall is disarmed (default RecallOptions), so the
            // governed spine is byte-identical to the pre-recall path — RecallAsync
            // returns null and no recall.json is written. (The disabled-path prompt is
            // asserted to keep exactly its two parts in
            // IdeAntPromptTests.RunAsync_FirstStep_SendsContractContextInSystemPrompt.)
            Assert.IsFalse(File.Exists(Path.Combine(runDir, "recall.json")),
                "recall.json must NOT be written when recall is disabled.");

            // Ledger has at least the read + edit steps.
            var ledgerLines = await File.ReadAllLinesAsync(Path.Combine(runDir, "ledger.jsonl")).ConfigureAwait(false);
            Assert.IsTrue(ledgerLines.Length >= 2, $"Expected >= 2 ledger entries; got {ledgerLines.Length}.");

            // Critic ran and rendered a verdict.
            Assert.AreEqual(CriticVerdict.Pass, outcome.CriticVerdict);

            // No failure handling on a successful run.
            Assert.IsNull(outcome.FailureHandling);

            // The gateway was called for each loop step plus the critic review.
            Assert.IsTrue(fakeGateway.CallCount >= 3,
                $"Expected >= 3 gateway calls (>=2 loop steps + 1 critic); got {fakeGateway.CallCount}.");
        }

        // Scripted model behavior: read Calculator.cs, then edit it with the
        // operator fix, then stop. The critic request answers via the
        // submit_verdict tool — matches the Critic's tool-call protocol.
        private static ModelResponse Respond(ModelRequest request)
        {
            if (string.Equals(request.CallerActorId, "critic", StringComparison.Ordinal))
            {
                var verdictInput = new JsonObject
                {
                    ["verdict"] = "pass",
                    ["notes"] = "Operator typo fixed; tests green.",
                };
                return ToolUseResponse("call-verdict", "submit_verdict", verdictInput,
                    "Goal met; tests pass; tests/ untouched.");
            }

            var priorToolCalls = request.Messages
                .Where(m => m.Role == MessageRole.Assistant)
                .SelectMany(m => m.Content)
                .OfType<ToolUseBlock>()
                .Count();

            if (priorToolCalls == 0)
            {
                // First decision: read the buggy source file.
                var input = new JsonObject { ["path"] = "src/Calculator.cs" };
                return ToolUseResponse("call-read", "read_file", input, "Reading Calculator.cs to find the bug.");
            }

            if (priorToolCalls == 1)
            {
                // We have read the file — its content is in the last tool result.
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
                return ToolUseResponse("call-edit", "edit_file", input, "Fixing the operator typo: x - y should be x + y.");
            }

            // Tests should be green now — stop with no tool call.
            return TextResponse("Tests pass. Done.");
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
                Usage: FakeUsage(),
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
                Usage: FakeUsage(),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);
        }

        private static ModelUsage FakeUsage() => new(
            InputTokens: 100,
            OutputTokens: 40,
            CacheReadTokens: 0,
            CacheCreationTokens: 0,
            Cost: new Money("USD", "0.000300"));

        private static string LocateFixture()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AQueenApp.slnx")))
            {
                dir = dir.Parent;
            }
            if (dir is null)
            {
                throw new InvalidOperationException("Could not locate AQueenApp repo root from test base directory.");
            }
            return Path.Combine(dir.FullName, "tests", "Fixtures", "SampleProject");
        }
    }
}
