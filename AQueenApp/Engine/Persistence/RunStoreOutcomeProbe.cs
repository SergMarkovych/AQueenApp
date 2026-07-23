using AQueen.Types.Ids;

namespace AQueen.App.Engine.Persistence;

// AB#747: production IRunOutcomeProbe — delegates to RunStore.HasOutcome so the
// outcome.json path convention stays in one place.
public sealed class RunStoreOutcomeProbe(RunStore runStore) : IRunOutcomeProbe
{
    private readonly RunStore _runStore = runStore ?? throw new ArgumentNullException(nameof(runStore));

    public bool HasOutcome(Ulid runId) => _runStore.HasOutcome(runId);
}
