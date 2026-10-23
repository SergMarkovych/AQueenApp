using AQueen.App.Engine.Runtime;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    // AB#845 / ADR-0024 D1: the single launcher every agent-executed command and the host's
    // own git go through. Singletons: the launcher is stateless, and the containment tracks
    // the jobs still open, so disposing it at host shutdown kills every running tree.
    public static void AddProcessLauncher(this IServiceCollection services)
    {
        services.TryAddSingleton(_ => ProcessContainment.ForCurrentPlatform());
        services.TryAddSingleton<IProcessLauncher, ProcessLauncher>();
    }
}
