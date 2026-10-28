using AQueen.App.Business.Project;
using AQueen.App.Business.Run;
using AQueen.App.Business.SystemModel;

namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    public static void AddFacades(this IServiceCollection services)
    {
        services.AddScoped<IRunFacade, RunFacade>();

        // ADR-0025 Ship. Scoped: it uses the scoped ICompensator.
        services.AddScoped<IShipFacade, ShipFacade>();
        services.AddScoped<IProjectFacade, ProjectFacade>();
        services.AddScoped<ISystemFacade, SystemFacade>();
    }
}
