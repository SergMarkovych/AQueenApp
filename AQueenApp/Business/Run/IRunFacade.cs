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

        // AB#805: requests cancellation of a Pending/Running run through the shared
        // per-run cancellation registry. Fails NotFound for an unknown run and
        // Conflict once the run is terminal; success means "requested", not "stopped".
        Task<Result<RunAcceptedMessage>> CancelAsync(string runId);

        // AB#805: resumes a run parked on an owner question with `answer`. Fails
        // NotFound for an unknown run, AnswerRequired for a blank answer, and
        // Conflict when the run has no pending question.
        Task<Result> AnswerAsync(string runId, string answer);
    }
}
