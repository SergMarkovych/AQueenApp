using System.Text.Json;
using AQueen.Messages;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Serialization;
using Microsoft.EntityFrameworkCore;

namespace AQueen.App.Data.Runs
{
    // EF-backed run index. Registered as a singleton, so it resolves a
    // short-lived AQueenContext per operation via IDbContextFactory rather than
    // capturing a scoped context. The Run table is the queryable index; the
    // full Outcome is stored as a JSON column and rehydrated on read.
    public sealed class EfRunIndex : IRunIndex
    {
        private readonly IDbContextFactory<AQueenContext> _contextFactory;
        private readonly TimeProvider _clock;

        public EfRunIndex(IDbContextFactory<AQueenContext> contextFactory, TimeProvider clock)
        {
            ArgumentNullException.ThrowIfNull(contextFactory);
            ArgumentNullException.ThrowIfNull(clock);
            _contextFactory = contextFactory;
            _clock = clock;
        }

        public RunRecord Register(string goal, string workingDir, string channelId = null, DomainContext domain = null, RunMode mode = RunMode.Governed, string projectId = null, RunSource? source = null, Guid? inboxMessageId = null, string idempotencyKey = null, string followsRunId = null, TaskKind kind = TaskKind.FixBug)
        {
            var entity = new RunEntity
            {
                RunId = Ulid.New().Value,
                Goal = goal,
                WorkingDir = workingDir,
                ChannelId = channelId,
                Status = RunStatus.Pending,
                CreatedAt = _clock.GetUtcNow(),
                DomainJson = domain is null ? null : JsonSerializer.Serialize(domain, AQueenJson.Options),
                Mode = mode,
                ProjectId = projectId,
                Source = source,
                IdempotencyKey = idempotencyKey,
                FollowsRunId = followsRunId,
                Kind = kind,
            };

            // ADR-0021 D2: one SaveChanges is one transaction, so the run and its Goal
            // receipt commit together or not at all.
            using var context = _contextFactory.CreateDbContext();
            context.Runs.Add(entity);
            if (inboxMessageId is { } messageId)
            {
                context.InboxReceipts.Add(EfInboxReceiptStore.NewEntity(messageId, InboxReceiptKind.Goal, entity.RunId, _clock));
            }

            try
            {
                context.SaveChanges();
            }
            catch (DbUpdateException ex) when (inboxMessageId is { } duplicateId && EfInboxReceiptStore.IsDuplicate(ex, _contextFactory, duplicateId))
            {
                throw new DuplicateInboundMessageException(inboxMessageId.Value, ex);
            }
            catch (DbUpdateException ex) when (idempotencyKey is not null && FindByIdempotencyKey(idempotencyKey) is not null)
            {
                throw new DuplicateIdempotencyKeyException(idempotencyKey, ex);
            }

            return ToRecord(entity);
        }

        public RunRecord FindByIdempotencyKey(string idempotencyKey)
        {
            if (string.IsNullOrEmpty(idempotencyKey))
            {
                return null;
            }

            using var context = _contextFactory.CreateDbContext();
            var entity = context.Runs.AsNoTracking().FirstOrDefault(x => x.IdempotencyKey == idempotencyKey);
            return entity is null ? null : ToRecord(entity);
        }

        public RunRecord Get(string runId)
        {
            using var context = _contextFactory.CreateDbContext();
            var entity = context.Runs.AsNoTracking().FirstOrDefault(x => x.RunId == runId);
            return entity is null ? null : ToRecord(entity);
        }

        public IReadOnlyList<RunRecord> GetAll()
        {
            using var context = _contextFactory.CreateDbContext();
            // SQLite cannot translate ORDER BY on DateTimeOffset; materialize
            // first, then order client-side. The run index is bounded.
            return context.Runs.AsNoTracking()
                .ToList()
                .OrderByDescending(x => x.CreatedAt)
                .Select(ToRecord)
                .ToList();
        }

        // A claimed run is live again: the stop reason and end time a resumed
        // (Stopped/"Interrupted") run carried are cleared with the claim, and so is the pause
        // a resumed (Paused -> Pending) run kept for the executor's check (AB#887).
        public bool MarkRunning(string runId)
        {
            using var context = _contextFactory.CreateDbContext();
            return Live(context, runId, expected: null)
                .ExecuteUpdate(s => s
                    .SetProperty(x => x.Status, RunStatus.Running)
                    .SetProperty(x => x.Error, (string)null)
                    .SetProperty(x => x.CompletedAt, (DateTimeOffset?)null)
                    .SetProperty(x => x.PausedStep, (int?)null)
                    .SetProperty(x => x.PausedQuestion, (string)null)
                    .SetProperty(x => x.PausedAt, (DateTimeOffset?)null)
                    .SetProperty(x => x.PauseExpiresAt, (DateTimeOffset?)null)
                    .SetProperty(x => x.PauseFingerprint, (string)null)) == 1;
        }

        public bool Complete(string runId, Outcome outcome)
        {
            ArgumentNullException.ThrowIfNull(outcome);

            var status = outcome.Result switch
            {
                OutcomeResult.Success => RunStatus.Succeeded,
                OutcomeResult.Failure => RunStatus.Failed,
                OutcomeResult.Stopped => RunStatus.Stopped,
                _ => RunStatus.Failed,
            };
            var outcomeJson = JsonSerializer.Serialize(outcome, AQueenJson.Options);
            var completedAt = _clock.GetUtcNow();

            using var context = _contextFactory.CreateDbContext();
            return Live(context, runId, expected: null)
                .ExecuteUpdate(s => s
                    .SetProperty(x => x.Status, status)
                    .SetProperty(x => x.OutcomeJson, outcomeJson)
                    .SetProperty(x => x.CompletedAt, completedAt)) == 1;
        }

        public bool Fail(string runId, string error, RunStatus? expected = null)
            => Finish(runId, RunStatus.Failed, error, expected);

        public bool MarkStopped(string runId, string reason, RunStatus? expected = null)
            => Finish(runId, RunStatus.Stopped, reason, expected);

        // A Paused run that ends keeps no pause: the columns describe an open question only.
        private bool Finish(string runId, RunStatus status, string error, RunStatus? expected)
        {
            var completedAt = _clock.GetUtcNow();

            using var context = _contextFactory.CreateDbContext();
            return Live(context, runId, expected)
                .ExecuteUpdate(s => s
                    .SetProperty(x => x.Status, status)
                    .SetProperty(x => x.Error, error)
                    .SetProperty(x => x.CompletedAt, completedAt)
                    .SetProperty(x => x.PausedStep, (int?)null)
                    .SetProperty(x => x.PausedQuestion, (string)null)
                    .SetProperty(x => x.PausedAt, (DateTimeOffset?)null)
                    .SetProperty(x => x.PauseExpiresAt, (DateTimeOffset?)null)
                    .SetProperty(x => x.PauseFingerprint, (string)null)) == 1;
        }

        public bool MarkPaused(string runId, RunPause pause)
        {
            ArgumentNullException.ThrowIfNull(pause);

            using var context = _contextFactory.CreateDbContext();
            return Live(context, runId, RunStatus.Running)
                .ExecuteUpdate(s => s
                    .SetProperty(x => x.Status, RunStatus.Paused)
                    .SetProperty(x => x.Error, (string)null)
                    .SetProperty(x => x.CompletedAt, (DateTimeOffset?)null)
                    .SetProperty(x => x.PausedStep, pause.Step)
                    .SetProperty(x => x.PausedQuestion, pause.Question)
                    .SetProperty(x => x.PausedAt, pause.PausedAt)
                    .SetProperty(x => x.PauseExpiresAt, pause.ExpiresAt)
                    .SetProperty(x => x.PauseFingerprint, pause.Fingerprint)) == 1;
        }

        // AB#887: the pause columns stay on the Pending row (read back as ResumedPause) until
        // MarkRunning, so the executor can check the tree again when it claims the run.
        public bool ResumePaused(string runId)
        {
            var resumedAt = _clock.GetUtcNow();
            using var context = _contextFactory.CreateDbContext();
            return Live(context, runId, RunStatus.Paused)
                .ExecuteUpdate(s => s
                    .SetProperty(x => x.Status, RunStatus.Pending)
                    .SetProperty(x => x.ResumedAt, resumedAt)) == 1;
        }

        public bool ReturnToPaused(string runId)
        {
            using var context = _contextFactory.CreateDbContext();
            return Live(context, runId, RunStatus.Pending)
                .Where(x => x.PausedStep != null && x.PausedAt != null && x.PauseExpiresAt != null)
                .ExecuteUpdate(s => s.SetProperty(x => x.Status, RunStatus.Paused)) == 1;
        }

        public bool TryCountResume(string runId, int maxResumes)
        {
            using var context = _contextFactory.CreateDbContext();
            return context.Runs
                .Where(x => x.RunId == runId && x.ResumeCount < maxResumes)
                .ExecuteUpdate(s => s.SetProperty(x => x.ResumeCount, x => x.ResumeCount + 1)) == 1;
        }

        public bool RecordAcceptance(string runId, RunAcceptanceSummary summary, bool onlyIfUnrecorded = false)
        {
            var verdict = summary?.Verdict;
            var reason = summary?.Reason;
            var evidencePresent = summary?.EvidencePresent;

            using var context = _contextFactory.CreateDbContext();
            var row = context.Runs.Where(x => x.RunId == runId);
            if (onlyIfUnrecorded)
            {
                row = row.Where(x => x.Verdict == null);
            }

            return row
                .ExecuteUpdate(s => s
                    .SetProperty(x => x.Verdict, verdict)
                    .SetProperty(x => x.VerdictReason, reason)
                    .SetProperty(x => x.EvidencePresent, evidencePresent)) == 1;
        }

        public bool RecordShip(string runId, RunShip ship, ShipState? expected)
        {
            ArgumentNullException.ThrowIfNull(ship);

            using var context = _contextFactory.CreateDbContext();
            var row = context.Runs.Where(x => x.RunId == runId);
            row = expected is { } state ? row.Where(x => x.ShipState == state) : row.Where(x => x.ShipState == null);
            return row
                .ExecuteUpdate(s => s
                    .SetProperty(x => x.ShipState, ship.State)
                    .SetProperty(x => x.ShipBranch, ship.Branch)
                    .SetProperty(x => x.ShipBaseBranch, ship.BaseBranch)
                    .SetProperty(x => x.ShipCommit, ship.Commit)
                    .SetProperty(x => x.ShippedAt, ship.ShippedAt)) == 1;
        }

        // The compare half of every compare-and-swap: the row, only while it is live
        // (RunInterruption.IsLive), or only while it is exactly the expected live status.
        private static IQueryable<RunEntity> Live(AQueenContext context, string runId, RunStatus? expected)
        {
            var row = context.Runs.Where(x => x.RunId == runId);
            if (expected is { } status)
            {
                RunIndexTransitions.EnsureExpectable(status);
                return status == RunStatus.Stopped
                    ? row.Where(x => x.Status == RunStatus.Stopped && x.Error == RunInterruption.InterruptedReason)
                    : row.Where(x => x.Status == status);
            }

            return row.Where(x => x.Status == RunStatus.Pending
                || x.Status == RunStatus.Running
                || (x.Status == RunStatus.Stopped && x.Error == RunInterruption.InterruptedReason));
        }

        private static RunPause StoredPause(RunEntity entity)
            => entity is { PausedStep: { } step, PausedAt: { } pausedAt, PauseExpiresAt: { } expiresAt }
                ? new RunPause(step, entity.PausedQuestion ?? string.Empty, pausedAt, expiresAt, entity.PauseFingerprint)
                : null;

        private static RunRecord ToRecord(RunEntity entity)
        {
            var outcome = string.IsNullOrEmpty(entity.OutcomeJson)
                ? null
                : JsonSerializer.Deserialize<Outcome>(entity.OutcomeJson, AQueenJson.Options);

            var domain = string.IsNullOrEmpty(entity.DomainJson)
                ? null
                : JsonSerializer.Deserialize<DomainContext>(entity.DomainJson, AQueenJson.Options);

            return new RunRecord
            {
                RunId = entity.RunId,
                Goal = entity.Goal,
                WorkingDir = entity.WorkingDir,
                ChannelId = entity.ChannelId,
                CreatedAt = entity.CreatedAt,
                Status = entity.Status,
                Outcome = outcome,
                Error = entity.Error,
                CompletedAt = entity.CompletedAt,
                Domain = domain,
                Mode = entity.Mode ?? RunMode.Governed,
                ProjectId = entity.ProjectId,
                Source = entity.Source,
                IdempotencyKey = entity.IdempotencyKey,
                FollowsRunId = entity.FollowsRunId,
                Kind = entity.Kind ?? TaskKind.FixBug,
                ResumedAt = entity.ResumedAt,
                ResumeCount = entity.ResumeCount,
                Acceptance = entity.Verdict is { } verdict
                    ? new RunAcceptanceSummary(verdict, entity.VerdictReason, entity.EvidencePresent ?? false)
                    : null,
                Pause = entity.Status == RunStatus.Paused ? StoredPause(entity) : null,
                ResumedPause = entity.Status == RunStatus.Pending ? StoredPause(entity) : null,
                Ship = entity is { ShipState: { } shipState, ShippedAt: { } shippedAt }
                    ? new RunShip(shipState, entity.ShipBranch, entity.ShipBaseBranch, entity.ShipCommit, shippedAt)
                    : null,
            };
        }
    }
}
