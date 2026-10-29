using AQueen.App.Authentication;
using AQueen.Types;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;

namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    // AB#862: one bearer-token scheme, and a fallback policy that requires it on every
    // endpoint without its own policy, so a new controller is protected without an
    // [Authorize]. The dashboard files are served before routing and /health is mapped
    // AllowAnonymous (Startup). There is no switch that turns this off.
    public static void AddApiTokenAuthentication(this IServiceCollection services)
    {
        services.AddSingleton<IApiToken, HostApiToken>();
        services.AddHostedService<ApiTokenStartup>();

        services.AddAuthentication(ApiTokenContract.Scheme)
            .AddScheme<AuthenticationSchemeOptions, ApiTokenAuthenticationHandler>(ApiTokenContract.Scheme, configureOptions: null);

        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder(ApiTokenContract.Scheme).RequireAuthenticatedUser().Build());
    }
}
