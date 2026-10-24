using AQueen.App.Business.SystemModel;

namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    public static void AddApplicationServices(this IServiceCollection services)
    {
        // Modern .NET 8+ time abstraction. Inject `TimeProvider` instead of using
        // `DateTime.UtcNow` directly so tests can freeze/advance time.
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton<IHostStartTime, HostStartTime>();

        services.AddHttpContextAccessor();
    }
}
