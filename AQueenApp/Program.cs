using AQueen.App.Data;
using AQueen.Types.Configurations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AQueenApp
{
    public class Program
    {
        public static void Main(string[] args)
        {
            var host = CreateHostBuilder(args).Build();

            using (var scope = host.Services.CreateScope())
            {
                // Observability for the human-approval safety gate (AB#352): log the
                // effective gated kinds at startup so a misconfigured/empty gate is
                // visible without reading config. Validation already rejected typos.
                var approvalOptions = scope.ServiceProvider.GetRequiredService<IOptions<ApprovalOptions>>().Value;
                var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
                var gatedKinds = approvalOptions.RequireApprovalForActionKinds;
                if (gatedKinds.Count == 0)
                {
                    logger.LogInformation("Approval gate: no actions gated (default-off).");
                }
                else
                {
                    logger.LogInformation("Approval gate: gated action kinds = {GatedActionKinds}.", string.Join(", ", gatedKinds));
                }
            }

            using (var scope = host.Services.CreateScope())
            {
                // Apply the run-index migration on startup. SQLite + a real
                // migration means this also creates the database file on first run.
                var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AQueenContext>>();
                using var context = factory.CreateDbContext();
                context.Database.Migrate();

                // SQLite over the Azure Files SMB mount needs WAL journal mode; the default
                // rollback journal takes exclusive locks that stall/corrupt over SMB. Persisted
                // in the db file, so setting it once on startup is enough. Skip for InMemory.
                if (context.Database.IsSqlite())
                {
                    context.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
                }
            }

            host.Run();
        }

        public static IHostBuilder CreateHostBuilder(string[] args) =>
            Host.CreateDefaultBuilder(args)
                .ConfigureWebHostDefaults(webBuilder =>
                {
                    webBuilder.UseStartup<Startup>();
                })
                // Catch DI registration mistakes (missing dependencies, captive scope leaks)
                // at startup instead of runtime. ValidateOnBuild walks every registration;
                // ValidateScopes prevents singletons from capturing scoped services.
                .UseDefaultServiceProvider((context, options) =>
                {
                    options.ValidateScopes = context.HostingEnvironment.IsDevelopment();
                    options.ValidateOnBuild = true;
                });
    }
}
