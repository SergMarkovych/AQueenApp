using AQueen.Types.Ids;

namespace AQueen.App.Data.Projects
{
    // AB#821: in-memory project store for tests. Same uniqueness rules as
    // EfProjectStore; every operation runs under one lock.
    public sealed class InMemoryProjectStore : IProjectStore
    {
        private readonly Dictionary<string, ProjectRecord> _projects = new(StringComparer.Ordinal);
        private readonly Lock _gate = new();
        private readonly TimeProvider _clock;

        public InMemoryProjectStore(TimeProvider clock)
        {
            ArgumentNullException.ThrowIfNull(clock);
            _clock = clock;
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

        public ProjectWriteResult Create(ProjectDraft draft)
        {
            ArgumentNullException.ThrowIfNull(draft);

            lock (_gate)
            {
                var status = ProjectUniqueness.Check(_projects.Values, draft, exceptProjectId: null);
                if (status != ProjectWriteStatus.Saved)
                {
                    return new ProjectWriteResult(status, null);
                }

                var project = ToRecord(Ulid.New().Value, draft, _clock.GetUtcNow(), archived: false);
                _projects[project.ProjectId] = project;
                return new ProjectWriteResult(ProjectWriteStatus.Saved, project);
            }
        }

        public ProjectWriteResult Update(string projectId, ProjectDraft draft)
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
                    var status = ProjectUniqueness.Check(_projects.Values, draft, projectId);
                    if (status != ProjectWriteStatus.Saved)
                    {
                        return new ProjectWriteResult(status, null);
                    }
                }

                var project = ToRecord(projectId, draft, existing.CreatedAt, existing.Archived);
                _projects[projectId] = project;
                return new ProjectWriteResult(ProjectWriteStatus.Saved, project);
            }
        }

        public bool Archive(string projectId)
        {
            lock (_gate)
            {
                if (projectId is null || !_projects.TryGetValue(projectId, out var existing))
                {
                    return false;
                }

                _projects[projectId] = new ProjectRecord
                {
                    ProjectId = existing.ProjectId,
                    Name = existing.Name,
                    WorkingDir = existing.WorkingDir,
                    NormalizedWorkingDir = existing.NormalizedWorkingDir,
                    ChannelId = existing.ChannelId,
                    DefaultRunMode = existing.DefaultRunMode,
                    CreatedAt = existing.CreatedAt,
                    Archived = true,
                };
                return true;
            }
        }

        private static ProjectRecord ToRecord(string projectId, ProjectDraft draft, DateTimeOffset createdAt, bool archived) => new()
        {
            ProjectId = projectId,
            Name = draft.Name,
            WorkingDir = draft.WorkingDir,
            NormalizedWorkingDir = draft.NormalizedWorkingDir,
            ChannelId = draft.ChannelId,
            DefaultRunMode = draft.DefaultRunMode,
            CreatedAt = createdAt,
            Archived = archived,
        };
    }
}
