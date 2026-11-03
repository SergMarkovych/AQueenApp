using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.EntityFrameworkCore;

namespace AQueen.App.Data.Projects
{
    // AB#821: EF-backed project store. Singleton like EfRunIndex: a short-lived
    // AQueenContext per operation via IDbContextFactory. Each create / update reads
    // the competing claims and writes inside one context and transaction, and writes
    // are serialized in-process so two concurrent requests cannot both pass the
    // uniqueness check (the host is the only writer of the database). Archive also
    // writes Run.ProjectId (pinning), in the same transaction as the archived flag.
    public sealed class EfProjectStore : IProjectStore
    {
        private readonly IDbContextFactory<AQueenContext> _contextFactory;
        private readonly TimeProvider _clock;
        private readonly Lock _writeGate = new();

        public EfProjectStore(IDbContextFactory<AQueenContext> contextFactory, TimeProvider clock)
        {
            ArgumentNullException.ThrowIfNull(contextFactory);
            ArgumentNullException.ThrowIfNull(clock);
            _contextFactory = contextFactory;
            _clock = clock;
        }

        public ProjectRecord Get(string projectId)
        {
            using var context = _contextFactory.CreateDbContext();
            var entity = context.Projects.AsNoTracking().FirstOrDefault(x => x.Id == projectId);
            return entity is null ? null : ToRecord(entity);
        }

        public IReadOnlyList<ProjectRecord> GetAll()
        {
            using var context = _contextFactory.CreateDbContext();
            return context.Projects.AsNoTracking()
                .ToList()
                .Select(ToRecord)
                .ToList();
        }

        // SQLite cannot translate ORDER BY on DateTimeOffset; the ULID id sorts by creation
        // time, so the order and the cap are both applied in the query.
        public IReadOnlyList<ProjectRecord> List(bool includeArchived, int limit)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

            using var context = _contextFactory.CreateDbContext();
            var projects = context.Projects.AsNoTracking();
            if (!includeArchived)
            {
                projects = projects.Where(x => !x.Archived);
            }

            return projects
                .OrderBy(x => x.Archived)
                .ThenByDescending(x => x.Id)
                .Take(limit)
                .ToList()
                .Select(ToRecord)
                .ToList();
        }

        public ProjectWriteResult Create(ProjectDraft draft)
        {
            ArgumentNullException.ThrowIfNull(draft);

            lock (_writeGate)
            {
                using var context = _contextFactory.CreateDbContext();
                using var transaction = context.Database.BeginTransaction();

                var (status, holder) = ProjectUniqueness.Check(ActiveClaims(context), draft, exceptProjectId: null);
                if (status != ProjectWriteStatus.Saved)
                {
                    return new ProjectWriteResult(status, null, holder);
                }

                var entity = new ProjectEntity
                {
                    Id = Ulid.New().Value,
                    CreatedAt = _clock.GetUtcNow(),
                    Archived = false,
                };
                Apply(entity, draft);
                context.Projects.Add(entity);
                context.SaveChanges();
                transaction.Commit();

                return new ProjectWriteResult(ProjectWriteStatus.Saved, ToRecord(entity));
            }
        }

        public ProjectWriteResult Update(string projectId, ProjectDraft draft, IReadOnlyCollection<string> pinRunIds = null)
        {
            ArgumentNullException.ThrowIfNull(draft);

            lock (_writeGate)
            {
                using var context = _contextFactory.CreateDbContext();
                using var transaction = context.Database.BeginTransaction();

                var entity = context.Projects.FirstOrDefault(x => x.Id == projectId);
                if (entity is null)
                {
                    return new ProjectWriteResult(ProjectWriteStatus.NotFound, null);
                }

                if (!entity.Archived)
                {
                    var (status, holder) = ProjectUniqueness.Check(ActiveClaims(context), draft, projectId);
                    if (status != ProjectWriteStatus.Saved)
                    {
                        return new ProjectWriteResult(status, null, holder);
                    }
                }

                Apply(entity, draft);
                PinRuns(context, pinRunIds, projectId);
                context.SaveChanges();
                transaction.Commit();

                return new ProjectWriteResult(ProjectWriteStatus.Saved, ToRecord(entity));
            }
        }

        public bool Archive(string projectId, IReadOnlyCollection<string> pinRunIds = null)
        {
            lock (_writeGate)
            {
                using var context = _contextFactory.CreateDbContext();
                using var transaction = context.Database.BeginTransaction();

                var entity = context.Projects.FirstOrDefault(x => x.Id == projectId);
                if (entity is null)
                {
                    return false;
                }

                entity.Archived = true;

                PinRuns(context, pinRunIds, projectId);

                context.SaveChanges();
                transaction.Commit();
                return true;
            }
        }

        // Only runs with no project yet: a run started for (or already pinned to)
        // another project keeps it. Tracked, so the caller's SaveChanges writes it.
        private static void PinRuns(AQueenContext context, IReadOnlyCollection<string> pinRunIds, string projectId)
        {
            if (pinRunIds is not { Count: > 0 })
            {
                return;
            }

            var runIds = pinRunIds.ToArray();
            foreach (var run in context.Runs.Where(r => runIds.Contains(r.RunId) && r.ProjectId == null).ToList())
            {
                run.ProjectId = projectId;
            }
        }

        private static List<ProjectRecord> ActiveClaims(AQueenContext context)
            => context.Projects.AsNoTracking()
                .Where(x => !x.Archived)
                .ToList()
                .Select(ToRecord)
                .ToList();

        private static void Apply(ProjectEntity entity, ProjectDraft draft)
        {
            entity.Name = draft.Name;
            entity.WorkingDir = draft.WorkingDir;
            entity.NormalizedWorkingDir = draft.NormalizedWorkingDir;
            entity.ChannelId = draft.ChannelId;
            entity.DefaultRunMode = draft.DefaultRunMode;
            entity.DefaultRiskHint = draft.DefaultRiskHint;
            entity.PauseTtlDays = draft.PauseTtlDays;
        }

        private static ProjectRecord ToRecord(ProjectEntity entity) => new()
        {
            ProjectId = entity.Id,
            Name = entity.Name,
            WorkingDir = entity.WorkingDir,
            NormalizedWorkingDir = entity.NormalizedWorkingDir,
            ChannelId = entity.ChannelId,
            DefaultRunMode = entity.DefaultRunMode,
            DefaultRiskHint = entity.DefaultRiskHint,
            PauseTtlDays = entity.PauseTtlDays,
            CreatedAt = entity.CreatedAt,
            Archived = entity.Archived,
        };
    }
}
