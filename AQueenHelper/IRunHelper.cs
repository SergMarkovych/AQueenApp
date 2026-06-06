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
    }
}
