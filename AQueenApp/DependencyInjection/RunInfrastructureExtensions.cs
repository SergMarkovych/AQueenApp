using AQueen.App.BackgroundTasks;
using AQueen.App.Data.Runs;

namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    // Registers the HTTP-surface run infrastructure: the run index, the
    // background execution queue, and the hosted service that drains it.
    public static void AddRunInfrastructure(this IServiceCollection services)
    {
        // EF-backed run index. Singleton — EfRunIndex resolves short-lived
        // contexts per operation via IDbContextFactory, so there is no captive
        // scoped dependency. InMemoryRunIndex remains for tests.
        services.AddSingleton<IRunIndex, EfRunIndex>();
        services.AddSingleton<RunQueue>();
        services.AddHostedService<RunExecutionService>();
    }
}
