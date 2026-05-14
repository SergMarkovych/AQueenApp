using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;
using AQueen.App.Engine.ModelGateway;

namespace AQueen.App.Engine.Repair;

// Post-run review of the ledger against the contract. v1 verdict is one of
// pass / concerns / fail with a short rationale; heuristic checks layer on
// in Phase 4.
//
// Real implementation lands in Phase 3.
public sealed class Critic
{
    private readonly IModelGateway _gateway;

    public Critic(IModelGateway gateway)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        _gateway = gateway;
    }

    public Task<(CriticVerdict Verdict, string Notes)> ReviewAsync(
        ExecutionContract contract,
        IReadOnlyList<ExecutionLedgerEntry> ledger,
        CancellationToken ct)
        => throw new NotImplementedException(
            "Critic.ReviewAsync lands in Phase 3. Reads ledger + contract, "
            + "returns pass | concerns | fail with rationale.");
}
