using AQueen.App.Data;

namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    public static void AddRepositories(this IServiceCollection services)
    {
        services.AddScoped<ISampleRepository, SampleRepository>();
    }
}
