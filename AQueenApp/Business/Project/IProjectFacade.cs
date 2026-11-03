using AQueen.Dto;
using AQueen.Messages;

namespace AQueen.App.Business.Project
{
    // AB#821: projects — named working directories runs are started for. Failures
    // carry ProjectErrorCodes, or RunErrorCodes for a working dir the run policy
    // refuses (WorkingDirNotAllowed) or that does not exist ("ERRRUN002").
    public interface IProjectFacade
    {
        // Ordered by name; archived projects only when includeArchived. At most
        // Projects:MaxListed (AB#826): non-archived first, then the most recently created.
        Task<Result<IReadOnlyList<ProjectMessage>>> GetProjectsAsync(bool includeArchived);

        // Fails NotFound for an unknown id (archived projects are returned).
        Task<Result<ProjectMessage>> GetProjectAsync(string projectId);

        // Fails Invalid / ERRRUN002 / WorkingDirNotAllowed for bad input and Conflict
        // when a non-archived project already has the name or the working dir.
        Task<Result<ProjectMessage>> CreateProjectAsync(ProjectRequestDto request);

        // Replaces every field (see ProjectRequestDto). Create's failures, plus NotFound.
        Task<Result<ProjectMessage>> UpdateProjectAsync(string projectId, ProjectRequestDto request);

        // Archives — never deletes — so run history keeps its project. Fails NotFound
        // for an unknown id and Conflict while the project has Pending / Running runs.
        Task<Result> ArchiveProjectAsync(string projectId);

        // AB#857: whether the project's folder has uncommitted changes (null when that cannot
        // be told, including a folder the run policy would refuse). Fails NotFound for an
        // unknown id.
        Task<Result<ProjectWorkingTreeMessage>> GetWorkingTreeAsync(string projectId, CancellationToken ct = default);
    }
}
