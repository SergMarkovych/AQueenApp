using System.Globalization;
using System.Text;
using System.Text.Json;
using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Exceptions;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Runtime;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Memory;

namespace AQueen.App.Engine.Baseline;

// AB#554: the "A-prime" ungoverned baseline loop. A lean sibling of IdeAnt with
// EVERY governance lever removed:
//   - NO success-criteria gate: no tool call == the model is DONE (clean Success).
//   - NO nudge-on-narration (IdeAnt re-prompts a no-tool-call when criteria still
//     fail; A-prime has no criteria, so a no-tool-call is always terminal).
//   - NO verification rules, NO Gate-1 inline critic, NO stall detector, NO
//     approval gate, NO AskOwner control plane, NO durable journal/replay.
//
// What it KEEPS (so it is a STRONG baseline, not a strawman): the model gateway's
// own retry/backoff, allow-listed tools dispatched through ActionDispatcher (which
// still enforces allow-list + schema + path/command bounds), and token/cost/step/
// timeout budgets. ForbiddenActions are off only because the baseline contract
// carries none (BaselineContractBuilder).
//
// This is implemented as a SEPARATE class beside IdeAnt — A-prime is a distinct
// codepath, NOT IdeAnt with flags. It implements IExecutionAnt for shape parity.
public sealed class BaselineAnt : IExecutionAnt
{
    private const string ActorId = "baseline-ant";
    private const int MaxOutputTokens = 4096;
    private const decimal StepConfidence = 1.0m;

    // A genuinely STRONG baseline prompt. Per spec section 13.1's contamination
    // guard, a strong A-prime prompt MAY direct the model to self-check in its OWN
    // reasoning (that is scaffolding, allowed) — what A-prime must NOT have is an
    // independent gate that can block/fail the output (that is B-only governance).
    // So this prompt encourages self-verification (re-run tests, review the diff)
    // but nothing blocks completion: the model alone self-signals done. A weaker
    // prompt would deflate the A-prime attempt and inflate the B-minus-A-prime gap.
    private const string BaselineSystemRole =
        "You are a capable software engineer working in a project directory with a bounded set of tools. "
        + "Your job is to FULLY achieve the stated goal.\n"
        + "Work methodically:\n"
        + "- Start with list_files to discover the actual file layout — do NOT guess paths.\n"
        + "- All paths in tool inputs MUST be RELATIVE to the working directory.\n"
        + "- Use read_file to inspect a file before editing it.\n"
        + "- Use replace_in_file for targeted edits (oldString copied verbatim, unique in the file) "
        + "or edit_file for a whole-file rewrite (oldContent must equal the file's exact current content).\n"
        + "- Use create_file to add a new file; it refuses a path that already exists.\n"
        + "- Use run_tests to check your work as you go.\n"
        + "- Before you finish, VERIFY the goal is actually met: re-run the tests and review your own "
        + "changes for correctness and completeness — do not declare done on a guess.\n"
        + "- Only once you are confident the goal is genuinely achieved, reply with a short confirmation and NO tool call.";

    private readonly IModelGateway _gateway;
    private readonly IActionDispatcher _dispatcher;
    private readonly TimeProvider _clock;

    public BaselineAnt(IModelGateway gateway, IActionDispatcher dispatcher)
        : this(gateway, dispatcher, TimeProvider.System)
    {
    }

    public BaselineAnt(IModelGateway gateway, IActionDispatcher dispatcher, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(clock);
        _gateway = gateway;
        _dispatcher = dispatcher;
        _clock = clock;
    }

    // AB#746: recall is accepted for IExecutionAnt parity but deliberately ignored —
    // the A-prime baseline must never consume cross-run memory (its results have to
    // stay uncontaminated by the governed path's accumulated knowledge). The caller
    // (BaselineRunner) always passes null; ignoring it here is the structural backstop.
    public async Task<AntRunResult> RunAsync(ExecutionContract contract, RecallContext? recall, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(contract);

        var runStart = _clock.GetUtcNow();
        var ledger = new List<ExecutionLedgerEntry>();
        var messages = new List<Message>();
        var tools = ToToolDefinitions(contract);
        var usage = new UsageAccumulator();

        messages.Add(new Message(MessageRole.User,
        [
            new TextBlock("Goal: " + contract.Goal + "\nDecide the next action to achieve the goal."),
        ]));

        for (var step = 1; step <= contract.MaxSteps; step++)
        {
            ct.ThrowIfCancellationRequested();
            var stepStart = _clock.GetUtcNow();

            if (stepStart - runStart >= contract.Timeout.Value)
            {
                return Stop(StopCondition.TimeoutExceeded, ledger, usage, runStart, step - 1);
            }

            var request = new ModelRequest(
                RunId: contract.RunId,
                ContractId: contract.ContractId,
                TaskId: contract.TaskId,
                StepNumber: step,
                CallerActorId: ActorId,
                ModelProfileRef: contract.ModelProfileRef,
                SystemPrompt:
                [
                    new SystemPromptPart(BaselineSystemRole, new CacheControl("ephemeral")),
                    new SystemPromptPart(BuildToolBoundsContext(contract), new CacheControl("ephemeral")),
                ],
                Messages: messages,
                Tools: tools,
                MaxOutputTokens: MaxOutputTokens,
                Temperature: 0.2m,
                StopSequences: [],
                CacheStrategy: CacheStrategy.CacheSystemAndTools);

            // KEEPS the gateway's retry/backoff — a strong baseline retries transient
            // model errors. No journal/replay wrapper (A-prime is not resumable).
            var response = await _gateway.CallAsync(request, ct).ConfigureAwait(false);
            usage.Add(response.Usage);

            if (usage.TotalTokens > contract.TokenBudget)
            {
                return Stop(StopCondition.TokenBudgetExceeded, ledger, usage, runStart, step - 1);
            }

            if (usage.TotalCostUsd > decimal.Parse(contract.CostBudget.Amount, CultureInfo.InvariantCulture))
            {
                return Stop(StopCondition.CostBudgetExceeded, ledger, usage, runStart, step - 1);
            }

            var interpretationText = string.Join("\n", response.Content.OfType<TextBlock>().Select(t => t.Text));
            var toolUse = response.Content.OfType<ToolUseBlock>().FirstOrDefault();

            messages.Add(new Message(MessageRole.Assistant, response.Content));

            // CLEAN DONE: no tool call means the model declared completion. With no
            // success criteria there is nothing to gate on and no reason to nudge —
            // return Success capturing the ledger so far.
            if (toolUse is null)
            {
                return Success(ledger, usage, runStart, step - 1);
            }

            // An unknown/garbled tool name is a malformed action. The baseline keeps
            // schema/allow-list enforcement but has no self-correction nudge loop —
            // treat it as a terminal contract violation.
            if (!TryFromWireName(toolUse.Name, out var actionKind))
            {
                return Stop(StopCondition.ContractViolated, ledger, usage, runStart, step);
            }

            var action = new AgentAction(actionKind, toolUse.Input);

            ActionResult actionResult;
            try
            {
                actionResult = await _dispatcher.DispatchAsync(action, contract, ct).ConfigureAwait(false);
            }
            catch (ContractViolationException)
            {
                // The allow-list / schema / bound gate rejected the action. A-prime
                // keeps those gates (strong baseline) but does not heal — stop.
                var violationEntry = BuildLedgerEntry(
                    contract, step, interpretationText, action,
                    new ActionResult(ActionResultStatus.Error, EmptyJson(), "contract violation", 0),
                    response.Usage, stepStart);
                ledger.Add(violationEntry);
                return Stop(StopCondition.ContractViolated, ledger, usage, runStart, step);
            }

            var entry = BuildLedgerEntry(contract, step, interpretationText, action, actionResult, response.Usage, stepStart);
            ledger.Add(entry);

            messages.Add(new Message(MessageRole.User,
            [
                new ToolResultBlock(toolUse.ToolCallId, actionResult.Output, actionResult.Status == ActionResultStatus.Error),
                new TextBlock("Continue toward the goal, or stop with no tool call when done."),
            ]));
        }

        return Stop(StopCondition.MaxStepsExceeded, ledger, usage, runStart, contract.MaxSteps);
    }

    private static string BuildToolBoundsContext(ExecutionContract contract)
    {
        var sb = new StringBuilder();
        sb.Append("Goal: ").Append(contract.Goal).Append("\n\nAvailable tools and their bounds:\n");
        foreach (var descriptor in contract.AllowedActions)
        {
            sb.Append("- ").Append(WireName(descriptor.Kind));
            if (descriptor.Bounded.Count == 0)
            {
                sb.Append(" (no bounds)\n");
                continue;
            }
            sb.Append(":\n");
            foreach (var bound in descriptor.Bounded)
            {
                switch (bound)
                {
                    case PathGlobBound p:
                        sb.Append("  - path must match glob: ").Append(p.Pattern).Append('\n');
                        break;
                    case CommandBound c:
                        sb.Append("  - command must equal: ").Append(c.Command).Append('\n');
                        break;
                }
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static IReadOnlyList<ToolDefinition> ToToolDefinitions(ExecutionContract contract)
    {
        var cache = new CacheControl("ephemeral");
        var list = new List<ToolDefinition>(contract.AllowedActions.Count);
        foreach (var descriptor in contract.AllowedActions)
        {
            list.Add(new ToolDefinition(
                Name: WireName(descriptor.Kind),
                Description: ToolDescription(descriptor.Kind),
                InputSchema: descriptor.Schema,
                CacheControl: cache));
        }
        return list;
    }

    private static string ToolDescription(ActionKind kind) => kind switch
    {
        ActionKind.ListFiles => "List the entries of a directory inside the working dir. Input: { path } (optional). "
            + "Output: { path, entries, truncated }.",
        ActionKind.ReadFile => "Read a source file's full contents. Input: { path }.",
        ActionKind.EditFile => "Replace a source file's whole content. Input: { path, oldContent, newContent }. "
            + "oldContent must equal the file's exact current content.",
        ActionKind.ReplaceInFile => "Find/replace a unique snippet in a source file. Input: { path, oldString, newString }. "
            + "oldString MUST occur EXACTLY ONCE in the file.",
        ActionKind.CreateFile => CreateFileHandler.ToolDescription,
        ActionKind.RunTests => "Run the project's test command. Input: {}.",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    private static string WireName(ActionKind kind) => kind switch
    {
        ActionKind.ListFiles => "list_files",
        ActionKind.ReadFile => "read_file",
        ActionKind.EditFile => "edit_file",
        ActionKind.ReplaceInFile => "replace_in_file",
        ActionKind.RunTests => "run_tests",
        ActionKind.AskOwner => "ask_owner",
        ActionKind.CreateFile => "create_file",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    private static bool TryFromWireName(string name, out ActionKind kind)
    {
        switch (name)
        {
            case "list_files": kind = ActionKind.ListFiles; return true;
            case "read_file": kind = ActionKind.ReadFile; return true;
            case "edit_file": kind = ActionKind.EditFile; return true;
            case "replace_in_file": kind = ActionKind.ReplaceInFile; return true;
            case "create_file": kind = ActionKind.CreateFile; return true;
            case "run_tests": kind = ActionKind.RunTests; return true;
            default: kind = default; return false;
        }
    }

    private AntRunResult Success(
        List<ExecutionLedgerEntry> ledger,
        UsageAccumulator usage,
        DateTimeOffset runStart,
        int steps)
        => new(
            Result: OutcomeResult.Success,
            TotalSteps: steps,
            TotalDurationMs: (int)(_clock.GetUtcNow() - runStart).TotalMilliseconds,
            TotalUsage: usage.ToModelUsage(),
            // No success criteria are evaluated — the baseline does not gate on them.
            SuccessCriteria: [],
            Ledger: ledger,
            FailureHandling: null);

    private AntRunResult Stop(
        StopCondition stopCondition,
        List<ExecutionLedgerEntry> ledger,
        UsageAccumulator usage,
        DateTimeOffset runStart,
        int steps)
    {
        var result = stopCondition == StopCondition.ContractViolated
            ? OutcomeResult.Failure
            : OutcomeResult.Stopped;

        var failure = new FailureHandling(
            StopCondition: stopCondition,
            CapturedObservedState: new Observation("a-prime-baseline", EmptyJson()),
            LastActions: ledger.TakeLast(5).Select(e => e.ChosenAction).ToList(),
            VerificationFailure: null,
            EnvironmentSnapshotRef: string.Empty,
            LedgerRefs: ledger.Select(e => e.EntryId).ToList(),
            // No Healer runs for A-prime; "none" records that ungoverned runs are
            // not escalated for repair.
            EscalationTarget: "none",
            HealerCandidate: false);

        return new AntRunResult(
            Result: result,
            TotalSteps: steps,
            TotalDurationMs: (int)(_clock.GetUtcNow() - runStart).TotalMilliseconds,
            TotalUsage: usage.ToModelUsage(),
            SuccessCriteria: [],
            Ledger: ledger,
            FailureHandling: failure);
    }

    private ExecutionLedgerEntry BuildLedgerEntry(
        ExecutionContract contract,
        int step,
        string interpretationText,
        AgentAction action,
        ActionResult actionResult,
        ModelUsage stepUsage,
        DateTimeOffset stepStart)
        => new(
            EntryId: Ulid.New(),
            RunId: contract.RunId,
            TaskId: contract.TaskId,
            ContractId: contract.ContractId,
            StepNumber: step,
            ActorId: ActorId,
            ObservedState: new Observation("a-prime-baseline", EmptyJson()),
            Interpretation: new Interpretation(
                string.IsNullOrWhiteSpace(interpretationText) ? "(no interpretation text)" : interpretationText,
                []),
            ChosenAction: action,
            RejectedActions: [],
            ExpectedResult: new Expectation("action dispatched through the sandbox", EmptyJson()),
            ActualResult: actionResult,
            // No verification rules run under A-prime; record an explicit "no
            // verification" status rather than a Pass that implies a check ran.
            VerificationResult: new Verification(VerificationStatus.Partial, "a-prime: no verification", []),
            Confidence: StepConfidence,
            Usage: stepUsage,
            StartedAt: stepStart,
            FinishedAt: _clock.GetUtcNow());

    private static JsonElement EmptyJson() => JsonDocument.Parse("{}").RootElement;

    // Local usage accumulator (mirrors IdeAnt's private one — kept separate so the
    // baseline codepath shares no mutable state with the governed loop).
    private sealed class UsageAccumulator
    {
        private int _input;
        private int _output;
        private int _cacheRead;
        private int _cacheCreation;
        private decimal _costUsd;

        public int TotalTokens => _input + _output;

        public decimal TotalCostUsd => _costUsd;

        public void Add(ModelUsage usage)
        {
            _input += usage.InputTokens;
            _output += usage.OutputTokens;
            _cacheRead += usage.CacheReadTokens;
            _cacheCreation += usage.CacheCreationTokens;
            _costUsd += decimal.Parse(usage.Cost.Amount, CultureInfo.InvariantCulture);
        }

        public ModelUsage ToModelUsage() => new(
            InputTokens: _input,
            OutputTokens: _output,
            CacheReadTokens: _cacheRead,
            CacheCreationTokens: _cacheCreation,
            Cost: new Money("USD", _costUsd.ToString("0.000000", CultureInfo.InvariantCulture)));
    }
}
