using System.Net.Http.Json;
using AQueen.Messages;

namespace AQueen.Helper
{
    /// <summary>
    /// Typed client for the AQueenApp system API. Inject via IHttpClientFactory:
    ///
    ///     services.AddHttpClient&lt;ISystemHelper, SystemHelper&gt;(c => c.BaseAddress = new Uri(...))
    ///         .AddAQueenApiToken(); // AB#862: the API needs its bearer token
    /// </summary>
    public class SystemHelper(HttpClient httpClient) : ISystemHelper
    {
        public async Task<SystemModelMessage> GetSystemModelAsync(CancellationToken ct = default)
        {
            return await httpClient
                .GetFromJsonAsync<SystemModelMessage>("api/system/model", ct)
                .ConfigureAwait(false);
        }

        public async Task<RunLimitsMessage> GetLimitsAsync(CancellationToken ct = default)
        {
            return await httpClient
                .GetFromJsonAsync<RunLimitsMessage>("api/system/limits", ct)
                .ConfigureAwait(false);
        }
    }
}
