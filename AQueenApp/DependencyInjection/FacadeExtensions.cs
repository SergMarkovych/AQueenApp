using AQueen.App.Business.Sample;

namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    public static void AddFacades(this IServiceCollection services)
    {
        services.AddScoped<ISampleFacade, SampleFacade>();
    }
}
