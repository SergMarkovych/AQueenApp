using AQueen.Types.Contracts;

namespace AQueen.App.DependencyInjection;

public static class DomainPackExtensions
{
    // Registers a domain pack and its verification evaluator through the
    // interfaces (never the concrete types) so the collection -> dictionary
    // idiom in DomainVerificationRunner resolves them; mirrors the
    // multi-IActionHandler registration in AddAgentEngine.
    public static IServiceCollection AddDomainPack<TPack, TEvaluator>(this IServiceCollection services)
        where TPack : class, IDomainPack
        where TEvaluator : class, IDomainVerificationEvaluator
    {
        services.AddScoped<IDomainPack, TPack>();
        services.AddScoped<IDomainVerificationEvaluator, TEvaluator>();
        return services;
    }
}
