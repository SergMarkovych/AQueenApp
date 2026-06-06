using AQueen.Dto;
using AQueen.Messages;
using AQueen.Types.Ledger;

namespace AQueen.App.Business.Run
{
    public interface IRunFacade
    {
        // Registers a run and enqueues it for background execution. Returns
        // immediately with the run id (the caller responds 202 Accepted).
        Task<Result<RunAcceptedMessage>> StartRunAsync(RunRequestDto request);

        // Current status + outcome (outcome is null until the run finishes).
        Task<Result<RunMessage>> GetRunAsync(string runId);

        // All registered runs, most-recent-first.
        Task<Result<IReadOnlyList<RunMessage>>> GetRunsAsync();

        // The run's ExecutionLedger entries, read back from ledger.jsonl.
        Task<Result<IReadOnlyList<ExecutionLedgerEntry>>> GetLedgerAsync(string runId);
    }
}
