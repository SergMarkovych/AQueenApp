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
    // AB#43: read-only actions (list_files, read_file, run_tests) with no
    // matching verification rule must yield VerificationStatus.Pass, not
    // Partial. Smoke bench on 2026-05-18 caught the bug — the agent's
    // opening list_files (driven by the system prompt) got Partial, the
    // Healer treated Partial as terminal, and runs died at step 1 before
    // any fix could be attempted.
    [TestClass]
    public class IdeAntVerificationTests
    {
        private string _fixtureDir;
        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _fixtureDir = LocateFixture();
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-runs-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task RunAsync_ListFilesAction_WithNoMatchingRule_RecordsPassNotPartial()
        {
            // Scripted gateway: first call returns list_files, second returns
            // text (no tool call) to stop the loop. The IdeAnt's verification
            // branch evaluates list_files — there is no rule matching it
            // (v1 contract only configures post-edit-tests for edit_file).
            // Pre-AB#43 behavior: VerificationStatus.Partial. Post-fix: Pass.
            var ant = BuildAnt(ScriptListFilesThenStop);

            var result = await ant.RunAsync(IdeContract(_fixtureDir), null, CancellationToken.None).ConfigureAwait(false);

            var listFilesEntry = result.Ledger
                .First(e => e.ChosenAction.Kind == ActionKind.ListFiles);
            Assert.AreEqual(VerificationStatus.Pass, listFilesEntry.VerificationResult.Status,
                "list_files without a matching rule must record Pass (read-only, no post-state to verify).");
            StringAssert.Contains(listFilesEntry.VerificationResult.Details, "read-only",
                "Details should label the action as read-only so the audit trail is clear.");
        }

        [TestMethod]
        public async Task RunAsync_ListFilesAction_DoesNotShortCircuitLoopAtStep1()
        {
            // The downstream consequence of AB#43: pre-fix, list_files at
            // step 1 returned Partial → Stop(VerificationFailed) → run died
            // at step 1, gateway called exactly once. Post-fix, list_files
            // returns Pass → loop continues to step 2 where the model
            // returns text-stop → gateway called at least twice. (Whether
            // the final outcome is Failure-due-to-unsatisfied-criteria is
            // separate; the load-bearing invariant here is "list_files
            // alone doesn't terminate the loop at step 1".)
            var callCount = 0;
            var gateway = new FakeModelGateway(req =>
            {
                callCount++;
                return ScriptListFilesThenStop(req);
            });
            var runStore = new RunStore(_runsRoot);
            var dispatcher = new ActionDispatcher(
            [
                new ListFilesHandler(),
                new ReadFileHandler(),
                new EditFileHandler(),
                new RunTestsHandler(),
            ]);
            var ant = new IdeAnt(gateway, dispatcher, runStore);

            var result = await ant.RunAsync(IdeContract(_fixtureDir), null, CancellationToken.None).ConfigureAwait(false);

            Assert.IsTrue(callCount >= 2,
                $"Gateway must be called at least twice: once for list_files, once for the stop decision. Got {callCount}. " +
                "Pre-AB#43 the loop terminated at step 1 because list_files returned VerificationStatus.Partial.");

            // And the failure (if any) must NOT be attributable to the
            // list_files verification: its details should NOT contain the
            // pre-fix wording "no verification rule applies".
            if (result.FailureHandling?.VerificationFailure is { } verifFail)
            {
                Assert.IsFalse(verifFail.Details.Contains("no verification rule applies", StringComparison.Ordinal),
                    $"FailureHandling.VerificationFailure should not cite the list_files no-rule-applies path. Got: {verifFail.Details}");
            }
        }

        [TestMethod]
        public async Task RunAsync_EditFileAction_WithoutMatchingRule_StillRecordsPartial()
        {
            // Symmetric: read-only-pass behavior must NOT regress the
            // mutating-action case. An edit_file with no matching rule is a
            // genuine contract gap and must still surface as Partial so the
            // gap is visible in the audit trail.
            var ant = BuildAnt(ScriptEditFileThenStop);
            var contractWithoutEditRule = IdeContract(_fixtureDir) with { VerificationRules = [] };

            var result = await ant.RunAsync(contractWithoutEditRule, null, CancellationToken.None).ConfigureAwait(false);

            var editEntry = result.Ledger
                .FirstOrDefault(e => e.ChosenAction.Kind == ActionKind.EditFile);
            Assert.IsNotNull(editEntry, "Expected an edit_file ledger entry from the scripted flow.");
            Assert.AreEqual(VerificationStatus.Partial, editEntry.VerificationResult.Status,
                "edit_file without a matching rule is a real contract gap; must surface as Partial.");
            StringAssert.Contains(editEntry.VerificationResult.Details, "no verification rule applies",
                "Partial detail message should retain the original wording so the gap is searchable.");
        }

        private IdeAnt BuildAnt(Func<ModelRequest, ModelResponse> respond)
        {
            var gateway = new FakeModelGateway(respond);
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

        private static ModelResponse ScriptListFilesThenStop(ModelRequest request)
        {
            var priorToolCalls = request.Messages
                .Where(m => m.Role == MessageRole.Assistant)
                .SelectMany(m => m.Content)
                .OfType<ToolUseBlock>()
                .Count();

            if (priorToolCalls == 0)
            {
                var input = new JsonObject { ["path"] = "." };
                return ToolUseResponse("call-list", "list_files", input, "Exploring layout.");
            }
            return TextResponse("Done exploring.");
        }

        private static ModelResponse ScriptEditFileThenStop(ModelRequest request)
        {
            var priorToolCalls = request.Messages
                .Where(m => m.Role == MessageRole.Assistant)
                .SelectMany(m => m.Content)
                .OfType<ToolUseBlock>()
                .Count();

            if (priorToolCalls == 0)
            {
                // Use a path the SampleProject fixture has. The edit's content
                // doesn't need to be valid — we're testing the verification
                // branch, not the editor. EditFileHandler will probably error
                // on stale oldContent, which still exercises the Partial
                // branch via the "actionResult not Ok" path. To make the test
                // robust, point at a real file with a real-ish swap.
                var input = new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldContent"] = "x - y",
                    ["newContent"] = "x + y",
                };
                return ToolUseResponse("call-edit", "edit_file", input, "Fixing.");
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
