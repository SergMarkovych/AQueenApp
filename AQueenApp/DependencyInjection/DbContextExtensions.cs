using AQueen.App.Data;
using Microsoft.EntityFrameworkCore;

namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    public static void AddDbContexts(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Default");

        services.AddDbContext<AQueenContext>(options => options.UseSqlServer(connectionString));
    }
}
