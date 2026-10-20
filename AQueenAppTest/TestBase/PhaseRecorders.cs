using AQueen.App.Engine.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AQueen.Tests.TestBase
{
    // AB#827/#828: the real RunPhaseRecorder over a test RunStore, for the facade and
    // the startup scan, which record a terminal phase for a run no executor drives.
    internal static class PhaseRecorders
    {
        public static IRunPhaseRecorder For(RunStore runStore)
            => new RunPhaseRecorder(runStore, TimeProvider.System, NullLogger<RunPhaseRecorder>.Instance);

        public static IServiceScopeFactory ScopesFor(RunStore runStore)
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => For(runStore));
            return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        }
    }
}
