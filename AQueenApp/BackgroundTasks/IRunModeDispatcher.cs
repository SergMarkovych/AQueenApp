using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.App.BackgroundTasks
{
    // AB#555: the execution seam the run-mode branch routes through. The executor
    // selects the orchestrator by the run's RunMode and the dispatcher resolves +
    // invokes it from the per-run scope. Extracting the branch behind this
    // interface keeps RunExecutionService testable without standing up the full
    // Queen dependency graph.
    public interface IRunModeDispatcher
    {
        // Executes the run with the orchestrator for mode. Must throw
        // NotSupportedException (before any execution) for a mode that has no
        // implementation — never silently fall back to the governed path.
        Task<Outcome> DispatchAsync(
            RunMode mode,
            Ulid runId,
            string goal,
            string workingDir,
            DomainContext domain,
            IServiceProvider scope,
            CancellationToken ct);
    }
}
