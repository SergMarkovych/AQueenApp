using System.Net.Http.Json;
using AQueen.Dto;
using AQueen.Messages;

namespace AQueen.Helper
{
    /// <summary>
    /// Typed client for the AQueenApp project API (AB#821). Inject via IHttpClientFactory:
    ///
    ///     services.AddHttpClient&lt;IProjectHelper, ProjectHelper&gt;(c => c.BaseAddress = new Uri(...))
    ///         .AddAQueenApiToken(); // AB#862: the API needs its bearer token
    /// </summary>
    public class ProjectHelper(HttpClient httpClient) : IProjectHelper
    {
        public async Task<IReadOnlyList<ProjectMessage>> GetProjectsAsync(bool includeArchived = false, CancellationToken ct = default)
        {
            return await httpClient
                .GetFromJsonAsync<IReadOnlyList<ProjectMessage>>(
                    includeArchived ? "api/projects?includeArchived=true" : "api/projects", ct)
                .ConfigureAwait(false);
        }

        public async Task<ProjectWorkingTreeMessage> GetWorkingTreeAsync(string projectId, CancellationToken ct = default)
        {
            return await httpClient
                .GetFromJsonAsync<ProjectWorkingTreeMessage>($"api/projects/{Uri.EscapeDataString(projectId)}/working-tree", ct)
                .ConfigureAwait(false);
        }

        public async Task<ProjectMessage> GetProjectAsync(string projectId, CancellationToken ct = default)
        {
            return await httpClient
                .GetFromJsonAsync<ProjectMessage>($"api/projects/{Uri.EscapeDataString(projectId)}", ct)
                .ConfigureAwait(false);
        }

        public async Task<ProjectMessage> CreateProjectAsync(ProjectRequestDto request, CancellationToken ct = default)
        {
            using var response = await httpClient
                .PostAsJsonAsync("api/projects", request, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content
                .ReadFromJsonAsync<ProjectMessage>(ct)
                .ConfigureAwait(false);
        }

        public async Task<ProjectMessage> UpdateProjectAsync(string projectId, ProjectRequestDto request, CancellationToken ct = default)
        {
            using var response = await httpClient
                .PutAsJsonAsync($"api/projects/{Uri.EscapeDataString(projectId)}", request, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content
                .ReadFromJsonAsync<ProjectMessage>(ct)
                .ConfigureAwait(false);
        }

        public async Task ArchiveProjectAsync(string projectId, CancellationToken ct = default)
        {
            using var response = await httpClient
                .DeleteAsync(new Uri($"api/projects/{Uri.EscapeDataString(projectId)}", UriKind.Relative), ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
        }
    }
}
