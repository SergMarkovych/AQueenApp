using AQueen.App.Data.Runs;
using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.App.Data.Projects
{
    // AB#821: in-memory project store for tests. Same uniqueness rules as
    // EfProjectStore; every operation runs under one lock. Archive pins runs in
    // `runIndex` when one is given; without one there are no runs to pin.
    public sealed class InMemoryProjectStore : IProjectStore
    {
        private readonly Dictionary<string, ProjectRecord> _projects = new(StringComparer.Ordinal);
        private readonly Lock _gate = new();
        private readonly TimeProvider _clock;
        private readonly InMemoryRunIndex _runIndex;

        public InMemoryProjectStore(TimeProvider clock, InMemoryRunIndex runIndex = null)
        {
            ArgumentNullException.ThrowIfNull(clock);
            _clock = clock;
            _runIndex = runIndex;
        }

        public ProjectRecord Get(string projectId)
        {
            lock (_gate)
            {
                return projectId is not null && _projects.TryGetValue(projectId, out var project) ? project : null;
            }
        }

        public IReadOnlyList<ProjectRecord> GetAll()
        {
            lock (_gate)
            {
                return [.. _projects.Values];
            }
        }

        public IReadOnlyList<ProjectRecord> List(bool includeArchived, int limit)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

            lock (_gate)
            {
                return [.. _projects.Values
                    .Where(p => includeArchived || !p.Archived)
                    .OrderBy(p => p.Archived)
                    .ThenByDescending(p => p.CreatedAt)
                    .ThenByDescending(p => p.ProjectId, StringComparer.Ordinal)
                    .Take(limit)];
            }
        }

        public ProjectWriteResult Create(ProjectDraft draft)
        {
            ArgumentNullException.ThrowIfNull(draft);

            lock (_gate)
            {
                var (status, holder) = ProjectUniqueness.Check(_projects.Values, draft, exceptProjectId: null);
                if (status != ProjectWriteStatus.Saved)
                {
                    return new ProjectWriteResult(status, null, holder);
                }

                var project = ToRecord(Ulid.New().Value, draft, _clock.GetUtcNow(), archived: false);
                _projects[project.ProjectId] = project;
                return new ProjectWriteResult(ProjectWriteStatus.Saved, project);
            }
        }

        public ProjectWriteResult Update(string projectId, ProjectDraft draft, IReadOnlyCollection<string> pinRunIds = null)
        {
            ArgumentNullException.ThrowIfNull(draft);

            lock (_gate)
            {
                if (projectId is null || !_projects.TryGetValue(projectId, out var existing))
                {
                    return new ProjectWriteResult(ProjectWriteStatus.NotFound, null);
                }

                if (!existing.Archived)
                {
                    var (status, holder) = ProjectUniqueness.Check(_projects.Values, draft, projectId);
                    if (status != ProjectWriteStatus.Saved)
                    {
                        return new ProjectWriteResult(status, null, holder);
                    }
                }

                PinRuns(pinRunIds, projectId);
                var project = ToRecord(projectId, draft, existing.CreatedAt, existing.Archived);
                _projects[projectId] = project;
                return new ProjectWriteResult(ProjectWriteStatus.Saved, project);
            }
        }

        public bool Archive(string projectId, IReadOnlyCollection<string> pinRunIds = null)
        {
            lock (_gate)
            {
                if (projectId is null || !_projects.TryGetValue(projectId, out var existing))
                {
                    return false;
                }

                PinRuns(pinRunIds, projectId);

                _projects[projectId] = Copy(existing, archived: true, existing.DefaultRiskHint);
                return true;
            }
        }

        private void PinRuns(IReadOnlyCollection<string> pinRunIds, string projectId)
        {
            foreach (var runId in pinRunIds ?? [])
            {
                _runIndex?.PinProject(runId, projectId);
            }
        }

        private static ProjectRecord Copy(ProjectRecord existing, bool archived, RiskClass? defaultRiskHint) => new()
        {
            ProjectId = existing.ProjectId,
            Name = existing.Name,
            WorkingDir = existing.WorkingDir,
            NormalizedWorkingDir = existing.NormalizedWorkingDir,
            ChannelId = existing.ChannelId,
            DefaultRunMode = existing.DefaultRunMode,
            DefaultRiskHint = defaultRiskHint,
            PauseTtlDays = existing.PauseTtlDays,
            CreatedAt = existing.CreatedAt,
            Archived = archived,
        };

        private static ProjectRecord ToRecord(string projectId, ProjectDraft draft, DateTimeOffset createdAt, bool archived) => new()
        {
            ProjectId = projectId,
            Name = draft.Name,
            WorkingDir = draft.WorkingDir,
            NormalizedWorkingDir = draft.NormalizedWorkingDir,
            ChannelId = draft.ChannelId,
            DefaultRunMode = draft.DefaultRunMode,
            DefaultRiskHint = draft.DefaultRiskHint,
            PauseTtlDays = draft.PauseTtlDays,
            CreatedAt = createdAt,
            Archived = archived,
        };
    }
}
