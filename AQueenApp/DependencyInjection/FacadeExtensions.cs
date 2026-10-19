using AQueen.App.Business.Project;
using AQueen.App.Business.Run;
using AQueen.App.Business.SystemModel;

namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    public static void AddFacades(this IServiceCollection services)
    {
        services.AddScoped<IRunFacade, RunFacade>();
        services.AddScoped<IProjectFacade, ProjectFacade>();
        services.AddScoped<ISystemFacade, SystemFacade>();
    }
}
