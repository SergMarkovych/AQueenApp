using System.Text.Json;
using AQueen.App.BackgroundTasks;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Dto;
using AQueen.Messages;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using Microsoft.Extensions.Logging;

namespace AQueen.App.Business.Run
{
    public class RunFacade(
        IRunIndex runIndex,
        RunQueue runQueue,
        RunStore runStore,
        IRunCancellationRegistry cancellation,
        IRunInputAwaiter inputAwaiter,
        IWorkingDirPolicy workingDirPolicy,
        ILogger<RunFacade> logger) : IRunFacade
    {
        // Default payload for a domain selected without an explicit payload —
        // the pack rules still get scored; the empty object is opaque to the
        // engine (never deserialized here per ADR-0011).
        private static readonly JsonElement EmptyPayload = JsonDocument.Parse("{}").RootElement;

        public async Task<Result<RunAcceptedMessage>> StartRunAsync(RunRequestDto request)
        {
            if (request is null
                || string.IsNullOrWhiteSpace(request.Goal)
                || string.IsNullOrWhiteSpace(request.WorkingDir))
            {
                return Result<RunAcceptedMessage>.Fail("ERRRUN001", "goal and workingDir are required.");
            }

            // AB#809: the allowed-roots verdict comes first, so an outside path is refused
            // as outside whether or not it exists (no existence probe for it).
            var verdict = workingDirPolicy.Evaluate(request.WorkingDir);
            if (verdict == WorkingDirVerdict.OutsideRoots)
            {
                logger.LogWarning("Run start rejected: workingDir {WorkingDir} is outside the allowed roots.", LogText.Escape(request.WorkingDir));
                return Result<RunAcceptedMessage>.Fail(
                    RunErrorCodes.WorkingDirNotAllowed, workingDirPolicy.OutsideRootsMessage(request.WorkingDir));
            }

            if (verdict == WorkingDirVerdict.NotFound)
            {
                return Result<RunAcceptedMessage>.Fail(
                    "ERRRUN002", $"workingDir does not exist: {request.WorkingDir}");
            }

            // AB#808: the enum converter also binds integers, so an out-of-range number
            // would register a run that only fails later at dispatch. Reject it up front.
            if (request.RunMode is { } runMode && !Enum.IsDefined(runMode))
            {
                return Result<RunAcceptedMessage>.Fail(RunErrorCodes.UnknownRunMode, $"runMode is not a known mode: {runMode}");
            }

            DomainContext domain = null;
            if (!string.IsNullOrWhiteSpace(request.DomainId))
            {
                var payload = request.DomainPayload ?? EmptyPayload;
                domain = new DomainContext(request.DomainId, payload);
            }

            var record = runIndex.Register(
                request.Goal, request.WorkingDir, request.ChannelId, domain, request.RunMode ?? RunMode.Governed);
            await runQueue.EnqueueAsync(record.RunId, CancellationToken.None).ConfigureAwait(false);
            logger.LogInformation("Run {RunId} registered and enqueued.", record.RunId);

            return Result<RunAcceptedMessage>.Ok(new RunAcceptedMessage
            {
                RunId = record.RunId,
                Status = record.Status,
            });
        }

        public Task<Result<RunMessage>> GetRunAsync(string runId)
        {
            var record = runIndex.Get(runId);
            if (record is null)
            {
                return Task.FromResult(Result<RunMessage>.Fail(RunErrorCodes.NotFound, $"run not found: {runId}"));
            }

            return Task.FromResult(Result<RunMessage>.Ok(ToMessage(record)));
        }

        public Task<Result<IReadOnlyList<RunMessage>>> GetRunsAsync()
        {
            var records = runIndex.GetAll();
            var messages = new List<RunMessage>(records.Count);
            foreach (var record in records)
            {
                messages.Add(ToMessage(record));
            }

            return Task.FromResult(Result<IReadOnlyList<RunMessage>>.Ok(messages));
        }

        public Task<Result<RunAcceptedMessage>> CancelAsync(string runId)
        {
            var record = runIndex.Get(runId);
            if (record is null)
            {
                return Task.FromResult(Result<RunAcceptedMessage>.Fail(RunErrorCodes.NotFound, $"run not found: {runId}"));
            }

            if (record.Status is not (RunStatus.Pending or RunStatus.Running))
            {
                return Task.FromResult(Result<RunAcceptedMessage>.Fail(
                    RunErrorCodes.Conflict, $"run {runId} is {record.Status} and cannot be cancelled."));
            }

            // Same seam as the owner's /control stop: the executor observes the
            // cancelled per-run token and records the run as Stopped. A still-queued
            // (Pending) run has no token yet; the registry tombstones the cancel so the
            // executor's Register hands back an already-cancelled token and the run is
            // never dispatched. Accepted, not completed — the response carries the
            // current Pending/Running status and the caller polls for Stopped.
            cancellation.Cancel(runId);
            logger.LogInformation("Run {RunId} cancellation requested via the HTTP API.", runId);

            return Task.FromResult(Result<RunAcceptedMessage>.Ok(new RunAcceptedMessage
            {
                RunId = record.RunId,
                Status = record.Status,
            }));
        }

        public Task<Result> AnswerAsync(string runId, string answer)
        {
            if (runIndex.Get(runId) is null)
            {
                return Task.FromResult(Result.Fail(RunErrorCodes.NotFound, $"run not found: {runId}"));
            }

            if (string.IsNullOrWhiteSpace(answer))
            {
                return Task.FromResult(Result.Fail(RunErrorCodes.AnswerRequired, "answer is required."));
            }

            // TryResolve is false when nothing is parked for the run, or the question
            // was already answered / timed out / cancelled — all the same conflict.
            if (!inputAwaiter.TryResolve(runId, answer))
            {
                return Task.FromResult(Result.Fail(
                    RunErrorCodes.Conflict, $"run {runId} has no pending question to answer."));
            }

            logger.LogInformation("Run {RunId} resumed with an answer via the HTTP API.", runId);
            return Task.FromResult(Result.Ok());
        }

        public async Task<Result<IReadOnlyList<ExecutionLedgerEntry>>> GetLedgerAsync(string runId)
        {
            var record = runIndex.Get(runId);
            if (record is null)
            {
                return Result<IReadOnlyList<ExecutionLedgerEntry>>.Fail(
                    RunErrorCodes.NotFound, $"run not found: {runId}");
            }

            var ledgerPath = Path.Combine(runStore.RunDirectory(Ulid.Parse(runId)), "ledger.jsonl");
            if (!File.Exists(ledgerPath))
            {
                // No ledger yet (run still Pending, or it stopped before any step).
                return Result<IReadOnlyList<ExecutionLedgerEntry>>.Ok([]);
            }

            var entries = new List<ExecutionLedgerEntry>();
            var lines = await File.ReadAllLinesAsync(ledgerPath).ConfigureAwait(false);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                ExecutionLedgerEntry entry;
                try
                {
                    entry = JsonSerializer.Deserialize<ExecutionLedgerEntry>(line, AQueenJson.Options);
                }
                catch (JsonException) when (IsLastContentLine(lines, i))
                {
                    // Partial-line tolerance per docs/03-execution-truth.md §5.1:
                    // a crash mid-write leaves a partial last line — skip it. A parse
                    // failure on any EARLIER line is genuine mid-file corruption of the
                    // execution-truth artifact and must fail loud, never be served as a
                    // 200 with a silent hole.
                    break;
                }

                if (entry is not null)
                {
                    entries.Add(entry);
                }
            }

            return Result<IReadOnlyList<ExecutionLedgerEntry>>.Ok(entries);
        }

        private RunMessage ToMessage(RunRecord record)
        {
            inputAwaiter.TryGetPendingQuestion(record.RunId, out var pendingQuestion);
            return new RunMessage
            {
                RunId = record.RunId,
                Status = record.Status,
                Goal = record.Goal,
                WorkingDir = record.WorkingDir,
                Mode = record.Mode,
                CreatedAt = record.CreatedAt,
                Outcome = record.Outcome,
                Error = record.Error,
                PendingQuestion = pendingQuestion,
            };
        }

        private static bool IsLastContentLine(string[] lines, int index)
        {
            for (var j = index + 1; j < lines.Length; j++)
            {
                if (!string.IsNullOrWhiteSpace(lines[j]))
                {
                    return false;
                }
            }
            return true;
        }
    }
}
