using AQueen.App.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AQueenApp
{
    public class Program
    {
        public static void Main(string[] args)
        {
            var host = CreateHostBuilder(args).Build();

            using (var scope = host.Services.CreateScope())
            {
                var services = scope.ServiceProvider;
                var context = services.GetService<AQueenContext>();

                // Uncomment once ConnectionStrings:Default is set and the first migration exists.
                // Left commented so the freshly scaffolded app boots without a real SQL connection.
                // context.Database.Migrate();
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
