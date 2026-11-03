using System.Net;
using System.Text;
using System.Text.Json;
using AQueen.App.BackgroundTasks;
using AQueen.App.Data;
using AQueen.App.Data.Runs;
using AQueen.Dto;
using AQueen.Helper;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using AQueen.Tests.TestBase;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Integration
{
    // AB#821: the project endpoints and the project-aware run endpoints through the
    // real HTTP stack — status codes, error codes, Location, the snake_case run-mode
    // wire form, and the typed helpers. Production DI graph with the run executor
    // removed (started runs stay Pending) and the working-dir guard enforced on a
    // temp root. Names and directories are unique per test, so the tests do not
    // depend on what else is in the database.
    [TestClass]
    public class ProjectsEndpointTests
    {
        private const string UnknownId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1";

        private string _dbPath;
        private string _root;
        private string _outsideRoot;
        private WebApplicationFactory<AQueenApp.Program> _factory;
        private HttpClient _client;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-projects-{Guid.NewGuid():N}.db");
            _root = Directory.CreateTempSubdirectory("aqueen-projects-root-").FullName;
            _outsideRoot = Directory.CreateTempSubdirectory("aqueen-projects-outside-").FullName;

            _factory = new WebApplicationFactory<AQueenApp.Program>()
                .WithWebHostBuilder(b =>
                {
                    b.UseSetting("ConnectionStrings:Default", $"Data Source={_dbPath}");
                    b.UseTestApiToken();
                    b.ConfigureTestServices(services =>
                    {
                        var executor = services.Single(d =>
                            d.ServiceType == typeof(IHostedService)
                            && d.ImplementationType == typeof(RunExecutionService));
                        services.Remove(executor);
                        services.PostConfigure<RunWorkspaceOptions>(o => o.AllowedWorkingRoots = [_root]);
                    });
                });

            var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<AQueenContext>>();
            using (var context = dbFactory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }).WithApiToken();
        }

        [TestCleanup]
        public void Cleanup()
        {
            _client?.Dispose();
            _factory?.Dispose();
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_outsideRoot, recursive: true); } catch (IOException) { }

            SqliteConnection.ClearAllPools();
            try
            {
                if (_dbPath is not null && File.Exists(_dbPath))
                {
                    File.Delete(_dbPath);
                }
            }
            catch (IOException)
            {
                // Best-effort cleanup; a leaked temp db file is harmless.
            }
        }

        [TestMethod]
        public async Task PostProject_Valid_Returns201WithLocationAndSnakeCaseRunMode()
        {
            // Arrange
            var name = UniqueName();
            var dir = NewProjectDir();

            // Act
            using var response = await PostJsonAsync(
                "/api/projects",
                new { name, workingDir = dir, channelId = "chan-a", defaultRunMode = "a_prime" });
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            // Assert
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            var root = body.RootElement;
            var projectId = root.GetProperty("projectId").GetString();
            Assert.AreEqual($"/api/projects/{projectId}", response.Headers.Location?.AbsolutePath);
            Assert.AreEqual(name, root.GetProperty("name").GetString());
            Assert.AreEqual(dir, root.GetProperty("workingDir").GetString());
            Assert.AreEqual("chan-a", root.GetProperty("channelId").GetString());
            Assert.AreEqual("a_prime", root.GetProperty("defaultRunMode").GetString());
            Assert.IsFalse(root.GetProperty("archived").GetBoolean());
            Assert.AreEqual(0, root.GetProperty("activeTaskCount").GetInt32());
        }

        [TestMethod]
        public async Task GetProject_UnknownId_Returns404WithProjectNotFoundCode()
        {
            // Act
            using var response = await _client.GetAsync(new Uri($"/api/projects/{UnknownId}", UriKind.Relative));

            // Assert
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
            Assert.AreEqual("ERRPRJ404", await ErrorCodeAsync(response));
        }

        [TestMethod]
        public async Task PostProject_DuplicateNameInOtherCase_Returns409()
        {
            // Arrange
            var name = UniqueName();
            await CreateProjectAsync(name, NewProjectDir());

            // Act
            using var response = await PostJsonAsync("/api/projects", new { name = name.ToUpperInvariant(), workingDir = NewProjectDir() });

            // Assert
            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
            Assert.AreEqual("ERRPRJ409", await ErrorCodeAsync(response));
        }

        [TestMethod]
        public async Task PostProject_BlankName_Returns400Prj001()
        {
            // Act
            using var response = await PostJsonAsync("/api/projects", new { name = "  ", workingDir = NewProjectDir() });

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.AreEqual("ERRPRJ001", await ErrorCodeAsync(response));
        }

        [TestMethod]
        public async Task PostProject_NonExistentDirUnderTheRoot_Returns400Run002()
        {
            // Act
            using var response = await PostJsonAsync(
                "/api/projects", new { name = UniqueName(), workingDir = Path.Combine(_root, "missing") });

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.AreEqual("ERRRUN002", await ErrorCodeAsync(response));
        }

        [TestMethod]
        public async Task PostProject_DirOutsideAllowedRoots_Returns400Run004()
        {
            // Act
            using var response = await PostJsonAsync("/api/projects", new { name = UniqueName(), workingDir = _outsideRoot });

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.AreEqual("ERRRUN004", await ErrorCodeAsync(response));
        }

        [TestMethod]
        public async Task PutProject_UnknownId_Returns404()
        {
            // Act
            using var response = await SendJsonAsync(
                HttpMethod.Put, $"/api/projects/{UnknownId}", new { name = UniqueName(), workingDir = NewProjectDir() });

            // Assert
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }

        [TestMethod]
        public async Task PutProject_Valid_Returns200WithTheReplacedProject()
        {
            // Arrange
            var projectId = await CreateProjectAsync(UniqueName(), NewProjectDir());
            var newName = UniqueName();

            // Act
            using var response = await SendJsonAsync(
                HttpMethod.Put, $"/api/projects/{projectId}", new { name = newName, workingDir = NewProjectDir(), defaultRunMode = "a_prime" });
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual(newName, body.RootElement.GetProperty("name").GetString());
            Assert.AreEqual("a_prime", body.RootElement.GetProperty("defaultRunMode").GetString());
        }

        [TestMethod]
        public async Task PutProject_DefaultRiskHint_SetsThenClears()
        {
            // Arrange
            var name = UniqueName();
            var dir = NewProjectDir();
            var projectId = await CreateProjectAsync(name, dir);

            // Act
            using var set = await SendJsonAsync(HttpMethod.Put, $"/api/projects/{projectId}", new { name, workingDir = dir, defaultRiskHint = "low" });
            using var setBody = JsonDocument.Parse(await set.Content.ReadAsStringAsync());
            using var cleared = await SendJsonAsync(HttpMethod.Put, $"/api/projects/{projectId}", new { name, workingDir = dir, defaultRiskHint = (string)null });
            using var fetched = JsonDocument.Parse(await _client.GetStringAsync(new Uri($"/api/projects/{projectId}", UriKind.Relative)));

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, set.StatusCode);
            Assert.AreEqual("low", HintOf(setBody.RootElement));
            Assert.AreEqual(HttpStatusCode.OK, cleared.StatusCode);
            Assert.IsNull(HintOf(fetched.RootElement), "a cleared hint is absent (null)");
        }

        [TestMethod]
        public async Task Helper_UpdateProject_RoundTripsTheDefaultRiskHint()
        {
            // Arrange
            var projects = new ProjectHelper(_client);
            var name = UniqueName();
            var dir = NewProjectDir();
            var created = await projects.CreateProjectAsync(new ProjectRequestDto { Name = name, WorkingDir = dir, DefaultRiskHint = RiskClass.Low });

            // Act
            var raised = await projects.UpdateProjectAsync(created.ProjectId, new ProjectRequestDto { Name = name, WorkingDir = dir, DefaultRiskHint = RiskClass.High });
            var afterRaise = await projects.GetProjectAsync(created.ProjectId);
            await projects.UpdateProjectAsync(created.ProjectId, new ProjectRequestDto { Name = name, WorkingDir = dir });
            var afterClear = await projects.GetProjectAsync(created.ProjectId);

            // Assert
            Assert.AreEqual(RiskClass.Low, created.DefaultRiskHint);
            Assert.AreEqual(RiskClass.High, raised.DefaultRiskHint);
            Assert.AreEqual(RiskClass.High, afterRaise.DefaultRiskHint);
            Assert.IsNull(afterClear.DefaultRiskHint);
        }

        [TestMethod]
        [DataRow("\"extreme\"")]
        [DataRow("\"blocked\"")]
        [DataRow("42")]
        public async Task PutProject_InvalidDefaultRiskHint_Returns400(string hintJson)
        {
            // Arrange
            var name = UniqueName();
            var dir = NewProjectDir();
            var projectId = await CreateProjectAsync(name, dir);
            var payload = $"{{\"name\":{JsonSerializer.Serialize(name)},\"workingDir\":{JsonSerializer.Serialize(dir)},\"defaultRiskHint\":{hintJson}}}";

            // Act
            using var request = new HttpRequestMessage(HttpMethod.Put, new Uri($"/api/projects/{projectId}", UriKind.Relative))
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            using var response = await _client.SendAsync(request);
            using var fetched = JsonDocument.Parse(await _client.GetStringAsync(new Uri($"/api/projects/{projectId}", UriKind.Relative)));

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, await response.Content.ReadAsStringAsync());
            Assert.IsNull(HintOf(fetched.RootElement), "a cleared hint is absent (null)");
        }

        [TestMethod]
        public async Task DeleteProject_WithAnActiveRun_Returns409_ThenArchivesOnceItFinishes()
        {
            // Arrange
            var projectId = await CreateProjectAsync(UniqueName(), NewProjectDir());
            var index = _factory.Services.GetRequiredService<IRunIndex>();
            var run = index.Register("g", "wd", projectId: projectId);

            // Act
            using var whileActive = await _client.DeleteAsync(new Uri($"/api/projects/{projectId}", UriKind.Relative));
            index.Fail(run.RunId, "boom", RunStopReason.Error);
            using var afterFinish = await _client.DeleteAsync(new Uri($"/api/projects/{projectId}", UriKind.Relative));
            var visible = await _client.GetStringAsync(new Uri("/api/projects", UriKind.Relative));
            var all = await _client.GetStringAsync(new Uri("/api/projects?includeArchived=true", UriKind.Relative));

            // Assert
            Assert.AreEqual(HttpStatusCode.Conflict, whileActive.StatusCode);
            Assert.AreEqual("ERRPRJ409", await ErrorCodeAsync(whileActive));
            Assert.AreEqual(HttpStatusCode.NoContent, afterFinish.StatusCode);
            Assert.IsFalse(visible.Contains(projectId, StringComparison.Ordinal), "archived projects are hidden by default");
            StringAssert.Contains(all, projectId);
        }

        [TestMethod]
        public async Task PostRun_ForProject_Returns202AndTheRunCarriesTheProject()
        {
            // Arrange
            var name = UniqueName();
            var dir = NewProjectDir();
            var projectId = await CreateProjectAsync(name, dir);

            // Act
            using var started = await PostJsonAsync("/api/runs", new { goal = "g", projectId });
            using var startedBody = JsonDocument.Parse(await started.Content.ReadAsStringAsync());
            var runId = startedBody.RootElement.GetProperty("runId").GetString();
            using var run = JsonDocument.Parse(await _client.GetStringAsync(new Uri($"/api/runs/{runId}", UriKind.Relative)));

            // Assert
            Assert.AreEqual(HttpStatusCode.Accepted, started.StatusCode);
            Assert.AreEqual(projectId, run.RootElement.GetProperty("projectId").GetString());
            Assert.AreEqual(name, run.RootElement.GetProperty("projectName").GetString());
            Assert.AreEqual(dir, run.RootElement.GetProperty("workingDir").GetString());
        }

        [TestMethod]
        public async Task PostRun_ForProjectWithAConflictingWorkingDir_Returns400Prj001()
        {
            // Arrange
            var projectId = await CreateProjectAsync(UniqueName(), NewProjectDir());

            // Act
            using var response = await PostJsonAsync("/api/runs", new { goal = "g", projectId, workingDir = NewProjectDir() });

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.AreEqual("ERRPRJ001", await ErrorCodeAsync(response));
        }

        [TestMethod]
        [DataRow("")]
        [DataRow("   ")]
        public async Task PostRun_ForProjectWithAnEmptyWorkingDir_TreatsItAsAbsentAndReturns202(string workingDir)
        {
            // Arrange
            var projectId = await CreateProjectAsync(UniqueName(), NewProjectDir());

            // Act
            using var response = await PostJsonAsync("/api/runs", new { goal = "g", projectId, workingDir });

            // Assert
            Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        [TestMethod]
        public async Task PostRun_ForUnknownProject_Returns400Prj404()
        {
            // Act
            using var response = await PostJsonAsync("/api/runs", new { goal = "g", projectId = UnknownId });

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.AreEqual("ERRPRJ404", await ErrorCodeAsync(response));
        }

        [TestMethod]
        public async Task GetRuns_ProjectAndActiveFilter_ReturnsOnlyThatProjectsActiveRuns()
        {
            // Arrange
            var projectId = await CreateProjectAsync(UniqueName(), NewProjectDir());
            var index = _factory.Services.GetRequiredService<IRunIndex>();
            var active = index.Register("active", "wd", projectId: projectId).RunId;
            var finished = index.Register("finished", "wd", projectId: projectId).RunId;
            index.Fail(finished, "boom", RunStopReason.Error);
            var otherActive = index.Register("other", "wd").RunId;

            // Act
            using var response = await _client.GetAsync(new Uri($"/api/runs?projectId={projectId}&status=active", UriKind.Relative));
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var unknown = await _client.GetStringAsync(new Uri($"/api/runs?projectId={UnknownId}", UriKind.Relative));

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var ids = body.RootElement.EnumerateArray().Select(r => r.GetProperty("runId").GetString()).ToList();
            CollectionAssert.AreEqual(new[] { active }, ids);
            CollectionAssert.DoesNotContain(ids, otherActive);
            Assert.AreEqual("[]", unknown, "an unknown projectId is an empty list, not an error");
        }

        [TestMethod]
        public async Task GetRuns_UnknownStatusFilter_Returns400()
        {
            // Act
            using var response = await _client.GetAsync(new Uri("/api/runs?status=finished", UriKind.Relative));

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.AreEqual("ERRRUN006", await ErrorCodeAsync(response));
        }

        [TestMethod]
        public async Task Helpers_CreateListStartFilterAndArchive_RoundTrip()
        {
            // Arrange
            var projects = new ProjectHelper(_client);
            var runs = new RunHelper(_client);
            var name = UniqueName();

            // Act
            var created = await projects.CreateProjectAsync(new ProjectRequestDto
            {
                Name = name,
                WorkingDir = NewProjectDir(),
                DefaultRunMode = RunMode.APrime,
            });
            var fetched = await projects.GetProjectAsync(created.ProjectId);
            var started = await runs.StartRunAsync(new RunRequestDto { Goal = "g", ProjectId = created.ProjectId });
            var activeForProject = await runs.GetRunsAsync(created.ProjectId, activeOnly: true);
            var listed = await projects.GetProjectsAsync();

            // Assert
            Assert.AreEqual(name, fetched.Name);
            Assert.AreEqual(RunMode.APrime, fetched.DefaultRunMode);
            Assert.AreEqual(started.RunId, activeForProject.Single().RunId);
            Assert.AreEqual(RunMode.APrime, activeForProject.Single().Mode, "the run took the project's default mode");
            Assert.AreEqual(1, listed.Single(p => p.ProjectId == created.ProjectId).ActiveTaskCount);
            await Assert.ThrowsExactlyAsync<HttpRequestException>(() => projects.ArchiveProjectAsync(created.ProjectId));
        }

        private static string UniqueName() => $"project-{Guid.NewGuid():N}";

        private string NewProjectDir() => DotNetFolders.Seed(Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName);

        private async Task<string> CreateProjectAsync(string name, string workingDir)
        {
            using var response = await PostJsonAsync("/api/projects", new { name, workingDir });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return body.RootElement.GetProperty("projectId").GetString();
        }

        private Task<HttpResponseMessage> PostJsonAsync(string path, object payload)
            => SendJsonAsync(HttpMethod.Post, path, payload);

        private async Task<HttpResponseMessage> SendJsonAsync(HttpMethod method, string path, object payload)
        {
            using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative))
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            };
            return await _client.SendAsync(request);
        }

        private static string HintOf(JsonElement project)
            => project.TryGetProperty("defaultRiskHint", out var hint) && hint.ValueKind != JsonValueKind.Null ? hint.GetString() : null;

        private static async Task<string> ErrorCodeAsync(HttpResponseMessage response)
        {
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return body.RootElement.GetProperty("code").GetString();
        }
    }
}
