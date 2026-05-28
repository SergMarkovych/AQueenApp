using Comms.Helper;

namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    /// <summary>
    /// Register helpers that call OTHER apps via HTTP (cross-service collaborators).
    /// Add typed clients here, e.g.:
    ///
    ///     services.AddSingleton&lt;IOtherAppHelper, OtherAppHelper&gt;();
    ///     services.AddHttpClient("name", c =&gt; { c.BaseAddress = new Uri(...); });
    /// </summary>
    public static void AddExternalHelpers(this IServiceCollection services, IConfiguration configuration)
    {
        // Comms human-in-the-loop approval client (T7 / AB#226). Registers the
        // typed ICommsClient + its HttpClient via Comms' own DI extension, which
        // binds the "CommsClient" config section (BaseAddress, poll/timeout
        // tuning). We consume the typed client; no hand-rolled HttpClient.
        services.AddCommsClient(configuration);
    }
}
