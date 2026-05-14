namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    /// <summary>
    /// Register helpers that call OTHER apps via HTTP (cross-service collaborators).
    /// Add typed clients here, e.g.:
    ///
    ///     services.AddSingleton&lt;IOtherAppHelper, OtherAppHelper&gt;();
    ///     services.AddHttpClient("name", c =&gt; { c.BaseAddress = new Uri(...); });
    ///
    /// Left empty by the template — populate as cross-app dependencies are added.
    /// </summary>
    public static void AddExternalHelpers(this IServiceCollection services, IConfiguration configuration)
    {
    }
}
