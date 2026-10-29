using AQueen.Dto;
using AQueen.Messages;

namespace AQueen.Helper
{
    // AB#821: typed client for the AQueenApp project API. Every call throws
    // HttpRequestException on a non-success status (400 invalid input, 404 unknown
    // project, 409 name / working dir taken or archiving a project with active tasks).
    public interface IProjectHelper
    {
        Task<IReadOnlyList<ProjectMessage>> GetProjectsAsync(bool includeArchived = false, CancellationToken ct = default);

        Task<ProjectMessage> GetProjectAsync(string projectId, CancellationToken ct = default);

        Task<ProjectMessage> CreateProjectAsync(ProjectRequestDto request, CancellationToken ct = default);

        Task<ProjectMessage> UpdateProjectAsync(string projectId, ProjectRequestDto request, CancellationToken ct = default);

        // Archives the project (DELETE never hard-deletes).
        Task ArchiveProjectAsync(string projectId, CancellationToken ct = default);

        // AB#857: GET /api/projects/{projectId}/working-tree — whether the project's folder
        // has uncommitted changes.
        Task<ProjectWorkingTreeMessage> GetWorkingTreeAsync(string projectId, CancellationToken ct = default);
    }
}
