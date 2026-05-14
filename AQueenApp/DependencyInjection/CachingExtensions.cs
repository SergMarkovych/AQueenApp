using Microsoft.Extensions.Caching.StackExchangeRedis;

namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    public static void AddCaching(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddMemoryCache();

        var redis = configuration.GetConnectionString("Redis");
        if (!string.IsNullOrWhiteSpace(redis))
        {
            services.AddStackExchangeRedisCache(options => options.Configuration = redis);
        }
    }
}
