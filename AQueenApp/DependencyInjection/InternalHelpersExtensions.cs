namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    /// <summary>
    /// Register helpers that live INSIDE this app (in-process collaborators).
    /// </summary>
    public static void AddInternalHelpers(this IServiceCollection services, IConfiguration configuration)
    {
        // IHttpClientFactory is needed by typed clients and any helper that ends up calling out.
        // Registering up front avoids 'Unable to resolve IHttpClientFactory' DI validation errors.
        services.AddHttpClient();

        // Register internal helpers here, e.g.:
        // services.AddSingleton<IInternalCacheHelper, InternalCacheHelper>();
    }
}
