using AQueen.App.Data;
using Microsoft.EntityFrameworkCore;

namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    // Registers the run-index database. SQLite, not SqlServer: AQueen is a
    // local learning vehicle and must run without a database server install.
    // A DbContextFactory (singleton) is used rather than a scoped DbContext so
    // the singleton EfRunIndex can resolve short-lived contexts per operation.
    public static void AddDbContexts(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            connectionString = "Data Source=aqueen.db";
        }

        services.AddDbContextFactory<AQueenContext>(options => options.UseSqlite(connectionString));
    }
}
