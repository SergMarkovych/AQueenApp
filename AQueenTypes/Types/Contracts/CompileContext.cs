using AQueen.Types.Enums;

namespace AQueen.Types.Contracts;

public sealed record CompileContext
{
    public const int MaxClarifyRounds = 2;

    public static CompileContext Default { get; } = new();

    public IReadOnlyList<SuccessCriterion> PinnedCriteria { get; init; } = [];

    public TestBaseline Baseline { get; init; } = TestBaseline.NotCaptured;

    public IReadOnlyList<CompileScope> ForeignScopes { get; init; } = [];

    public int ClarifyRounds { get; init; }

    public IReadOnlyList<string> KnownTests { get; init; } = [];

    // ADR-0022 Phase 4: the caller tried to list the working dir's tests and could not, so a
    // --filter the compiler cannot decide is a repair-class draft fault, not an owner question.
    public bool KnownTestsUnavailable { get; init; }

    // AB#766 (ADR-0022 Phase 5 precondition): the caller tried to capture the run-start test
    // baseline and could not, so nothing shows a machine check fails before the work. Trigger 1
    // fails closed: such a check binds the goal only when a pinned criterion or a new test does.
    public bool BaselineUnavailable { get; init; }

    // AB#766: the run-start listing ran and named no test. A new test's filter then cannot pass
    // before the work, so it binds the goal; a plain suite run passes on nothing and does not.
    public bool NoTestsAtStart { get; init; }

    // AB#904 (ADR-0025): the run's task kind, AddFeature only while FeatureTasks:Enabled is on.
    // FixBug, the default, compiles exactly as before task kinds reached the compiler.
    public TaskKind TaskKind { get; init; }
}

public sealed record CompileScope(string Name, string WorkingDir, string ChannelId);
