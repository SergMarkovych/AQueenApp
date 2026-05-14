using AQueen.Types.Configurations;

namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    public static void AddConfigurations(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AQueenSettings>(configuration.GetSection("AQueenSettings"));
    }
}
