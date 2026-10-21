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
}

public sealed record CompileScope(string Name, string WorkingDir, string ChannelId);
