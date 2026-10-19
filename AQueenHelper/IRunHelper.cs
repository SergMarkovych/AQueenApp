using AQueen.Dto;
using AQueen.Messages;
using AQueen.Types.Ledger;

namespace AQueen.Helper
{
    // Typed client for the AQueenApp run API. For downstream consumers that
    // want to submit runs and poll for outcomes without hand-rolling HTTP.
    public interface IRunHelper
    {
        Task<RunAcceptedMessage> StartRunAsync(RunRequestDto request, CancellationToken ct = default);

        Task<RunMessage> GetRunAsync(string runId, CancellationToken ct = default);

        Task<IReadOnlyList<RunMessage>> GetRunsAsync(CancellationToken ct = default);

        Task<IReadOnlyList<ExecutionLedgerEntry>> GetLedgerAsync(string runId, CancellationToken ct = default);

        // Requests cancellation of a Pending/Running run (202). Throws
        // HttpRequestException on 404 (unknown run) / 409 (already terminal).
        Task<RunAcceptedMessage> CancelRunAsync(string runId, CancellationToken ct = default);

        // Answers the question the run is parked on (200). Throws
        // HttpRequestException on 400 (blank) / 404 (unknown) / 409 (no question).
        Task AnswerRunAsync(string runId, string answer, CancellationToken ct = default);
    }
}
