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
}

public sealed record CompileScope(string Name, string WorkingDir, string ChannelId);
