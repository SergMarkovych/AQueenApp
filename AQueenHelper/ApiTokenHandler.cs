using System.Net.Http.Headers;
using AQueen.Types;
using Microsoft.Extensions.DependencyInjection;

namespace AQueen.Helper
{
    /// <summary>
    /// AB#862: sends the AQueenApp API token on every request as
    /// <c>Authorization: Bearer &lt;token&gt;</c>. With no token the request goes out without
    /// it and the API answers 401. Add it to a typed client:
    ///
    ///     services.AddHttpClient&lt;IRunHelper, RunHelper&gt;(c => c.BaseAddress = new Uri(...))
    ///         .AddAQueenApiToken();
    /// </summary>
    public sealed class ApiTokenHandler(IApiTokenSource tokenSource) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            var token = await tokenSource.GetTokenAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(token))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue(ApiTokenContract.Scheme, token);
            }

            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    public static class ApiTokenHttpClientBuilderExtensions
    {
        /// <summary>
        /// Sends the API token read from the AQueen host-only secret store (or from
        /// <paramref name="tokenSource"/>) on every request of this client.
        /// </summary>
        public static IHttpClientBuilder AddAQueenApiToken(this IHttpClientBuilder builder, IApiTokenSource tokenSource = null)
        {
            ArgumentNullException.ThrowIfNull(builder);
            var source = tokenSource ?? new HostSecretStoreApiTokenSource();
            return builder.AddHttpMessageHandler(() => new ApiTokenHandler(source));
        }
    }
}
