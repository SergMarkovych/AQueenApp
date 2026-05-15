using AQueen.App.Business.Run;

namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    public static void AddFacades(this IServiceCollection services)
    {
        services.AddScoped<IRunFacade, RunFacade>();
    }
}
