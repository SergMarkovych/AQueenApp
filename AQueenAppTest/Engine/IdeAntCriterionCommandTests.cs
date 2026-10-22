using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants;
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
    // AB#843 end to end: the agent fixes the bug, the full suite goes green, but the
    // "a new regression test exists and passes" criterion (dotnet test --filter NegativeAdd)
    // was never met. Graded by the last plain exit code it passed and the run succeeded.
    [TestClass]
    public class IdeAntCriterionCommandTests
    {
        private const string NegativeAddFilter = "dotnet test --filter NegativeAdd";

        private string _root;
        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab843-ant-{Guid.NewGuid():N}");
            _runsRoot = Path.Combine(_root, "runs");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestMethod]
        public async Task RunAsync_GreenSuiteWithoutTheFilteredTest_DoesNotSucceed()
        {
            var workingDir = SampleProjectCopy.Create(Path.Combine(_root, "work"));
            var planned = ContractFactory.IdeContract(workingDir);
            var contract = planned with
            {
                SuccessCriteria =
                [
                    .. planned.SuccessCriteria,
                    new SuccessCriterion("negative-add-regression-test", "the new regression test for negative Add passes", new ExitCodeCheck(NegativeAddFilter, 0)),
                ],
            };
            var runStore = new RunStore(_runsRoot);
            var ant = new IdeAnt(
                new FakeModelGateway(ReadThenFixThenStop),
                new ActionDispatcher([new ListFilesHandler(), new ReadFileHandler(), new EditFileHandler(), new RunTestsHandler()]),
                runStore);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreNotEqual(OutcomeResult.Success, result.Result, "the filtered criterion was never met");
            Assert.AreEqual(CriterionStatus.Pass, Status(result, "tests-pass"), "the fix made the full suite green");
            Assert.AreEqual(CriterionStatus.Fail, Status(result, "negative-add-regression-test"));
            var journal = await runStore.ReadJournalAsync(contract.RunId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(
                journal.Any(e => string.Equals(e.Kind, "criterion-run " + NegativeAddFilter, StringComparison.Ordinal)),
                "the criterion's own command ran as a journaled activity");
        }

        private static CriterionStatus Status(AntRunResult result, string criterionId)
            => result.SuccessCriteria.Single(c => c.CriterionId == criterionId).Status;

        private static ModelResponse ReadThenFixThenStop(ModelRequest request)
        {
            var priorToolCalls = request.Messages
                .Where(m => m.Role == MessageRole.Assistant)
                .SelectMany(m => m.Content)
                .OfType<ToolUseBlock>()
                .Count();

            if (priorToolCalls == 0)
            {
                return ToolUse("call-read", "read_file", new JsonObject { ["path"] = "src/Calculator.cs" });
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
                return ToolUse("call-edit", "edit_file", new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldContent"] = readContent,
                    ["newContent"] = readContent.Replace("x - y", "x + y", StringComparison.Ordinal),
                });
            }

            return new ModelResponse(Ulid.New(), "fake-model", [new TextBlock("Done.")], StopReason.EndTurn, ZeroUsage(), 1, 1, 1);
        }

        private static ModelResponse ToolUse(string toolCallId, string toolName, JsonObject input)
            => new(
                Ulid.New(),
                "fake-model",
                [new ToolUseBlock(toolCallId, toolName, JsonSerializer.SerializeToElement(input))],
                StopReason.ToolUse,
                ZeroUsage(),
                1,
                1,
                1);

        private static ModelUsage ZeroUsage() => new(
            InputTokens: 0, OutputTokens: 0,
            CacheReadTokens: 0, CacheCreationTokens: 0,
            Cost: new Money("USD", "0.000000"));
    }
}
