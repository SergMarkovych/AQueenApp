using System.Text.Json;
using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Project;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Dto;
using AQueen.Messages;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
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
        IProjectStore projectStore,
        IRunPhaseRecorder phaseRecorder,
        IRunPauseService pauses,
        ILogger<RunFacade> logger) : IRunFacade
    {
        // Default payload for a domain selected without an explicit payload —
        // the pack rules still get scored; the empty object is opaque to the
        // engine (never deserialized here per ADR-0011).
        private static readonly JsonElement EmptyPayload = JsonDocument.Parse("{}").RootElement;

        public async Task<Result<RunAcceptedMessage>> StartRunAsync(RunRequestDto request, RunSource source = RunSource.Api, Guid? inboxMessageId = null)
        {
            var forProject = !string.IsNullOrWhiteSpace(request?.ProjectId);
            if (request is null
                || string.IsNullOrWhiteSpace(request.Goal)
                || (!forProject && string.IsNullOrWhiteSpace(request.WorkingDir)))
            {
                return Result<RunAcceptedMessage>.Fail(
                    "ERRRUN001", forProject ? "goal is required." : "goal and workingDir are required.");
            }

            var workingDir = request.WorkingDir;
            var channelId = request.ChannelId;
            var requestedMode = request.RunMode;
            string projectId = null;

            // AB#821: a run for a project works in the project's directory and defaults
            // to its channel and run mode; the policy below still judges that directory.
            if (forProject)
            {
                var project = projectStore.Get(request.ProjectId);
                if (project is null || project.Archived)
                {
                    return Result<RunAcceptedMessage>.Fail(
                        ProjectErrorCodes.NotFound,
                        project is null
                            ? $"project not found: {request.ProjectId}"
                            : $"project {request.ProjectId} is archived and cannot start new tasks.");
                }

                if (!string.IsNullOrWhiteSpace(request.WorkingDir)
                    && !ProjectWorkingDir.AreSame(workingDirPolicy.ResolveRealPath(request.WorkingDir), project.NormalizedWorkingDir))
                {
                    return Result<RunAcceptedMessage>.Fail(
                        ProjectErrorCodes.Invalid, $"workingDir conflicts with the project: {request.WorkingDir} is not {project.WorkingDir}");
                }

                // The folder was keyed when the project was saved; a re-pointed junction /
                // symlink would now send the run (and its attribution) somewhere else.
                if (!ProjectWorkingDir.AreSame(workingDirPolicy.ResolveRealPath(project.WorkingDir), project.NormalizedWorkingDir))
                {
                    logger.LogWarning("Run start rejected: project {ProjectId} folder {WorkingDir} now resolves somewhere else.", project.ProjectId, LogText.Escape(project.WorkingDir));
                    return Result<RunAcceptedMessage>.Fail(
                        RunErrorCodes.WorkingDirNotAllowed, $"the project's folder now resolves somewhere else: {project.WorkingDir}");
                }

                workingDir = project.WorkingDir;
                channelId = string.IsNullOrWhiteSpace(request.ChannelId) ? project.ChannelId : request.ChannelId;
                requestedMode ??= project.DefaultRunMode;
                projectId = project.ProjectId;
            }

            // AB#809: the allowed-roots verdict comes first, so an outside path is refused
            // as outside whether or not it exists (no existence probe for it).
            var verdict = workingDirPolicy.Evaluate(workingDir);
            if (verdict == WorkingDirVerdict.OutsideRoots)
            {
                logger.LogWarning("Run start rejected: workingDir {WorkingDir} is outside the allowed roots.", LogText.Escape(workingDir));
                return Result<RunAcceptedMessage>.Fail(
                    RunErrorCodes.WorkingDirNotAllowed, workingDirPolicy.OutsideRootsMessage(workingDir));
            }

            if (verdict == WorkingDirVerdict.NotFound)
            {
                return Result<RunAcceptedMessage>.Fail(
                    RunErrorCodes.WorkingDirNotFound, $"workingDir does not exist: {workingDir}");
            }

            // AB#808: the enum converter also binds integers, so an out-of-range number
            // would register a run that only fails later at dispatch. Reject it up front.
            if (requestedMode is { } runMode && !Enum.IsDefined(runMode))
            {
                return Result<RunAcceptedMessage>.Fail(RunErrorCodes.UnknownRunMode, $"runMode is not a known mode: {runMode}");
            }

            DomainContext domain = null;
            if (!string.IsNullOrWhiteSpace(request.DomainId))
            {
                var payload = request.DomainPayload ?? EmptyPayload;
                domain = new DomainContext(request.DomainId, payload);
            }

            RunRecord record;
            try
            {
                record = runIndex.Register(
                    request.Goal, workingDir, channelId, domain, requestedMode ?? RunMode.Governed, projectId, source, inboxMessageId);
            }
            catch (DuplicateInboundMessageException ex)
            {
                logger.LogInformation("Inbound message {MessageId} already started a run; no second run registered.", ex.MessageId);
                return Result<RunAcceptedMessage>.Fail(
                    RunErrorCodes.DuplicateInboundMessage, $"inbound message {ex.MessageId} has already started a run.");
            }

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

            var attribution = new RunProjectAttribution(projectStore.GetAll(), workingDirPolicy);
            return Task.FromResult(Result<RunMessage>.Ok(ToMessage(record, attribution)));
        }

        public Task<Result<IReadOnlyList<RunMessage>>> GetRunsAsync(string projectId = null, bool activeOnly = false, AcceptanceVerdict? verdict = null)
        {
            var attribution = new RunProjectAttribution(projectStore.GetAll(), workingDirPolicy);
            var messages = new List<RunMessage>();
            foreach (var record in runIndex.GetAll())
            {
                if (activeOnly && !RunInterruption.IsUnfinished(record.Status, record.Error))
                {
                    continue;
                }

                if (projectId is not null && !string.Equals(attribution.ProjectIdOf(record), projectId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (verdict is { } wanted && record.Acceptance?.Verdict != wanted)
                {
                    continue;
                }

                messages.Add(ToMessage(record, attribution));
            }

            return Task.FromResult(Result<IReadOnlyList<RunMessage>>.Ok(messages));
        }

        public Task<string> GetChannelIdAsync(string runId)
            => Task.FromResult(runIndex.Get(runId)?.ChannelId);

        // AB#827/#828: a run nothing is executing is stopped here, at once, by a
        // compare-and-swap on its status; a run an executor in this process is driving
        // is cancelled through its token (the same seam as the owner's /control stop) and
        // the executor records Stopped — that response carries Running and the caller
        // polls. A run Stopped/"Interrupted" by a restart, waiting to resume, is live too
        // and is stopped for good the same way. A lost swap means another writer moved the
        // run first, so act on what it is now: Pending or interrupted can only become
        // Running (the executor registers its token before it claims) or final.
        //
        // ADR-0021 D3: a Paused run has no executor either; it is stopped through the pause
        // service, which also sends its completion notice and closes its topic.
        public async Task<Result<RunAcceptedMessage>> CancelAsync(string runId)
        {
            var record = runIndex.Get(runId);
            if (record is null)
            {
                return Result<RunAcceptedMessage>.Fail(RunErrorCodes.NotFound, $"run not found: {runId}");
            }

            if (record.Status == RunStatus.Paused)
            {
                if (await pauses.StopAsync(runId, CancellationToken.None).ConfigureAwait(false))
                {
                    logger.LogInformation("Run {RunId} stopped while paused via the HTTP API.", runId);
                    return Accepted(runId, RunStatus.Stopped);
                }

                record = runIndex.Get(runId);
            }

            return CancelUnpaused(runId, record);
        }

        private Result<RunAcceptedMessage> CancelUnpaused(string runId, RunRecord record)
        {
            if (record is null)
            {
                return Result<RunAcceptedMessage>.Fail(RunErrorCodes.NotFound, $"run not found: {runId}");
            }

            if (record.Status == RunStatus.Pending)
            {
                if (runIndex.MarkStopped(runId, RunInterruption.StoppedReason, RunStatus.Pending))
                {
                    return StoppedWithoutExecutor(runId, "while queued");
                }

                record = runIndex.Get(runId);
            }

            if (record is not null && record.Status == RunStatus.Stopped && RunInterruption.IsLive(record.Status, record.Error))
            {
                if (runIndex.MarkStopped(runId, RunInterruption.StoppedReason, RunStatus.Stopped))
                {
                    return StoppedWithoutExecutor(runId, "while waiting to resume");
                }

                record = runIndex.Get(runId);
            }

            if (record?.Status == RunStatus.Running)
            {
                if (cancellation.IsRegistered(runId))
                {
                    cancellation.Cancel(runId);
                    logger.LogInformation("Run {RunId} cancellation requested via the HTTP API.", runId);
                    return Accepted(runId, RunStatus.Running);
                }

                if (runIndex.MarkStopped(runId, RunInterruption.StoppedReason, RunStatus.Running))
                {
                    return StoppedWithoutExecutor(runId, "with no executor");
                }

                record = runIndex.Get(runId);
            }

            if (record is null)
            {
                return Result<RunAcceptedMessage>.Fail(RunErrorCodes.NotFound, $"run not found: {runId}");
            }

            return Result<RunAcceptedMessage>.Fail(
                RunErrorCodes.Conflict, $"run {runId} is {record.Status} and cannot be cancelled.");
        }

        // The swap to Stopped won. An executor that registered and claimed the run after
        // the registry check above is still told, through its token; a run that never
        // started has no run tree, so only a run that had started gets the Stopped phase.
        private Result<RunAcceptedMessage> StoppedWithoutExecutor(string runId, string when)
        {
            cancellation.Cancel(runId);
            if (Ulid.TryParse(runId, out var runUlid))
            {
                phaseRecorder.AppendIfRunStarted(runUlid, RunPhase.Stopped);
            }

            logger.LogInformation("Run {RunId} stopped {When} via the HTTP API.", runId, when);
            return Accepted(runId, RunStatus.Stopped);
        }

        private static Result<RunAcceptedMessage> Accepted(string runId, RunStatus status)
            => Result<RunAcceptedMessage>.Ok(new RunAcceptedMessage { RunId = runId, Status = status });

        // ADR-0021 D3: a parked awaiter first, else a Paused run, else a conflict. A Paused
        // run that cannot resume (expired, working tree changed, ledger failed) is a conflict
        // carrying the reason.
        public async Task<Result> AnswerAsync(string runId, string answer)
        {
            if (runIndex.Get(runId) is null)
            {
                return Result.Fail(RunErrorCodes.NotFound, $"run not found: {runId}");
            }

            if (string.IsNullOrWhiteSpace(answer))
            {
                return Result.Fail(RunErrorCodes.AnswerRequired, "answer is required.");
            }

            // ADR-0022 Phase 4: a compile clarify steers the contract, so only the run's owner
            // channel may answer it; this endpoint has no auth yet.
            if (inputAwaiter.IsOwnerChannelOnly(runId))
            {
                return Result.Fail(RunErrorCodes.OwnerChannelOnly, $"run {runId} is waiting on a contract clarification, which only its owner channel can answer.");
            }

            // TryResolve is false when nothing is parked for the run, or the question
            // was already answered / timed out / cancelled.
            if (inputAwaiter.TryResolve(runId, answer))
            {
                logger.LogInformation("Run {RunId} resumed with an answer via the HTTP API.", runId);
                return Result.Ok();
            }

            var resume = await pauses.ResumeAsync(runId, answer, CancellationToken.None).ConfigureAwait(false);
            switch (resume.Status)
            {
                case RunResumeStatus.Resumed or RunResumeStatus.AlreadyAnswered:
                    logger.LogInformation("Paused run {RunId} resumed with an answer via the HTTP API.", runId);
                    return Result.Ok();
                case RunResumeStatus.NotPaused:
                    return Result.Fail(RunErrorCodes.Conflict, $"run {runId} has no pending question to answer.");
                default:
                    return Result.Fail(RunErrorCodes.Conflict, resume.Message);
            }
        }

        public async Task<Result<IReadOnlyList<ExecutionLedgerEntry>>> GetLedgerAsync(string runId, CancellationToken ct = default)
        {
            if (!Ulid.TryParse(runId, out var runUlid) || runIndex.Get(runId) is null)
            {
                return Result<IReadOnlyList<ExecutionLedgerEntry>>.Fail(
                    RunErrorCodes.NotFound, $"run not found: {runId}");
            }

            // No ledger yet (run still Pending, or it stopped before any step) reads as [].
            var ledgerPath = Path.Combine(runStore.RunDirectory(runUlid), "ledger.jsonl");
            var entries = await RunArtifactReader.ReadJsonLinesAsync<ExecutionLedgerEntry>(ledgerPath, ct).ConfigureAwait(false);

            return Result<IReadOnlyList<ExecutionLedgerEntry>>.Ok(entries);
        }

        public async Task<Result<RunContractMessage>> GetContractAsync(string runId, CancellationToken ct = default)
        {
            if (!Ulid.TryParse(runId, out var runUlid) || runIndex.Get(runId) is null)
            {
                return Result<RunContractMessage>.Fail(RunErrorCodes.NotFound, $"run not found: {runId}");
            }

            var contractPath = Path.Combine(runStore.RunDirectory(runUlid), "contract.json");
            var contract = await RunArtifactReader.ReadJsonAsync<ExecutionContract>(contractPath, ct).ConfigureAwait(false);
            if (contract is null)
            {
                return Result<RunContractMessage>.Fail(
                    RunErrorCodes.NotAvailable, $"run {runId} has no sealed contract yet.");
            }

            return Result<RunContractMessage>.Ok(RunDetailProjection.ToContractMessage(contract));
        }

        public async Task<Result<RunAcceptanceMessage>> GetAcceptanceAsync(string runId, CancellationToken ct = default)
        {
            if (!Ulid.TryParse(runId, out var runUlid) || runIndex.Get(runId) is null)
            {
                return Result<RunAcceptanceMessage>.Fail(RunErrorCodes.NotFound, $"run not found: {runId}");
            }

            // Absent until the Critic decides — and never written for an APrime run.
            var acceptancePath = Path.Combine(runStore.RunDirectory(runUlid), "acceptance.json");
            var decision = await RunArtifactReader.ReadJsonAsync<AcceptanceDecision>(acceptancePath, ct).ConfigureAwait(false);
            if (decision is null)
            {
                return Result<RunAcceptanceMessage>.Fail(
                    RunErrorCodes.NotAvailable, $"run {runId} has no acceptance decision.");
            }

            // ADR-0023 D5: a Light-lane audit finding supersedes the sealed decision (which
            // stays on disk untouched), so the run reads as awaiting human review. Run code can
            // write into the run tree, so the record is honoured only on a Light run, only when
            // it is chained to this sealed decision, and only as a ReviewQueue verdict.
            var outcomePath = Path.Combine(runStore.RunDirectory(runUlid), "outcome.json");
            var outcome = await RunArtifactReader.ReadJsonAsync<Outcome>(outcomePath, ct).ConfigureAwait(false);
            if (outcome?.Lane == GovernanceLane.Light)
            {
                var (_, audit) = await runStore.ReadAcceptanceAuditAsync(runUlid, ct).ConfigureAwait(false);
                if (audit?.Decision is { Verdict: AcceptanceVerdict.ReviewQueue } superseding
                    && await runStore.VerifyAcceptanceAuditAsync(decision, audit, ct).ConfigureAwait(false))
                {
                    decision = superseding;
                }
            }

            return Result<RunAcceptanceMessage>.Ok(RunDetailProjection.ToAcceptanceMessage(decision));
        }

        public async Task<Result<RunAgentsMessage>> GetAgentsAsync(string runId, CancellationToken ct = default)
        {
            if (!Ulid.TryParse(runId, out var runUlid) || runIndex.Get(runId) is null)
            {
                return Result<RunAgentsMessage>.Fail(RunErrorCodes.NotFound, $"run not found: {runId}");
            }

            // Appended live by JsonlAuditor; no file yet reads as no calls.
            var callsPath = Path.Combine(runStore.RunDirectory(runUlid), "model-calls.jsonl");
            var calls = await RunArtifactReader.ReadJsonLinesAsync<ModelCallAuditRow>(callsPath, ct).ConfigureAwait(false);

            return Result<RunAgentsMessage>.Ok(RunDetailProjection.ToAgentsMessage(calls));
        }

        public async Task<Result<RunDiffMessage>> GetDiffAsync(string runId, CancellationToken ct = default)
        {
            if (!Ulid.TryParse(runId, out var runUlid) || runIndex.Get(runId) is null)
            {
                return Result<RunDiffMessage>.Fail(RunErrorCodes.NotFound, $"run not found: {runId}");
            }

            var diffPath = Path.Combine(runStore.RunDirectory(runUlid), "diff.json");
            var snapshot = await RunArtifactReader.ReadJsonAsync<DiffSnapshot>(diffPath, ct).ConfigureAwait(false);
            if (snapshot is null)
            {
                return Result<RunDiffMessage>.Fail(RunErrorCodes.NotAvailable, $"run {runId} has no diff yet.");
            }

            return Result<RunDiffMessage>.Ok(RunDetailProjection.ToDiffMessage(snapshot));
        }

        public Task<Result<RunProgressMessage>> GetProgressAsync(string runId, CancellationToken ct = default)
        {
            if (!Ulid.TryParse(runId, out var runUlid) || runIndex.Get(runId) is null)
            {
                return Task.FromResult(
                    Result<RunProgressMessage>.Fail(RunErrorCodes.NotFound, $"run not found: {runId}"));
            }

            // Only through RunStore.TryReadProgress: it opens with FileShare.ReadWrite |
            // FileShare.Delete, so this read never blocks the engine's atomic swap of
            // progress.json — any other reader can make that swap throw on Windows.
            var progress = runStore.TryReadProgress(runUlid);
            if (progress is null)
            {
                return Task.FromResult(Result<RunProgressMessage>.Fail(
                    RunErrorCodes.NotAvailable, $"run {runId} has recorded no stage yet."));
            }

            return Task.FromResult(Result<RunProgressMessage>.Ok(RunDetailProjection.ToProgressMessage(progress)));
        }

        private RunMessage ToMessage(RunRecord record, RunProjectAttribution attribution)
        {
            inputAwaiter.TryGetPendingQuestion(record.RunId, out var pendingQuestion);
            if (record.Pause is { } pause)
            {
                pendingQuestion ??= pause.Question;
            }
            var projectId = attribution.ProjectIdOf(record);

            // AB#821: progress.json is read only through TryReadProgress (it shares the
            // file with the concurrent writer's swap) and only while the run is live.
            RunPhase? currentPhase = null;
            if (record.Status is (RunStatus.Pending or RunStatus.Running) && Ulid.TryParse(record.RunId, out var runUlid))
            {
                currentPhase = runStore.TryReadProgress(runUlid)?.Phase;
            }

            return new RunMessage
            {
                RunId = record.RunId,
                Status = record.Status,
                Goal = record.Goal,
                WorkingDir = record.WorkingDir,
                Mode = record.Mode,
                CreatedAt = record.CreatedAt,
                CompletedAt = record.CompletedAt,
                Outcome = record.Outcome,
                Error = record.Error,
                PendingQuestion = pendingQuestion,
                PauseExpiresAt = record.Pause?.ExpiresAt,
                ProjectId = projectId,
                ProjectName = attribution.Find(projectId)?.Name,
                CurrentPhase = currentPhase,
                Source = record.Source,
                ChannelId = string.IsNullOrWhiteSpace(record.ChannelId) ? null : record.ChannelId,
                Verdict = record.Acceptance?.Verdict,
                VerdictReason = record.Acceptance?.Reason,
                EvidencePresent = record.Acceptance?.EvidencePresent,
            };
        }
    }
}
