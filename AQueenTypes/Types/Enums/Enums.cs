using System.Text.Json;
using System.Text.Json.Serialization;

namespace AQueen.Types.Enums;

// Converter shims so each enum picks its own JSON naming policy via attribute.
public sealed class SnakeCaseLowerEnumConverter<TEnum> : JsonStringEnumConverter<TEnum>
    where TEnum : struct, Enum
{
    public SnakeCaseLowerEnumConverter() : base(JsonNamingPolicy.SnakeCaseLower) { }
}

public sealed class CamelCaseEnumConverter<TEnum> : JsonStringEnumConverter<TEnum>
    where TEnum : struct, Enum
{
    public CamelCaseEnumConverter() : base(JsonNamingPolicy.CamelCase) { }
}

public sealed class KebabCaseLowerEnumConverter<TEnum> : JsonStringEnumConverter<TEnum>
    where TEnum : struct, Enum
{
    public KebabCaseLowerEnumConverter() : base(JsonNamingPolicy.KebabCaseLower) { }
}

[JsonConverter(typeof(SnakeCaseLowerEnumConverter<ActionKind>))]
public enum ActionKind
{
    ReadFile,
    EditFile,
    RunTests,
    ListFiles,

    // AB#538: targeted find/replace edit (wire name replace_in_file). Replaces a
    // unique snippet in a file rather than rewriting the whole file. Unblocks
    // models that propose line-level edits.
    ReplaceInFile,

    // AB#449: a control-plane action (not a sandbox/file action). The model emits
    // it to ask the owner a free-text question mid-run; the IdeAnt loop resolves it
    // via IRunInputAwaiter rather than the action dispatcher. Wire name: ask_owner.
    AskOwner,

    // AB#867: adds a NEW file (wire name create_file). Refuses a path that already
    // exists, so it never bypasses edit_file's compare-and-swap.
    CreateFile,
}

[JsonConverter(typeof(JsonStringEnumConverter<AutonomyLevel>))]
public enum AutonomyLevel
{
    Bounded,
}

// AB#562: what a durable memory event records. Subject + Kind together form the
// conflict key the MemoryWriter checks before an append (see MemoryEvent).
[JsonConverter(typeof(SnakeCaseLowerEnumConverter<MemoryEventKind>))]
public enum MemoryEventKind
{
    Decision,
    Fact,
    Risk,
    Failure,
    ExecutorScorecard,
}

[JsonConverter(typeof(SnakeCaseLowerEnumConverter<RiskClass>))]
public enum RiskClass
{
    Low,
    Medium,
    High,
    Blocked,
}

// ADR-0023 D1: the governance profile a governed run executes under. Pascal-cased on the
// wire so outcome.json, the API and the bench rows share one vocabulary.
[JsonConverter(typeof(JsonStringEnumConverter<GovernanceLane>))]
public enum GovernanceLane
{
    Full,
    Light,
}

// AB#715 Phase 3: the run-code isolation a governed run executed under, always stamped on
// outcome.json: isolated-attested on an attested host, non-isolated on every other host.
[JsonConverter(typeof(JsonStringEnumConverter<RunIsolation>))]
public enum RunIsolation
{
    [JsonStringEnumMemberName("non-isolated")]
    NonIsolated,

    [JsonStringEnumMemberName("isolated-attested")]
    IsolatedAttested,
}

// ADR-0023 D3 F1-F6: the deterministic floor rules that raise a contract's effective
// risk class.
[JsonConverter(typeof(SnakeCaseLowerEnumConverter<RiskFloorRule>))]
public enum RiskFloorRule
{
    ActionSurface,
    WriteScope,
    NonIdempotentEffects,
    HumanGate,
    ConsequenceOfLoss,
    NotMachineCheckable,
}

[JsonConverter(typeof(SnakeCaseLowerEnumConverter<CompileRefusalCode>))]
public enum CompileRefusalCode
{
    NoObservableSignal,
    AmbiguityUnresolved,
    ToolSurfaceForbidden,
    RuleOfTwoViolation,
    GovernanceWeakening,
    BudgetImpossible,
    DraftInvalid,
}

[JsonConverter(typeof(SnakeCaseLowerEnumConverter<AmbiguityTrigger>))]
public enum AmbiguityTrigger
{
    UnverifiableCriterion,
    DivergenceProbe,
    UnderspecifiedSurface,
    BudgetConflict,
    ScopeCollision,
}

// ADR-0022 §9: Off = Planner only (the kill switch); Shadow = the compiler also runs and is
// recorded, never acted on; Live = the compiler is authoritative (Phase 4). The default stays Off.
[JsonConverter(typeof(SnakeCaseLowerEnumConverter<ContractCompilerMode>))]
public enum ContractCompilerMode
{
    Off,
    Shadow,
    Live,
}

// What one shadow compile observed. Compiled / Clarify / Refused are the would-be outcomes;
// the other three mean the compiler produced no outcome and the run went on without one.
[JsonConverter(typeof(SnakeCaseLowerEnumConverter<CompileShadowStatus>))]
public enum CompileShadowStatus
{
    Compiled,
    Clarify,
    Refused,
    Failed,
    TimedOut,
    BudgetExhausted,
}

[JsonConverter(typeof(SnakeCaseLowerEnumConverter<ToolClass>))]
public enum ToolClass
{
    Read,
    Write,
}

// AB#555: which orchestrator executes a run. Governed is the full Queen
// pipeline (the default, back-compat). APrime is the AB#554 scaffolded-
// ungoverned BaselineRunner baseline. The naked path (AB#527) is deliberately
// NOT a member — an unrecognized mode must fail loud at the executor, never
// silently behave as Governed.
[JsonConverter(typeof(SnakeCaseLowerEnumConverter<RunMode>))]
public enum RunMode
{
    Governed,
    APrime,
}

// ADR-0025: what the owner asked the run to do, chosen at start: "Fix a bug" (fix-bug, the
// default and what every run did before kinds existed) or "Add a feature" (add-feature).
[JsonConverter(typeof(KebabCaseLowerEnumConverter<TaskKind>))]
public enum TaskKind
{
    FixBug = 0,
    AddFeature = 1,
}

// ADR-0025: the wire names of TaskKind on the run-start request and the run.
public static class TaskKindNames
{
    public const string FixBug = "fix-bug";

    public const string AddFeature = "add-feature";

    public static bool TryParse(string value, out TaskKind kind)
    {
        switch (value)
        {
            case FixBug:
                kind = TaskKind.FixBug;
                return true;
            case AddFeature:
                kind = TaskKind.AddFeature;
                return true;
            default:
                kind = TaskKind.FixBug;
                return false;
        }
    }
}

// AB#836: where a run was started from, persisted at Register so run history can
// say "from Telegram". Set by the server, never by the caller: Dashboard for the
// same-origin web UI, Telegram for an inbox /goal, Api for any other HTTP client.
// Rows created before the column existed read back as null (unknown).
[JsonConverter(typeof(SnakeCaseLowerEnumConverter<RunSource>))]
public enum RunSource
{
    Dashboard,
    Telegram,
    Api,
}

// AB#824: why a run stopped or failed, recorded beside its Error text by every stop and fail
// write of the run index and derived from the engine's stop condition when a run completes on
// a limit. Persisted as the member name, so members may be reordered. Null on a run that has
// not ended, on an engine stop no value names (the outcome's stop condition describes it), and
// on rows recorded before the column existed, which read as unknown. Never rename or remove a
// member: EF's string converter throws on a stored value it does not know, which would break
// reading the run list. Add new members instead.
[JsonConverter(typeof(SnakeCaseLowerEnumConverter<RunStopReason>))]
public enum RunStopReason
{
    // The owner stopped it: dashboard Stop, /control stop, or a stop of a paused run.
    Owner,

    // The engine stopped it on a contract limit: cost, steps, tokens, or time.
    BudgetCost,
    BudgetSteps,
    BudgetTokens,
    Timeout,

    // A host shutdown interrupted it, or the startup pass after a restart could not resume it.
    HostRestart,

    // The executor refused its working directory (outside the allowed roots, or over the runs root).
    WorkingDirRefused,

    // A cancelled claude CLI delegate could not put the sandbox's protected files back.
    DelegateRestoreFailed,

    // The owner did not answer its question in time: a clarify round, or a pause that expired.
    NoAnswer,

    // It threw, or its journal or ledger failed verification (at run time or at startup).
    Error,
}

// AB#812: the pipeline stage a run is in, recorded to runs/<runId>/progress.json as
// each stage starts. Governed runs walk the Queen's stages; A-prime runs only
// Planning / Acting / Diff. The three terminal phases: Finished = an outcome was
// produced (including a governed failure/stopped outcome); Stopped = the run was
// cancelled (owner stop, host shutdown) before producing one; Failed = the run threw
// before producing one.
[JsonConverter(typeof(SnakeCaseLowerEnumConverter<RunPhase>))]
public enum RunPhase
{
    Planning,
    Recall,
    Acting,
    ReferenceTests,
    DomainChecks,
    Diff,
    Critic,
    Grading,
    Healing,
    Memory,
    Finished,
    Stopped,
    Failed,
}

[JsonConverter(typeof(SnakeCaseLowerEnumConverter<EnvironmentKind>))]
public enum EnvironmentKind
{
    Ide,
}

[JsonConverter(typeof(SnakeCaseLowerEnumConverter<ActionResultStatus>))]
public enum ActionResultStatus
{
    Ok,
    Error,
}

[JsonConverter(typeof(SnakeCaseLowerEnumConverter<VerificationStatus>))]
public enum VerificationStatus
{
    Pass,
    Fail,
    Partial,
}

// ADR-0025 (AB#876): Judged is a prose-only criterion of an "Add a feature" run with
// FeatureTasks:Enabled on. No machine check grades it: it neither passes nor fails in the loop, and
// the judge's score can only reject the run (Critic). Every other run never sees it.
[JsonConverter(typeof(SnakeCaseLowerEnumConverter<CriterionStatus>))]
public enum CriterionStatus
{
    Pass,
    Fail,
    Judged,
}

[JsonConverter(typeof(SnakeCaseLowerEnumConverter<OutcomeResult>))]
public enum OutcomeResult
{
    Success,
    Failure,
    Stopped,
}

[JsonConverter(typeof(SnakeCaseLowerEnumConverter<CriticVerdict>))]
public enum CriticVerdict
{
    Pass,
    Concerns,
    Fail,
}

// AB#776 / ADR-0020: the class of a reason the Critic floor sits above Pass.
[JsonConverter(typeof(SnakeCaseLowerEnumConverter<FloorCauseClass>))]
public enum FloorCauseClass
{
    Mechanical,
    Governance,
    Infrastructure,
    Visibility,
}

// ADR-0009 SemanticGrader verdict — observational only; cannot promote a
// mechanical Pass to Fail. The grader is shown the working-dir diff and
// the goal; it either confirms the diff plausibly implements the goal
// (Pass) or raises soft concerns about completeness/correctness that
// the mechanical `dotnet test exit 0` did not catch (Concerns).
[JsonConverter(typeof(SnakeCaseLowerEnumConverter<SemanticGrade>))]
public enum SemanticGrade
{
    Pass,
    Concerns,
}

// AB#532: the Gate-1 inline critic's decision. "proceed" is a no-op; "flag"
// injects a corrective nudge into the conversation so the model can self-
// correct. A single flag never hard-aborts — the stall detector owns abort.
[JsonConverter(typeof(SnakeCaseLowerEnumConverter<Gate1Decision>))]
public enum Gate1Decision
{
    Proceed,
    Flag,
}

[JsonConverter(typeof(CamelCaseEnumConverter<StopCondition>))]
public enum StopCondition
{
    VerificationFailed,
    ContractViolated,
    MaxStepsExceeded,
    TimeoutExceeded,
    TokenBudgetExceeded,
    CostBudgetExceeded,
    ModelError,

    // AB#449: an AskOwner action's wait for the owner's free-text answer elapsed
    // (or was cancelled) without a response. The run safe-pauses — no fabricated
    // answer is fed back into the loop.
    AwaitingInputTimedOut,

    // AB#532: the stall detector saw the SAME action signature (kind + canonical
    // input) repeat across K consecutive steps, or the same failing action recur
    // K times within the run even when interleaved — the run is looping uselessly.
    // Safe-pause (maps to OutcomeResult.Stopped), not a failure. Re-planning will
    // not break a deterministic loop, so the Stop assembly marks it not a Healer
    // candidate and escalates to the queen.
    Stuck,
}

[JsonConverter(typeof(SnakeCaseLowerEnumConverter<MessageRole>))]
public enum MessageRole
{
    User,
    Assistant,
}

[JsonConverter(typeof(SnakeCaseLowerEnumConverter<StopReason>))]
public enum StopReason
{
    EndTurn,
    ToolUse,
    MaxTokens,
    StopSequence,
    ModelError,
}

[JsonConverter(typeof(JsonStringEnumConverter<CacheStrategy>))]
public enum CacheStrategy
{
    None,
    CacheSystemAndTools,
}

// How the model is instructed to use the advertised tools.
[JsonConverter(typeof(JsonStringEnumConverter<ToolChoice>))]
public enum ToolChoice
{
    // Model decides whether to call a tool. Default.
    Auto,

    // Model MUST call one of the advertised tools. Forces structured output
    // for "answer-shaped" tools (e.g. submit_verdict) — thinking models
    // otherwise tend to reason past the answer without committing.
    Required,
}
