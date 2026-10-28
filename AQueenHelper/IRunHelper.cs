using AQueen.Dto;
using AQueen.Messages;
using AQueen.Types.Acceptance;
using AQueen.Types.Ledger;

namespace AQueen.Helper
{
    // Typed client for the AQueenApp run API. For downstream consumers that
    // want to submit runs and poll for outcomes without hand-rolling HTTP.
    public interface IRunHelper
    {
        Task<RunAcceptedMessage> StartRunAsync(RunRequestDto request, CancellationToken ct = default);

        // AB#857: POST /api/runs with an Idempotency-Key. Repeating the same request with the
        // same key returns the run the first one started (Replayed); throws
        // HttpRequestException (409) when the key was used for a different request.
        Task<RunAcceptedMessage> StartRunAsync(RunRequestDto request, string idempotencyKey, CancellationToken ct = default);

        // AB#857: GET /api/runs/by-key/{idempotencyKey}. Null when no run was started with it.
        Task<RunMessage> GetRunByIdempotencyKeyAsync(string idempotencyKey, CancellationToken ct = default);

        Task<RunMessage> GetRunAsync(string runId, CancellationToken ct = default);

        Task<IReadOnlyList<RunMessage>> GetRunsAsync(CancellationToken ct = default);

        // AB#821: GET /api/runs?projectId=&status=active. A null projectId does not
        // filter by project; activeOnly keeps Pending / Running runs.
        Task<IReadOnlyList<RunMessage>> GetRunsAsync(string projectId, bool activeOnly, CancellationToken ct = default);

        // AB#839: GET /api/runs?verdict= as well; a null verdict does not filter on it.
        Task<IReadOnlyList<RunMessage>> GetRunsAsync(string projectId, bool activeOnly, AcceptanceVerdict? verdict, CancellationToken ct = default);

        Task<IReadOnlyList<ExecutionLedgerEntry>> GetLedgerAsync(string runId, CancellationToken ct = default);

        // AB#813 run detail. The single-document reads return null on 204 (artifact
        // not written yet); all four throw HttpRequestException on 404 (unknown run).
        Task<RunContractMessage> GetContractAsync(string runId, CancellationToken ct = default);

        Task<RunAcceptanceMessage> GetAcceptanceAsync(string runId, CancellationToken ct = default);

        Task<RunAgentsMessage> GetAgentsAsync(string runId, CancellationToken ct = default);

        Task<RunDiffMessage> GetDiffAsync(string runId, CancellationToken ct = default);

        // AB#814: the run's pipeline stage. Null on 204 (no stage recorded yet);
        // throws HttpRequestException on 404 (unknown run).
        Task<RunProgressMessage> GetProgressAsync(string runId, CancellationToken ct = default);

        // Requests cancellation of a Pending/Running run (202). Throws
        // HttpRequestException on 404 (unknown run) / 409 (already terminal).
        Task<RunAcceptedMessage> CancelRunAsync(string runId, CancellationToken ct = default);

        // Answers the question the run is parked on (200). Throws
        // HttpRequestException on 400 (blank) / 404 (unknown) / 409 (no question).
        Task AnswerRunAsync(string runId, string answer, CancellationToken ct = default);

        // ADR-0025 Ship: GET /api/runs/{runId}/ship. Throws HttpRequestException on 404.
        Task<RunShipMessage> GetShipAsync(string runId, CancellationToken ct = default);

        // POST /api/runs/{runId}/keep and /discard. Throw HttpRequestException on 404 and on
        // 409 (a refusal; ERRRUN018 asks for confirm: true).
        Task<RunShipMessage> KeepRunAsync(string runId, bool confirm = false, CancellationToken ct = default);

        Task<RunShipMessage> DiscardRunAsync(string runId, bool confirm = false, CancellationToken ct = default);
    }
}
