using System.Net.Http.Json;
using AQueen.Dto;
using AQueen.Messages;
using AQueen.Types.Ledger;

namespace AQueen.Helper
{
    /// <summary>
    /// Typed client for the AQueenApp run API. Inject via IHttpClientFactory:
    ///
    ///     services.AddHttpClient&lt;IRunHelper, RunHelper&gt;(c => c.BaseAddress = new Uri(...));
    ///
    /// AQueen types carry their own JsonConverter attributes (Ulid, enums,
    /// Money, Duration), so default web JSON options round-trip correctly.
    /// </summary>
    public class RunHelper(HttpClient httpClient) : IRunHelper
    {
        public async Task<RunAcceptedMessage> StartRunAsync(RunRequestDto request, CancellationToken ct = default)
        {
            var response = await httpClient
                .PostAsJsonAsync("api/runs", request, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content
                .ReadFromJsonAsync<RunAcceptedMessage>(ct)
                .ConfigureAwait(false);
        }

        public async Task<RunMessage> GetRunAsync(string runId, CancellationToken ct = default)
        {
            return await httpClient
                .GetFromJsonAsync<RunMessage>($"api/runs/{Uri.EscapeDataString(runId)}", ct)
                .ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<RunMessage>> GetRunsAsync(CancellationToken ct = default)
        {
            return await httpClient
                .GetFromJsonAsync<IReadOnlyList<RunMessage>>("api/runs", ct)
                .ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<ExecutionLedgerEntry>> GetLedgerAsync(string runId, CancellationToken ct = default)
        {
            return await httpClient
                .GetFromJsonAsync<IReadOnlyList<ExecutionLedgerEntry>>(
                    $"api/runs/{Uri.EscapeDataString(runId)}/ledger", ct)
                .ConfigureAwait(false);
        }

        public async Task<RunAcceptedMessage> CancelRunAsync(string runId, CancellationToken ct = default)
        {
            using var response = await httpClient
                .PostAsync(new Uri($"api/runs/{Uri.EscapeDataString(runId)}/cancel", UriKind.Relative), content: null, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content
                .ReadFromJsonAsync<RunAcceptedMessage>(ct)
                .ConfigureAwait(false);
        }

        public async Task AnswerRunAsync(string runId, string answer, CancellationToken ct = default)
        {
            using var response = await httpClient
                .PostAsJsonAsync(
                    $"api/runs/{Uri.EscapeDataString(runId)}/answer", new RunAnswerDto { Answer = answer }, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
        }
    }
}
