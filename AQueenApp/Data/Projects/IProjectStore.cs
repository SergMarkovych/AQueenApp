using System.Runtime.InteropServices;
using AQueen.Types.Enums;

namespace AQueen.App.Data.Projects
{
    // AB#821: a stored project. Immutable snapshot; writes go through IProjectStore.
    public sealed class ProjectRecord
    {
        public required string ProjectId { get; init; }

        public required string Name { get; init; }

        public required string WorkingDir { get; init; }

        public required string NormalizedWorkingDir { get; init; }

        public string ChannelId { get; init; }

        public RunMode DefaultRunMode { get; init; }

        public RiskClass? DefaultRiskHint { get; init; }

        public required DateTimeOffset CreatedAt { get; init; }

        public bool Archived { get; init; }
    }

    // The validated fields of a create / update. WorkingDir is absolute; NormalizedWorkingDir is
    // IWorkingDirPolicy.ResolveRealPath(WorkingDir), computed once by the caller.
    public sealed record ProjectDraft(
        string Name,
        string WorkingDir,
        string NormalizedWorkingDir,
        string ChannelId,
        RunMode DefaultRunMode);

    public enum ProjectWriteStatus
    {
        Saved,
        NotFound,
        NameTaken,
        WorkingDirTaken,
    }

    // Project is the saved record when Status is Saved, else null. Holder is the
    // non-archived project that already has the name / working dir when Status is
    // NameTaken / WorkingDirTaken, else null.
    [StructLayout(LayoutKind.Auto)]
    public readonly record struct ProjectWriteResult(ProjectWriteStatus Status, ProjectRecord Project, ProjectRecord Holder = null);

    // The project store. Name and working-dir uniqueness hold only among
    // non-archived projects, so they are enforced here — the uniqueness check and
    // the write are one atomic step — rather than by a database unique index.
    public interface IProjectStore
    {
        // Null when no project has that id.
        ProjectRecord Get(string projectId);

        // Every project, archived included, in no particular order.
        IReadOnlyList<ProjectRecord> GetAll();

        // Saved, or NameTaken / WorkingDirTaken when a non-archived project already
        // has the name (case-insensitive) or the normalized working dir.
        ProjectWriteResult Create(ProjectDraft draft);

        // Replaces the project's fields. NotFound for an unknown id; NameTaken /
        // WorkingDirTaken as Create, against the other non-archived projects (an
        // archived project being edited is not checked — it holds no claim). In the
        // same write, pins each of `pinRunIds` that has no project yet to it (see Archive).
        ProjectWriteResult Update(string projectId, ProjectDraft draft, IReadOnlyCollection<string> pinRunIds = null);

        // Marks the project archived (idempotent) and, in the same write, pins each of
        // `pinRunIds` that has no project yet to it, so runs attributed to it by folder
        // stay its history once a new project claims that folder. False for an
        // unknown id (nothing written).
        bool Archive(string projectId, IReadOnlyCollection<string> pinRunIds = null);

        // ADR-0023: sets or clears (null) the project's default risk hint; Create and Update
        // leave it as it is. False for an unknown id. Throws for Blocked or an undefined value.
        bool SetDefaultRiskHint(string projectId, RiskClass? hint);
    }

    public static class ProjectRiskHint
    {
        public static void EnsureValid(RiskClass? hint)
        {
            if (hint is { } value && (value == RiskClass.Blocked || !Enum.IsDefined(value)))
            {
                throw new ArgumentOutOfRangeException(nameof(hint), value, "a project risk hint is low, medium or high");
            }
        }
    }

    public static class ProjectUniqueness
    {
        // The claim a draft would collide with among `projects`, ignoring archived
        // ones and the project being updated (`exceptProjectId`): Saved with no holder
        // when there is none, else the status and the project holding the claim.
        public static (ProjectWriteStatus Status, ProjectRecord Holder) Check(
            IEnumerable<ProjectRecord> projects, ProjectDraft draft, string exceptProjectId)
        {
            ArgumentNullException.ThrowIfNull(projects);
            ArgumentNullException.ThrowIfNull(draft);

            var claims = projects
                .Where(p => !p.Archived && !string.Equals(p.ProjectId, exceptProjectId, StringComparison.Ordinal))
                .ToList();

            var nameHolder = claims.Find(p => string.Equals(p.Name, draft.Name, StringComparison.OrdinalIgnoreCase));
            if (nameHolder is not null)
            {
                return (ProjectWriteStatus.NameTaken, nameHolder);
            }

            var dirHolder = claims.Find(p => ProjectWorkingDir.AreSame(p.NormalizedWorkingDir, draft.NormalizedWorkingDir));
            return dirHolder is null
                ? (ProjectWriteStatus.Saved, null)
                : (ProjectWriteStatus.WorkingDirTaken, dirHolder);
        }
    }
}
