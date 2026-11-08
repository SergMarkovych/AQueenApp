using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.App.BackgroundTasks;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Tests.TestBase;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ADR-0025 D3: a "Fix a bug" run sends the model exactly the text it did before task kinds
    // existed. The literals below were captured from IdeAnt before the prompts moved into a
    // template, so any drift in the system rules, the three loop nudges, Gate-1's role or the
    // escalation edit instruction fails here.
    [TestClass]
    public class IdeAntPromptGoldenTests
    {
        internal const string GoldenSystemRules =
            "You are the IDE Execution Ant for AQueen. You operate inside an ExecutionContract "
            + "with a bounded set of tools. Your goal: make the project's failing tests pass by "
            + "editing source files.\n"
            + "General rules:\n"
            + "- Start with list_files to discover the actual file structure of the working directory. "
            + "Do NOT guess paths from typical project conventions — the real layout often differs. "
            + "Drill into subdirectories with list_files before reading or editing files.\n"
            + "- All file paths in tool inputs MUST be RELATIVE to the working directory. "
            + "Use 'src/Foo.cs', NOT an absolute path like 'D:/...' or '/home/...'. "
            + "Absolute or rooted paths are rejected by the sandbox.\n"
            + "- Use read_file to inspect a source file before editing it.\n"
            + "- PREFER replace_in_file for targeted fixes: pass the exact snippet to change as "
            + "oldString (copied verbatim from read_file, with enough surrounding context that it is "
            + "UNIQUE in the file) and its replacement as newString. oldString must match EXACTLY ONCE — "
            + "if it is rejected as not-found or ambiguous, re-read the file and copy a longer unique snippet.\n"
            + "- Use edit_file only to rewrite a WHOLE file. You MUST pass the exact current whole-file content as "
            + "oldContent (the edit is a whole-file compare-and-swap). Copy oldContent verbatim "
            + "from what read_file returned — do not reformat, trim, or 'clean up' whitespace.\n"
            + "- Use run_tests to check progress.\n"
            + "- Make the SMALLEST change that makes the failing test pass. Edit only the specific "
            + "method(s) named or exercised by the failing test. Do NOT modify unrelated methods or "
            + "files, even if they look similar or you think they could be improved.\n"
            + "- After you read a file and identify the bug, immediately call replace_in_file (or edit_file "
            + "for a whole-file rewrite) with the fix — do not describe the fix in prose. Reply without a tool "
            + "call only when the tests already pass.\n"
            + "- When the tests pass, reply with a short confirmation and NO tool call.\n"
            + "- Use ask_owner ONLY when you are genuinely blocked on a decision a human must make "
            + "(ambiguous requirement, a choice with no safe default). The run pauses for the owner's "
            + "reply, which arrives as the next observation. Use it sparingly — avoid approval fatigue.\n"
            + "The next message lists the EXACT bounds for THIS contract. Any out-of-bounds "
            + "action is rejected by the sandbox, so stay inside them.";

        internal const string GoldenObservationTail = "\nDecide the next action to make the tests pass.";

        internal const string GoldenVerificationNudge = "Verification: test command exit code is 1. Continue or, if tests pass, stop.";

        internal const string GoldenOwnerAnswerNudge = "Owner answered: " + Answer + "\nContinue making the tests pass.";

        internal const string GoldenGate1Role =
            "You are Gate-1, a fast inline reviewer of an IDE coding agent's run. Given the "
            + "recent conversation, decide whether the run is on-track and the last action is "
            + "well-formed. Reply ONLY by calling gate_verdict: 'proceed' if fine, 'flag' with a "
            + "one-sentence reason if the agent is off-track or its last action is malformed.";

        internal const string GoldenNoToolCallNudge =
            "Your previous reply contained no tool call. To make progress you MUST respond "
            + "with a tool call — call edit_file with the corrected whole-file content to apply "
            + "the fix, or run_tests to check progress. Do not describe the change in prose.";

        internal const string GoldenCriteriaSection =
            "\n\nSuccess criteria (targets):\n"
            + "- discount-applies: a valid code lowers the total by its percentage\n\n"
            + "Allowed tools and their bounds:\n";

        internal const string Answer = "use the second option";

        internal static string GoldenEscalationPrompt(ExecutionContract contract)
            => "A local coding agent attempted this task and could not complete it. Take over and finish it.\n\n"
                + "Goal: " + contract.Goal + "\n\n"
                + "Make the project's test command pass: " + contract.Environment.TestCommand + "\n"
                + "Edit only source files needed to make the failing test pass. Do not modify the tests. "
                + "When you are done, run the test command and confirm it passes.";

        private string _workingDir;
        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-golden-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_workingDir, "src"));
            File.WriteAllText(Path.Combine(_workingDir, "src", "Calculator.cs"), "public static class Calculator { }\n");
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-golden-runs-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task FixBugRun_SendsTheGoldenPromptsNudgesGate1RoleAndEscalationPrompt()
        {
            // Arrange
            var contract = ScriptedRun.Contract(_workingDir, Ulid.New());
            var gateway = new ScriptedRun.Gateway();
            var escalation = new ScriptedRun.CapturingDelegate();
            var ant = ScriptedRun.Ant(gateway, new RunStore(_runsRoot), escalation);

            // Act
            await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            AssertGolden(contract, gateway, escalation);
        }

        [TestMethod]
        [DataRow(TaskKind.FixBug, false, DisplayName = "fix-bug, flag off")]
        [DataRow(TaskKind.FixBug, true, DisplayName = "fix-bug, flag on")]
        public async Task FixBugRun_FlagOnOrOff_SendsTheGoldenPrompts(TaskKind storedKind, bool featureTasksEnabled)
        {
            // Arrange
            var contract = ScriptedRun.Contract(_workingDir, Ulid.New());
            var gateway = new ScriptedRun.Gateway();
            var escalation = new ScriptedRun.CapturingDelegate();
            var ant = ScriptedRun.Ant(gateway, new RunStore(_runsRoot), escalation, ScriptedRun.Prompts(storedKind, featureTasksEnabled));

            // Act
            await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            AssertGolden(contract, gateway, escalation);
        }

        internal static void AssertGolden(ExecutionContract contract, ScriptedRun.Gateway gateway, ScriptedRun.CapturingDelegate escalation)
        {
            var step1 = gateway.Main(1);
            Assert.AreEqual(GoldenSystemRules, step1.SystemPrompt[0].Text);
            StringAssert.Contains(step1.SystemPrompt[1].Text, GoldenCriteriaSection);
            var observation = ScriptedRun.Text(step1.Messages[0]);
            Assert.IsTrue(observation.StartsWith("Observation:\n", StringComparison.Ordinal), observation);
            Assert.IsTrue(observation.EndsWith(GoldenObservationTail, StringComparison.Ordinal), observation);
            Assert.AreEqual(GoldenVerificationNudge, ScriptedRun.Text(gateway.Main(2).Messages[^1]));
            Assert.AreEqual(GoldenOwnerAnswerNudge, ScriptedRun.Text(gateway.Main(3).Messages[^1]));
            Assert.AreEqual(GoldenNoToolCallNudge, ScriptedRun.Text(gateway.Main(5).Messages[^1]));
            var gate1 = gateway.Gate1;
            Assert.IsNotNull(gate1, "Gate-1 runs on step 3.");
            Assert.AreEqual(1, gate1.SystemPrompt.Count);
            Assert.AreEqual(GoldenGate1Role, gate1.SystemPrompt[0].Text);
            Assert.IsNull(gate1.SystemPrompt[0].CacheControl);
            Assert.AreEqual(GoldenEscalationPrompt(contract), escalation.Prompt);
        }

        // The scripted run every golden and feature-prompt test drives: list_files, ask_owner,
        // read_file, a prose-only turn, list_files, never converging, so the observation,
        // verification, owner-answer and no-tool-call nudges, Gate-1 at step 3 and the escalation
        // prompt are all sent.
        internal static class ScriptedRun
        {
            public static string FailingCommand => OperatingSystem.IsWindows() ? "cmd /c exit 1" : "false";

            // The Planner's contract: tests frozen (no new test may be created).
            public static ExecutionContract Contract(string workingDir, Ulid runId)
            {
                var planned = new AQueen.App.Engine.Deliberation.Planner().Plan(Goal, workingDir, runId);
                return planned with
                {
                    Environment = planned.Environment with { TestCommand = FailingCommand },
                    SuccessCriteria = Criteria,
                    FailureConditions = [],
                    MaxSteps = 5,
                };
            }

            // A contract that lets the run add new tests (ADR-0025 AD-1 add-only test edits). The
            // test roots come from project discovery, so the working dir gets a test project.
            public static ExecutionContract AddOnlyTestsContract(string workingDir, Ulid runId)
            {
                var testProject = Path.Combine(workingDir, "tests", "Feature.Tests", "Feature.Tests.csproj");
                Directory.CreateDirectory(Path.GetDirectoryName(testProject)!);
                File.WriteAllText(testProject, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
                var built = new AQueen.App.Engine.Deliberation.Planner().BuildContract(
                    Goal, workingDir, runId, null, Criteria, AQueen.App.Engine.Deliberation.TestEditPolicy.AddOnlyInTestRoots);
                return built with
                {
                    Environment = built.Environment with { TestCommand = FailingCommand },
                    MaxSteps = 5,
                };
            }

            private const string Goal = "add a discount code to the order total";

            private static IReadOnlyList<SuccessCriterion> Criteria =>
            [
                new SuccessCriterion("discount-applies", "a valid code lowers the total by its percentage", new ExitCodeCheck(FailingCommand, 0)),
                new SuccessCriterion("hidden-guard", "holdout guard text", new ExitCodeCheck(FailingCommand, 0), Holdout: true),
            ];

            public static IdeAnt Ant(IModelGateway gateway, RunStore runStore, CapturingDelegate escalation, IAntPromptTemplateResolver prompts = null, IFeatureProof featureProof = null, IProcessLauncher launcher = null)
                => new(
                    gateway,
                    Dispatcher(),
                    runStore,
                    TimeProvider.System,
                    new AllowAllApprovalGate(),
                    new ApprovalOptions(),
                    new AnsweringAwaiter(),
                    TimeSpan.FromSeconds(30),
                    escalation,
                    new EscalationSettings { Enabled = true },
                    processLauncher: launcher,
                    promptTemplates: prompts,
                    featureProof: featureProof);

            public static IAntPromptTemplateResolver Prompts(TaskKind storedKind, bool featureTasksEnabled)
                => new AntPromptTemplateResolver(
                    new FixedTaskKind(storedKind),
                    Options.Create(new FeatureTasksOptions { Enabled = featureTasksEnabled }));

            private static ActionDispatcher Dispatcher() => new(
            [
                new ListFilesHandler(),
                new ReadFileHandler(),
                new EditFileHandler(),
                new RunTestsHandler(),
            ]);

            public static string Text(Message message)
                => string.Concat(message.Content.OfType<TextBlock>().Select(t => t.Text));

            internal sealed class Gateway(int? killOnStep = null) : IModelGateway
            {
                private readonly Dictionary<int, ModelRequest> _main = [];

                public ModelRequest Gate1 { get; private set; }

                public ModelRequest Main(int step) => _main[step];

                public int MainCalls => _main.Count;

                public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
                {
                    ArgumentNullException.ThrowIfNull(request);
                    if (string.Equals(request.CallerActorId, "gate1", StringComparison.Ordinal))
                    {
                        Gate1 ??= request with { Messages = [.. request.Messages] };
                        return Task.FromResult(ToolUse("gate", "gate_verdict", new JsonObject { ["verdict"] = "proceed", ["reason"] = "fine" }));
                    }

                    if (killOnStep is { } kill && request.StepNumber == kill)
                    {
                        throw new InvalidOperationException($"simulated kill at step {kill}");
                    }

                    _main[request.StepNumber] = request with { Messages = [.. request.Messages] };
                    return Task.FromResult(request.StepNumber switch
                    {
                        1 => ToolUse("c1", "list_files", new JsonObject { ["path"] = "." }),
                        2 => ToolUse("c2", "ask_owner", new JsonObject { ["question"] = "Which option?" }),
                        3 => ToolUse("c3", "read_file", new JsonObject { ["path"] = "src/Calculator.cs" }),
                        4 => Prose(),
                        _ => ToolUse("c5", "list_files", new JsonObject { ["path"] = "src" }),
                    });
                }

                private static ModelResponse Prose() => new(
                    CallId: Ulid.New(),
                    ModelId: "fake-model",
                    Content: [new TextBlock("I would change the method.")],
                    StopReason: StopReason.EndTurn,
                    Usage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0.000000")),
                    Attempt: 1,
                    DurationMs: 1,
                    TotalDurationMs: 1);

                private static ModelResponse ToolUse(string id, string name, JsonObject input) => new(
                    CallId: Ulid.New(),
                    ModelId: "fake-model",
                    Content: [new ToolUseBlock(id, name, JsonSerializer.SerializeToElement(input))],
                    StopReason: StopReason.ToolUse,
                    Usage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0.000000")),
                    Attempt: 1,
                    DurationMs: 1,
                    TotalDurationMs: 1);
            }

            internal sealed class CapturingDelegate : IClaudeCliDelegate
            {
                public string Prompt { get; private set; }

                public Task<DelegateResult> RunAsync(string taskPrompt, string sandboxDir, DelegateCallContext call, CancellationToken ct)
                {
                    Prompt = taskPrompt;
                    return Task.FromResult(new DelegateResult(Succeeded: false, Diff: [], Notes: "fake", CostUsd: 0m, NumTurns: 1, EscapeDetected: false));
                }
            }

            private sealed class AnsweringAwaiter : IRunInputAwaiter
            {
                public Task<string> AwaitAnswerAsync(string runId, string question, TimeSpan timeout, CancellationToken ct)
                    => Task.FromResult(Answer);

                public bool TryResolve(string runId, string answer) => false;

                public bool TryGetPendingQuestion(string runId, out string question)
                {
                    question = null;
                    return false;
                }
            }
        }
    }
}
