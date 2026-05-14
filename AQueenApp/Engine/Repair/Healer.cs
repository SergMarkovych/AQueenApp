using AQueen.Types.Contracts;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Repair;

// Post-failure analysis. v1 implementation records the failure and does not
// auto-rewrite anything — see docs/00-MASTER.md §3 (Healer role table row).
//
// Real implementation lands in Phase 3.
public sealed class Healer
{
    public Task HandleAsync(
        FailureHandling failure,
        ExecutionContract contract,
        CancellationToken ct)
        => throw new NotImplementedException(
            "Healer.HandleAsync lands in Phase 3. Records the failure into "
            + "runs/<runId>/artifacts/ for human review; no auto-rewrites at v1.");
}
