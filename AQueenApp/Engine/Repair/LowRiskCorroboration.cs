using AQueen.Types.Contracts;
using AQueen.Types.Ids;

namespace AQueen.App.Engine.Repair;

// ADR-0023 owner decision 2026-10-27: the owner hint is trusted, not verified. A Light run's
// Low goes to the keyed audit sample only when a signal other than the hint corroborates it;
// otherwise the run is audited every time.
public interface ILowRiskCorroboration
{
    Task<bool> IsCorroboratedAsync(Ulid runId, ExecutionContract contract, CancellationToken ct);
}

// Today the owner hint is the only route to Low (GovernanceLaneResolver), so nothing
// corroborates it. A scorecard or a positive compiler signal replaces this registration.
public sealed class NoLowRiskCorroboration : ILowRiskCorroboration
{
    public Task<bool> IsCorroboratedAsync(Ulid runId, ExecutionContract contract, CancellationToken ct)
        => Task.FromResult(false);
}