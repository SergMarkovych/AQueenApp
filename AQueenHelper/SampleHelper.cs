using System.Net.Http.Json;
using AQueen.Messages;

namespace AQueen.Helper
{
    /// <summary>
    /// Typed client for the AQueenApp Sample endpoint. Inject via IHttpClientFactory:
    ///
    ///     services.AddHttpClient&lt;ISampleHelper, SampleHelper&gt;(c => c.BaseAddress = new Uri(...));
    /// </summary>
    public class SampleHelper(HttpClient httpClient) : ISampleHelper
    {
        public async Task<SampleMessage> GetSample(Guid guid)
        {
            return await httpClient
                .GetFromJsonAsync<SampleMessage>($"api/sample/{guid}")
                .ConfigureAwait(false);
        }

        public async Task<SampleMessage> GetSampleByCode(string code)
        {
            return await httpClient
                .GetFromJsonAsync<SampleMessage>($"api/sample/by-code/{Uri.EscapeDataString(code)}")
                .ConfigureAwait(false);
        }

        public async Task<SampleMessage> UpsertSample(SampleMessage message)
        {
            var response = await httpClient
                .PostAsJsonAsync("api/sample", message)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<SampleMessage>().ConfigureAwait(false);
        }

        public async Task DeleteSample(Guid guid)
        {
            var response = await httpClient
                .DeleteAsync(new Uri($"api/sample/{guid}", UriKind.Relative))
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
        }
    }
}
