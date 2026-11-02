using AQueen.App.Business.SystemModel;
using AQueen.App.DependencyInjection;
using AQueen.App.Middleware;
using System.Text.Json.Serialization;

namespace AQueenApp
{
    public class Startup
    {
        // AB#825: the host's configuration (appsettings, the environment's JSON, env vars,
        // command line and any test host's overrides), never a second builder. The host loads
        // appsettings.json as optional, so its absence from the content root fails here.
        public Startup(IConfiguration configuration, IWebHostEnvironment env)
        {
            ArgumentNullException.ThrowIfNull(env);
            var appSettings = Path.Combine(env.ContentRootPath, "appsettings.json");
            if (!File.Exists(appSettings))
            {
                throw new FileNotFoundException(
                    $"appsettings.json was not found at {appSettings}. Launch the host from the app directory or pass --contentRoot <app directory>.",
                    appSettings);
            }

            Configuration = configuration;
        }

        public IConfiguration Configuration { get; }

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

            // AB#862: every API endpoint needs the host's bearer token (fallback policy).
            services.AddApiTokenAuthentication();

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
            // ahead of routing and authentication, so the static files short-circuit
            // before MVC and need no token. No CORS: the UI only calls its own origin.
            // AB#814: CSP / frame / sniffing / referrer headers on every response,
            // registered first because the static files short-circuit.
            // AB#862: "/" and "/index.html" are the page with the API token written in
            // (loopback requests only), so they come before the plain static files.
            // AB#865: app.js / app.css are no-cache, so every load revalidates its ETag: a reload
            // after an update gets the new file, an unchanged one is a 304.
            app.UseSecurityHeaders();
            app.UseApiTokenIndexPage();
            app.UseStaticFiles(new StaticFileOptions
            {
                OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
            });

            // AB#805/#806: refuse cross-site state-changing /api requests (Sec-Fetch-Site)
            // before they reach routing / controllers. Header-less clients pass.
            app.UseCrossSiteApiRequestGuard();

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapControllers();
                endpoints.MapHealthChecks("/health").AllowAnonymous();
            });
        }
    }
}
