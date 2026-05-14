using AQueen.App.Engine.Persistence;
using AQueen.Types.Contracts;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Repair;

// Post-failure analysis. v1 records the failure to runs/<runId>/artifacts/ for
// human review and does not auto-rewrite anything — see docs/00-MASTER.md §3.
public sealed class Healer
{
    private readonly RunStore _runStore;

    public Healer(RunStore runStore)
    {
        ArgumentNullException.ThrowIfNull(runStore);
        _runStore = runStore;
    }

    public Task HandleAsync(FailureHandling failure, ExecutionContract contract, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(failure);
        ArgumentNullException.ThrowIfNull(contract);
        return _runStore.WriteFailureArtifactAsync(contract.RunId, failure, ct);
    }
}
