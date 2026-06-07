using AQueen.App.DependencyInjection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AQueenApp
{
    public class Startup
    {
        public Startup(IWebHostEnvironment env)
        {
            var builder = new ConfigurationBuilder()
                .SetBasePath(env.ContentRootPath)
                .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
                .AddJsonFile($"appsettings.{env.EnvironmentName}.json", optional: true)
                .AddEnvironmentVariables();

            Configuration = builder.Build();
        }

        public IConfigurationRoot Configuration { get; }

        public void ConfigureServices(IServiceCollection services)
        {
            services.AddCaching(Configuration);

            services.AddApplicationInsightsTelemetry();

            services.AddControllers()
                .AddJsonOptions(options =>
                {
                    options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
                    options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
                    options.JsonSerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles;
                });

            services.AddConfigurations(Configuration);

            // Helpers that live inside this app
            services.AddInternalHelpers(Configuration);

            // Helpers that call other apps via HTTP — empty until cross-service dependencies are added
            services.AddExternalHelpers(Configuration);

            services.AddApplicationServices();

            // Placeholder authorization. Add a real auth scheme:
            //   dotnet add package Microsoft.AspNetCore.Authentication.JwtBearer
            //   services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(...);
            services.AddAuthorization();

            services.AddDbContexts(Configuration);

            services.AddRepositories();

            services.AddFacades();

            services.AddAgentEngine(Configuration);

            services.AddRunInfrastructure();

            // Comms inbox consumer (AB#365). Additive + behind config — registers
            // nothing unless InboxConsumer:Enabled is true.
            services.AddInboxConsumer(Configuration);

            services.AddHealthChecks();
        }

        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            const string healthPath = "/health";

            app.UseRouting();
            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapControllers();
                endpoints.MapHealthChecks(healthPath);
            });

            app.Use(async (context, next) =>
            {
                if (context.Request.Path.Value == "/")
                {
                    context.Response.Redirect(healthPath);
                    return;
                }

                await next();
            });
        }
    }
}
