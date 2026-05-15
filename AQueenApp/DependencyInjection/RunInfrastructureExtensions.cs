using AQueen.App.BackgroundTasks;
using AQueen.App.Data.Runs;

namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    // Registers the HTTP-surface run infrastructure: the run index, the
    // background execution queue, and the hosted service that drains it.
    public static void AddRunInfrastructure(this IServiceCollection services)
    {
        // In-memory at v1 — Phase E swaps in an EF-backed IRunIndex.
        services.AddSingleton<IRunIndex, InMemoryRunIndex>();
        services.AddSingleton<RunQueue>();
        services.AddHostedService<RunExecutionService>();
    }
}
