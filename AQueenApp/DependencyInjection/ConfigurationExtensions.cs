using AQueen.Types.Configurations;

namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    public static void AddConfigurations(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AQueenSettings>(configuration.GetSection("AQueenSettings"));
        services.Configure<OllamaSettings>(configuration.GetSection("OllamaSettings"));
        services.Configure<LlamaCppSettings>(configuration.GetSection("LlamaCppSettings"));
        services.Configure<ModelGatewayOptions>(configuration.GetSection("ModelGateway"));
        services.Configure<ApprovalOptions>(configuration.GetSection(ApprovalOptions.SectionName));
    }
}
