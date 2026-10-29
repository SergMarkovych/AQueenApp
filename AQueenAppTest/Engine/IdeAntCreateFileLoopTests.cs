using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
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
    // AB#867 end to end: a scripted model adds a new source file and a new test file
    // with create_file under an add-only-tests contract, fixes the existing bug, and the
    // run succeeds. Real dispatcher, real handlers, real `dotnet test`, on a temp copy of
    // the SampleProject fixture.
    [TestClass]
    public class IdeAntCreateFileLoopTests
    {
        private const string MultiplierSource =
            "namespace SampleProject;\n\npublic static class Multiplier\n{\n    public static int Times(int x, int y) => x * y;\n}\n";

        private const string MultiplierTestsSource =
            "namespace SampleProject.Tests;\n\npublic class MultiplierTests\n{\n    [Fact]\n    public void Times_TwoAndThree_ReturnsSix() => Assert.Equal(6, Multiplier.Times(2, 3));\n}\n";

        private string _root;
        private string _workingDir;
        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab867-{Guid.NewGuid():N}");
            _workingDir = SampleProjectCopy.Create(_root);
            _runsRoot = Path.Combine(_root, "runs");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestMethod]
        public async Task Loop_CreatesSourceAndTestFiles_AndTheTestsPass()
        {
            var planner = new Planner();
            var runId = Ulid.New();
            var plan = planner.Plan("add Multiplier.Times with a test and make the tests pass", _workingDir, runId);
            var contract = planner.BuildContract(
                plan.Goal, _workingDir, runId, null,
                plan.SuccessCriteria.Where(c => c.Id == "tests-pass").ToList(),
                TestEditPolicy.AddOnly) with { MaxSteps = 8 };
            var requests = new List<ModelRequest>();
            var ant = new IdeAnt(
                new FakeModelGateway(request => { requests.Add(request); return Script(request); }),
                new ActionDispatcher([new ReadFileHandler(), new ReplaceInFileHandler(), new CreateFileHandler(), new RunTestsHandler()]),
                new RunStore(_runsRoot));

            var result = await ant.RunAsync(contract, null, CancellationToken.None);

            Assert.AreEqual(OutcomeResult.Success, result.Result, Describe(result));
            Assert.AreEqual(MultiplierSource, await File.ReadAllTextAsync(Path.Combine(_workingDir, "src", "Multiplier.cs")));
            Assert.AreEqual(MultiplierTestsSource, await File.ReadAllTextAsync(Path.Combine(_workingDir, "tests", "MultiplierTests.cs")));

            // The new test compiled against the new source and ran next to the old suite.
            var testRun = result.Ledger.Single(e => e.ChosenAction.Kind == ActionKind.RunTests);
            var stdout = testRun.ActualResult.Output.GetProperty("stdout").GetString();
            StringAssert.Matches(stdout, new Regex(@"Total:\s*4\b"), stdout);
            StringAssert.Matches(stdout, new Regex(@"Passed:\s*2\b"), stdout);
            Assert.IsFalse(stdout.Contains("Failed SampleProject.Tests.MultiplierTests", StringComparison.Ordinal), stdout);

            var diff = new LedgerDiffSnapshotter().Compute(runId, result.Ledger);
            var byPath = diff.Entries.ToDictionary(e => e.Path, e => e.Status);
            Assert.AreEqual(DiffStatus.Added, byPath["src/Multiplier.cs"]);
            Assert.AreEqual(DiffStatus.Added, byPath["tests/MultiplierTests.cs"]);
            Assert.AreEqual(DiffStatus.Modified, byPath["src/Calculator.cs"]);

            var tools = requests[0].Tools.Select(t => t.Name).ToList();
            CollectionAssert.Contains(tools, "create_file");
            StringAssert.Contains(string.Join("\n", requests[0].SystemPrompt.Select(p => p.Text)), "create_file");
        }

        // Each step is chosen from how many tool calls the conversation already holds.
        private static ModelResponse Script(ModelRequest request)
        {
            var priorToolCalls = request.Messages
                .Where(m => m.Role == MessageRole.Assistant)
                .SelectMany(m => m.Content)
                .OfType<ToolUseBlock>()
                .Count();

            return priorToolCalls switch
            {
                0 => Tool("c1", "create_file", new JsonObject { ["path"] = "src/Multiplier.cs", ["content"] = MultiplierSource }),
                1 => Tool("c2", "create_file", new JsonObject { ["path"] = "tests/MultiplierTests.cs", ["content"] = MultiplierTestsSource }),
                2 => Tool("c3", "run_tests", []),
                3 => Tool("c4", "read_file", new JsonObject { ["path"] = "src/Calculator.cs" }),
                4 => Tool("c5", "replace_in_file", new JsonObject { ["path"] = "src/Calculator.cs", ["oldString"] = "x - y", ["newString"] = "x + y" }),
                _ => Response([new TextBlock("The tests pass.")], StopReason.EndTurn),
            };
        }

        private static string Describe(AQueen.App.Engine.Ants.AntRunResult result)
            => string.Join(" | ", result.Ledger.Select(e => $"{e.StepNumber}:{e.ChosenAction.Kind}:{e.ActualResult.Status}:{e.ActualResult.Error}:{e.VerificationResult.Status}"))
                + " || " + string.Join(", ", result.SuccessCriteria.Select(c => $"{c.CriterionId}={c.Status}"));

        private static ModelResponse Tool(string id, string name, JsonObject input)
            => Response([new TextBlock("Working."), new ToolUseBlock(id, name, JsonSerializer.SerializeToElement(input))], StopReason.ToolUse);

        private static ModelResponse Response(IReadOnlyList<ContentBlock> content, StopReason stopReason)
            => new(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content: content,
                StopReason: stopReason,
                Usage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0.000000")),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);
    }
}
