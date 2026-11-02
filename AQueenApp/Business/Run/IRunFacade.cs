using AQueen.Dto;
using AQueen.Messages;
using AQueen.Types.Acceptance;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;

namespace AQueen.App.Business.Run
{
    public interface IRunFacade
    {
        // Registers a run and enqueues it for background execution. Returns
        // immediately with the run id (the caller responds 202 Accepted). AB#836: source is
        // decided by the caller's entry point (HTTP or the Telegram inbox), not the request.
        // ADR-0021 D2: inboxMessageId is the Comms message id of a Telegram /goal; its
        // receipt commits with the run, and a message that already started a run fails
        // with RunErrorCodes.DuplicateInboundMessage.
        // AB#857: idempotencyKey (the client's Idempotency-Key) makes the start repeatable:
        // a key already used for the same request within the window returns that run
        // (Replayed, nothing registered or enqueued); one used for a different request, or
        // past the window, fails IdempotencyKeyConflict. Concurrent repeats start one run.
        Task<Result<RunAcceptedMessage>> StartRunAsync(RunRequestDto request, RunSource source = RunSource.Api, Guid? inboxMessageId = null, string idempotencyKey = null);

        // AB#857: the run started with this Idempotency-Key; NotFound when none was.
        Task<Result<RunMessage>> GetRunByIdempotencyKeyAsync(string idempotencyKey);

        // Current status + outcome (outcome is null until the run finishes).
        Task<Result<RunMessage>> GetRunAsync(string runId);

        // Registered runs, most-recent-first. AB#821: projectId keeps only the runs
        // attributed to that project (none for an unknown id); activeOnly keeps only
        // Pending / Running runs. AB#839: verdict keeps only the runs whose stored acceptance
        // verdict is that one (a run with no stored verdict never matches).
        Task<Result<IReadOnlyList<RunMessage>>> GetRunsAsync(string projectId = null, bool activeOnly = false, AcceptanceVerdict? verdict = null);

        // AB#821: the Comms channel the run was registered with — the request's, or its
        // project's default. Null when it has none or the run is unknown.
        Task<string> GetChannelIdAsync(string runId);

        // The run's ExecutionLedger entries, read back from ledger.jsonl.
        Task<Result<IReadOnlyList<ExecutionLedgerEntry>>> GetLedgerAsync(string runId, CancellationToken ct = default);

        // AB#813 run-detail reads, projected from the run's on-disk artifacts. Each
        // fails NotFound for an unknown run; the single-document reads fail
        // NotAvailable while their artifact is not written yet.
        Task<Result<RunContractMessage>> GetContractAsync(string runId, CancellationToken ct = default);

        Task<Result<RunAcceptanceMessage>> GetAcceptanceAsync(string runId, CancellationToken ct = default);

        // Per-actor model-call activity; empty (never NotAvailable) before the first call.
        Task<Result<RunAgentsMessage>> GetAgentsAsync(string runId, CancellationToken ct = default);

        Task<Result<RunDiffMessage>> GetDiffAsync(string runId, CancellationToken ct = default);

        // ADR-0025 D1 (AB#875): a feature run's latest proof, read only from the verified ledger.
        // NotFound for an unknown run, NotAvailable while it has none (every other run), and
        // ProofUnverified when the ledger does not verify.
        Task<Result<FeatureProofRecord>> GetFeatureProofAsync(string runId, CancellationToken ct = default);

        // AB#814: the pipeline stage the run is in (progress.json). NotFound for an
        // unknown run; NotAvailable until the run records its first stage.
        Task<Result<RunProgressMessage>> GetProgressAsync(string runId, CancellationToken ct = default);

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
