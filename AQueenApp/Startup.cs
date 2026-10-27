using AQueen.App.Business.SystemModel;
using AQueen.App.DependencyInjection;
using AQueen.App.Middleware;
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

            // AB#808: no global enum converter. Every API enum carries a type-level
            // [JsonConverter] that is its one wire format (the same one AQueenJson and
            // the typed Helper use); a global converter here would override it.
            services.AddControllers()
                .AddJsonOptions(options =>
                {
                    options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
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
            // AB#839: built here, so the singleton reads the clock at startup, not at first use.
            app.ApplicationServices.GetRequiredService<IHostStartTime>();

            // AB#805: the web UI (wwwroot/index.html + app.js) is served same-origin
            // ahead of routing, so "/" resolves to index.html and the static files
            // short-circuit before MVC. No CORS: the UI only calls its own origin.
            // The UI has no auth (v1) — keep the host bound to localhost.
            // AB#814: CSP / frame / sniffing / referrer headers on every response,
            // registered first because the static files short-circuit.
            app.UseSecurityHeaders();
            app.UseDefaultFiles();
            app.UseStaticFiles();

            // AB#805/#806: refuse cross-site state-changing /api requests (Sec-Fetch-Site)
            // before they reach routing / controllers. Header-less clients pass.
            app.UseCrossSiteApiRequestGuard();

            app.UseRouting();
            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapControllers();
                endpoints.MapHealthChecks("/health");
            });
        }
    }
}
