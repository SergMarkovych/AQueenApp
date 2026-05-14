using AQueen.App.Data;
using AQueen.App.DependencyInjection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AQueen.Tests;

public class ServiceHelper
{
    private readonly ServiceProvider _serviceProvider;

    public ServiceHelper()
    {
        _serviceProvider = ConfiguredServices().BuildServiceProvider();
    }

    public T GetRequiredService<T>()
    {
        return _serviceProvider.GetRequiredService<T>();
    }

    private static ServiceCollection ConfiguredServices()
    {
        var services = new ServiceCollection();

        var configuration = BuildConfiguration();
        services.AddSingleton<IConfiguration>(configuration);

        services.AddScoped<IWebHostEnvironment, MockWebHostingEnvironment>();

        services.AddCaching(configuration);
        services.AddConfigurations(configuration);

        // Swap SqlServer for InMemory in tests so they run without a real DB.
        services.AddDbContext<AQueenContext>(options => options.UseInMemoryDatabase("AQueen-tests"));

        services.AddRepositories();
        services.AddFacades();
        services.AddApplicationServices();
        services.AddInternalHelpers(configuration);
        services.AddExternalHelpers(configuration);

        services.AddLogging()
            .AddMemoryCache()
            .AddHttpContextAccessor();

        return services;
    }

    private static IConfiguration BuildConfiguration()
    {
        var builder = new ConfigurationBuilder()
            .SetBasePath(LocalConfig.WebHostingEnvironmentRoot)
            .AddJsonFile(LocalConfig.AppSettingsPath, optional: true, reloadOnChange: true)
            .AddJsonFile(LocalConfig.AppSettingsDevelopmentPath, optional: true, reloadOnChange: true)
            .AddJsonFile(LocalConfig.AppSettingsUnitTestPath, optional: true, reloadOnChange: true)
            .AddEnvironmentVariables();

        return builder.Build();
    }
}
