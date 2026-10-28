using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AQueen.Dto;
using AQueen.Messages;
using AQueen.Types.Acceptance;
using AQueen.Types.Ledger;

namespace AQueen.Helper
{
    /// <summary>
    /// Typed client for the AQueenApp run API. Inject via IHttpClientFactory:
    ///
    ///     services.AddHttpClient&lt;IRunHelper, RunHelper&gt;(c => c.BaseAddress = new Uri(...))
    ///         .AddAQueenApiToken(); // AB#862: the API needs its bearer token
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

        public async Task<RunAcceptedMessage> StartRunAsync(RunRequestDto request, string idempotencyKey, CancellationToken ct = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
            using var message = new HttpRequestMessage(HttpMethod.Post, new Uri("api/runs", UriKind.Relative))
            {
                Content = JsonContent.Create(request),
            };
            message.Headers.Add("Idempotency-Key", idempotencyKey);
            using var response = await httpClient.SendAsync(message, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content
                .ReadFromJsonAsync<RunAcceptedMessage>(ct)
                .ConfigureAwait(false);
        }

        public async Task<RunMessage> GetRunByIdempotencyKeyAsync(string idempotencyKey, CancellationToken ct = default)
        {
            using var response = await httpClient
                .GetAsync(new Uri($"api/runs/by-key/{Uri.EscapeDataString(idempotencyKey)}", UriKind.Relative), ct)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();
            return await response.Content
                .ReadFromJsonAsync<RunMessage>(ct)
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

        public Task<IReadOnlyList<RunMessage>> GetRunsAsync(string projectId, bool activeOnly, CancellationToken ct = default)
            => GetRunsAsync(projectId, activeOnly, null, ct);

        public async Task<IReadOnlyList<RunMessage>> GetRunsAsync(string projectId, bool activeOnly, AcceptanceVerdict? verdict, CancellationToken ct = default)
        {
            var query = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(projectId))
            {
                query.Add($"projectId={Uri.EscapeDataString(projectId)}");
            }

            if (activeOnly)
            {
                query.Add("status=active");
            }

            if (verdict is { } wanted)
            {
                query.Add($"verdict={JsonNamingPolicy.SnakeCaseLower.ConvertName(wanted.ToString())}");
            }

            var path = query.Count == 0 ? "api/runs" : $"api/runs?{string.Join('&', query)}";
            return await httpClient
                .GetFromJsonAsync<IReadOnlyList<RunMessage>>(path, ct)
                .ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<ExecutionLedgerEntry>> GetLedgerAsync(string runId, CancellationToken ct = default)
        {
            return await httpClient
                .GetFromJsonAsync<IReadOnlyList<ExecutionLedgerEntry>>(
                    $"api/runs/{Uri.EscapeDataString(runId)}/ledger", ct)
                .ConfigureAwait(false);
        }

        public Task<RunContractMessage> GetContractAsync(string runId, CancellationToken ct = default)
            => GetOptionalAsync<RunContractMessage>(runId, "contract", ct);

        public Task<RunAcceptanceMessage> GetAcceptanceAsync(string runId, CancellationToken ct = default)
            => GetOptionalAsync<RunAcceptanceMessage>(runId, "acceptance", ct);

        public async Task<RunAgentsMessage> GetAgentsAsync(string runId, CancellationToken ct = default)
        {
            return await httpClient
                .GetFromJsonAsync<RunAgentsMessage>($"api/runs/{Uri.EscapeDataString(runId)}/agents", ct)
                .ConfigureAwait(false);
        }

        public Task<RunDiffMessage> GetDiffAsync(string runId, CancellationToken ct = default)
            => GetOptionalAsync<RunDiffMessage>(runId, "diff", ct);

        public Task<RunProgressMessage> GetProgressAsync(string runId, CancellationToken ct = default)
            => GetOptionalAsync<RunProgressMessage>(runId, "progress", ct);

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

        public async Task<RunShipMessage> GetShipAsync(string runId, CancellationToken ct = default)
        {
            return await httpClient
                .GetFromJsonAsync<RunShipMessage>($"api/runs/{Uri.EscapeDataString(runId)}/ship", ct)
                .ConfigureAwait(false);
        }

        public Task<RunShipMessage> KeepRunAsync(string runId, bool confirm = false, CancellationToken ct = default)
            => ShipAsync(runId, "keep", confirm, ct);

        public Task<RunShipMessage> DiscardRunAsync(string runId, bool confirm = false, CancellationToken ct = default)
            => ShipAsync(runId, "discard", confirm, ct);

        private async Task<RunShipMessage> ShipAsync(string runId, string action, bool confirm, CancellationToken ct)
        {
            using var response = await httpClient
                .PostAsJsonAsync($"api/runs/{Uri.EscapeDataString(runId)}/{action}", new RunShipRequestDto { Confirm = confirm }, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content
                .ReadFromJsonAsync<RunShipMessage>(ct)
                .ConfigureAwait(false);
        }

        // 204 means the run exists but the artifact is not written yet — null, not an error.
        private async Task<T> GetOptionalAsync<T>(string runId, string artifact, CancellationToken ct)
            where T : class
        {
            using var response = await httpClient
                .GetAsync(new Uri($"api/runs/{Uri.EscapeDataString(runId)}/{artifact}", UriKind.Relative), ct)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();
            return await response.Content
                .ReadFromJsonAsync<T>(ct)
                .ConfigureAwait(false);
        }
    }
}
