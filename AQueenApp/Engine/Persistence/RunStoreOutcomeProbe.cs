using AQueen.Types.Contracts;
using AQueen.Types.Ids;

namespace AQueen.App.Engine.Persistence;

// AB#747: production IRunOutcomeProbe — delegates to RunStore so the run-tree path
// conventions stay in one place.
public sealed class RunStoreOutcomeProbe(RunStore runStore) : IRunOutcomeProbe
{
    private readonly RunStore _runStore = runStore ?? throw new ArgumentNullException(nameof(runStore));

    public bool HasOutcome(Ulid runId) => _runStore.HasOutcome(runId);

    public Task<OutcomeReadResult> ReadOutcomeAsync(Ulid runId, CancellationToken ct) => _runStore.ReadOutcomeWithVerificationAsync(runId, ct);

    public Task<ExecutionContract> ReadContractAsync(Ulid runId, CancellationToken ct) => _runStore.ReadContractAsync(runId, ct);
}
