using System.Text.Json;
using AQueen.Messages;
using AQueen.Types;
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

        public RunRecord Register(string goal, string workingDir, string channelId = null, DomainContext domain = null, RunMode mode = RunMode.Governed, string projectId = null)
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
            };

            using var context = _contextFactory.CreateDbContext();
            context.Runs.Add(entity);
            context.SaveChanges();

            return ToRecord(entity);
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

        public void MarkRunning(string runId)
        {
            using var context = _contextFactory.CreateDbContext();
            var entity = context.Runs.FirstOrDefault(x => x.RunId == runId);
            if (entity is null)
            {
                return;
            }

            entity.Status = RunStatus.Running;
            context.SaveChanges();
        }

        public void Complete(string runId, Outcome outcome)
        {
            ArgumentNullException.ThrowIfNull(outcome);

            using var context = _contextFactory.CreateDbContext();
            var entity = context.Runs.FirstOrDefault(x => x.RunId == runId);
            if (entity is null)
            {
                return;
            }

            entity.Status = outcome.Result switch
            {
                OutcomeResult.Success => RunStatus.Succeeded,
                OutcomeResult.Failure => RunStatus.Failed,
                OutcomeResult.Stopped => RunStatus.Stopped,
                _ => RunStatus.Failed,
            };
            entity.OutcomeJson = JsonSerializer.Serialize(outcome, AQueenJson.Options);
            entity.CompletedAt = _clock.GetUtcNow();
            context.SaveChanges();
        }

        public void Fail(string runId, string error)
        {
            using var context = _contextFactory.CreateDbContext();
            var entity = context.Runs.FirstOrDefault(x => x.RunId == runId);
            if (entity is null)
            {
                return;
            }

            entity.Status = RunStatus.Failed;
            entity.Error = error;
            entity.CompletedAt = _clock.GetUtcNow();
            context.SaveChanges();
        }

        public void MarkStopped(string runId, string reason)
        {
            using var context = _contextFactory.CreateDbContext();
            var entity = context.Runs.FirstOrDefault(x => x.RunId == runId);
            if (entity is null)
            {
                return;
            }

            entity.Status = RunStatus.Stopped;
            entity.Error = reason;
            entity.CompletedAt = _clock.GetUtcNow();
            context.SaveChanges();
        }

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
            };
        }
    }
}
