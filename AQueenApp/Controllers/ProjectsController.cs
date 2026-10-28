using AQueen.App.Business.Project;
using AQueen.Dto;
using AQueen.Messages;
using Microsoft.AspNetCore.Mvc;

namespace AQueen.App.Controllers
{
    // AB#821: projects — named working directories runs (tasks) are started for.
    // TODO: protect endpoints once an authentication scheme is wired in
    //       ServiceExtensions.cs, then add [Authorize] here.
    [ApiController]
    [Route("api/projects")]
    public class ProjectsController(IProjectFacade projectFacade) : ControllerBase
    {
        // GET /api/projects — ordered by name; ?includeArchived=true adds archived ones.
        [HttpGet]
        public async Task<IActionResult> GetProjects([FromQuery] bool includeArchived = false)
        {
            var result = await projectFacade.GetProjectsAsync(includeArchived).ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : ToErrorResult(result.Error);
        }

        // GET /api/projects/{projectId} — 200, 404 unknown project.
        [HttpGet("{projectId}")]
        public async Task<IActionResult> GetProject(string projectId)
        {
            var result = await projectFacade.GetProjectAsync(projectId).ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : ToErrorResult(result.Error);
        }

        // GET /api/projects/{projectId}/working-tree — AB#857: whether the project's folder
        // has uncommitted changes (null when unknown). 200, 404 unknown project.
        [HttpGet("{projectId}/working-tree")]
        public async Task<IActionResult> GetWorkingTree(string projectId, CancellationToken ct)
        {
            var result = await projectFacade.GetWorkingTreeAsync(projectId, ct).ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : ToErrorResult(result.Error);
        }

        // POST /api/projects — 201 + Location, 400 invalid input, 409 name or working
        // dir already used by a non-archived project.
        [HttpPost]
        public async Task<IActionResult> CreateProject([FromBody] ProjectRequestDto request)
        {
            var result = await projectFacade.CreateProjectAsync(request).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                return ToErrorResult(result.Error);
            }

            return CreatedAtAction(
                nameof(GetProject),
                new { projectId = result.Value.ProjectId },
                result.Value);
        }

        // PUT /api/projects/{projectId} — replaces the project. 200, 400, 404, 409.
        [HttpPut("{projectId}")]
        public async Task<IActionResult> UpdateProject(string projectId, [FromBody] ProjectRequestDto request)
        {
            var result = await projectFacade.UpdateProjectAsync(projectId, request).ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : ToErrorResult(result.Error);
        }

        // DELETE /api/projects/{projectId} — archives (never deletes). 204, 404 unknown
        // project, 409 while it has pending / running tasks.
        [HttpDelete("{projectId}")]
        public async Task<IActionResult> ArchiveProject(string projectId)
        {
            var result = await projectFacade.ArchiveProjectAsync(projectId).ConfigureAwait(false);
            return result.IsSuccess ? NoContent() : ToErrorResult(result.Error);
        }

        private IActionResult ToErrorResult(ResultError error) => error.Code switch
        {
            ProjectErrorCodes.NotFound => NotFound(error),
            ProjectErrorCodes.Conflict => Conflict(error),
            _ => BadRequest(error),
        };
    }
}
