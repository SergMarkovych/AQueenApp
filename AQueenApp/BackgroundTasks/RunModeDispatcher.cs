using AQueen.App.Engine.Baseline;
using AQueen.App.Engine.Deliberation;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.DependencyInjection;

namespace AQueen.App.BackgroundTasks
{
    // AB#555: routes a run to its orchestrator. Governed -> the full Queen
    // pipeline (unchanged). APrime -> the AB#554 ungoverned BaselineRunner.
    // Both are resolved from the supplied per-run scope. An unrecognized mode
    // (e.g. a future naked value, AB#527) fails loud BEFORE any execution rather
    // than silently behaving as Governed.
    public sealed class RunModeDispatcher : IRunModeDispatcher
    {
        public Task<Outcome> DispatchAsync(
            RunMode mode,
            Ulid runId,
            string goal,
            string workingDir,
            DomainContext domain,
            IServiceProvider scope,
            CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(scope);

            return mode switch
            {
                RunMode.Governed => scope.GetRequiredService<Queen>()
                    .RunAsync(runId, goal, workingDir, domain, ct),
                RunMode.APrime => scope.GetRequiredService<BaselineRunner>()
                    .RunAsync(runId, goal, workingDir, ct),
                _ => throw new NotSupportedException(
                    $"RunMode '{mode}' has no orchestrator (the naked path A is AB#527; an out-of-range value indicates data corruption)."),
            };
        }
    }
}
