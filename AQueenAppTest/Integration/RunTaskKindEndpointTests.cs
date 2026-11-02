using System.Net;
using System.Net.Http.Json;
using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.App.Data;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Deliberation;
using AQueen.Dto;
using AQueen.Helper;
using AQueen.Messages;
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
    // ADR-0025: the task kind through the real HTTP stack, the production DI graph and the migrated
    // SQLite schema: it round-trips start -> GET, an unknown kind and add-feature with the flag off
    // are refused (400), a follow-up takes its parent's kind, and the limits say whether the New
    // task dialog may offer "Add a feature". The executor is removed, so runs stay Pending.
    [TestClass]
    public class RunTaskKindEndpointTests
    {
        private string _dbPath;
        private string _root;
        private WebApplicationFactory<AQueenApp.Program> _factory;
        private HttpClient _client;
        private RunHelper _runs;

        [TestCleanup]
        public void Cleanup()
        {
            _client?.Dispose();
            _factory?.Dispose();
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
                // Best-effort cleanup.
            }

            try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task PostRun_AddFeature_RoundTripsToGet()
        {
            // Arrange
            Start(featureTasksEnabled: true);
            WithTestProject(_root);
            var request = Request("add a discount code", TaskKindNames.AddFeature);

            // Act
            var started = await _runs.StartRunAsync(request);
            var read = await _runs.GetRunAsync(started.RunId);
            var json = await _client.GetStringAsync(new Uri($"/api/runs/{started.RunId}", UriKind.Relative));

            // Assert
            Assert.AreEqual(TaskKind.AddFeature, read.Kind);
            StringAssert.Contains(json, "\"kind\":\"add-feature\"");
        }

        [TestMethod]
        [DataRow(true, DisplayName = "flag on")]
        [DataRow(false, DisplayName = "flag off")]
        public async Task PostRun_WithoutKind_IsFixBug(bool featureTasksEnabled)
        {
            // Arrange
            Start(featureTasksEnabled);

            // Act
            var started = await _runs.StartRunAsync(Request("fix the rounding", kind: null));
            var json = await _client.GetStringAsync(new Uri($"/api/runs/{started.RunId}", UriKind.Relative));

            // Assert
            Assert.AreEqual(TaskKind.FixBug, (await _runs.GetRunAsync(started.RunId)).Kind);
            StringAssert.Contains(json, "\"kind\":\"fix-bug\"");
        }

        [TestMethod]
        [DataRow("new-app")]
        [DataRow("Add-Feature")]
        [DataRow("a-kind-name-much-longer-than-any-real-one")]
        public async Task PostRun_UnknownKind_Returns400WithItsCode(string kind)
        {
            // Arrange
            Start(featureTasksEnabled: true);

            // Act
            using var response = await _client.PostAsJsonAsync(new Uri("/api/runs", UriKind.Relative), Request("build an app", kind));

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.AreEqual(RunErrorCodes.UnknownTaskKind, (await response.Content.ReadFromJsonAsync<ResultError>()).Code);
        }

        [TestMethod]
        public async Task PostRun_AddFeatureWithTheFlagOff_Returns400WithAPlainMessage()
        {
            // Arrange
            Start(featureTasksEnabled: false);

            // Act
            using var response = await _client.PostAsJsonAsync(new Uri("/api/runs", UriKind.Relative), Request("add a discount code", TaskKindNames.AddFeature));

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<ResultError>();
            Assert.AreEqual(RunErrorCodes.FeatureTasksOff, error.Code);
            StringAssert.Contains(error.Message, "Adding a feature is turned off");
        }

        [TestMethod]
        public async Task PostRun_FollowUpWithoutKind_InheritsTheParentsKind_UnlessGiven()
        {
            // Arrange
            Start(featureTasksEnabled: true);
            WithTestProject(_root);
            var parent = await _runs.StartRunAsync(Request("add a discount code", TaskKindNames.AddFeature));
            var inherit = Request("also cap the discount at 50%", kind: null);
            inherit.FollowsRunId = parent.RunId;
            var overridden = Request("the cap rounds wrong", TaskKindNames.FixBug);
            overridden.FollowsRunId = parent.RunId;

            // Act
            var inherited = await _runs.StartRunAsync(inherit);
            var given = await _runs.StartRunAsync(overridden);

            // Assert
            Assert.AreEqual(TaskKind.AddFeature, (await _runs.GetRunAsync(inherited.RunId)).Kind);
            Assert.AreEqual(TaskKind.FixBug, (await _runs.GetRunAsync(given.RunId)).Kind);
        }

        [TestMethod]
        public async Task PostRun_SameKeyWithAnotherKind_Returns409()
        {
            // Arrange
            Start(featureTasksEnabled: true);
            WithTestProject(_root);
            var key = $"test-{Guid.NewGuid():N}";
            await _runs.StartRunAsync(Request("add a discount code", TaskKindNames.AddFeature), key);
            using var repeat = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/runs", UriKind.Relative))
            {
                Content = JsonContent.Create(Request("add a discount code", TaskKindNames.FixBug)),
            };
            repeat.Headers.Add("Idempotency-Key", key);

            // Act
            using var response = await _client.SendAsync(repeat);

            // Assert
            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        }

        // AB#884 (ADR-0025 D2): with no test project a new feature can never be proven, so the
        // start is refused in plain words and nothing is registered or spent.
        [TestMethod]
        public async Task PostRun_AddFeatureInAFolderWithoutATestProject_Returns400_AndRegistersNothing()
        {
            // Arrange
            Start(featureTasksEnabled: true);
            Write(_root, "src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");

            // Act
            using var response = await _client.PostAsJsonAsync(new Uri("/api/runs", UriKind.Relative), Request("add a discount code", TaskKindNames.AddFeature));

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<ResultError>();
            Assert.AreEqual(RunErrorCodes.NoTestProject, error.Code);
            Assert.AreEqual("This folder has no test project, so a new feature can't be proven. Add a test project, or choose Fix a bug.", error.Message);
            Assert.AreEqual(0, RunsIn(_root));
        }

        // A root project that references a test framework but has no tests/ folder gives no test
        // root: the refusal says what is missing there rather than "no test project".
        [TestMethod]
        public async Task PostRun_AddFeatureWithARootTestProjectWithoutATestsFolder_Returns400_SayingWhatIsMissing()
        {
            // Arrange
            Start(featureTasksEnabled: true);
            Write(_root, "App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup></Project>");
            Write(_root, "CalcTests.cs", "class CalcTests { }");

            // Act
            using var response = await _client.PostAsJsonAsync(new Uri("/api/runs", UriKind.Relative), Request("add a discount code", TaskKindNames.AddFeature));

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<ResultError>();
            Assert.AreEqual(RunErrorCodes.NoTestProject, error.Code);
            Assert.AreEqual(
                "This folder's test project has no tests/ folder for new test files, so a new feature can't be proven. Add a tests/ folder or a separate test project, or choose Fix a bug.",
                error.Message);
            Assert.AreEqual(0, RunsIn(_root));
        }

        [TestMethod]
        public async Task PostRun_AddFeatureInAFolderWithATestProject_IsAccepted()
        {
            // Arrange
            Start(featureTasksEnabled: true);
            Write(_root, "src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write(_root, "src/Specs/Specs.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup></Project>");

            // Act
            var started = await _runs.StartRunAsync(Request("add a discount code", TaskKindNames.AddFeature));

            // Assert
            Assert.AreEqual(TaskKind.AddFeature, (await _runs.GetRunAsync(started.RunId)).Kind);
        }

        // A project file that cannot be read leaves it unknown whether the folder has tests: refused.
        [TestMethod]
        public async Task PostRun_AddFeatureWhenTheLayoutCannotBeRead_Returns400()
        {
            // Arrange
            Start(featureTasksEnabled: true);
            WithTestProject(_root);
            Write(_root, "src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            using var locked = new FileStream(Path.Combine(_root, "src", "App", "App.csproj"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            // Act
            using var response = await _client.PostAsJsonAsync(new Uri("/api/runs", UriKind.Relative), Request("add a discount code", TaskKindNames.AddFeature));

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<ResultError>();
            Assert.AreEqual(RunErrorCodes.NoTestProject, error.Code);
            StringAssert.StartsWith(error.Message, "could not find a test project: ");
            Assert.AreEqual(0, RunsIn(_root));
        }

        [TestMethod]
        public async Task PostRun_FollowUpInheritingAddFeature_IntoAFolderWithoutTests_Returns400()
        {
            // Arrange
            Start(featureTasksEnabled: true);
            var withTests = Path.Combine(_root, "with-tests");
            var withoutTests = Path.Combine(_root, "without-tests");
            WithTestProject(withTests);
            Write(withoutTests, "App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            var parent = await _runs.StartRunAsync(new RunRequestDto { Goal = "add a discount code", WorkingDir = withTests, Kind = TaskKindNames.AddFeature });
            var followUp = new RunRequestDto { Goal = "also cap the discount", WorkingDir = withoutTests, FollowsRunId = parent.RunId };

            // Act
            using var response = await _client.PostAsJsonAsync(new Uri("/api/runs", UriKind.Relative), followUp);

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.AreEqual(RunErrorCodes.NoTestProject, (await response.Content.ReadFromJsonAsync<ResultError>()).Code);
            Assert.AreEqual(0, RunsIn(withoutTests));
        }

        // Fixing a bug needs no new tests: a folder without a test project starts as before.
        [TestMethod]
        [DataRow(TaskKindNames.FixBug)]
        [DataRow(null)]
        public async Task PostRun_FixBugInAFolderWithoutATestProject_IsAccepted(string kind)
        {
            // Arrange
            Start(featureTasksEnabled: true);
            Write(_root, "App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");

            // Act
            var started = await _runs.StartRunAsync(Request("fix the rounding", kind));

            // Assert
            Assert.AreEqual(TaskKind.FixBug, (await _runs.GetRunAsync(started.RunId)).Kind);
        }

        // With the flag off, "add-feature" is still refused as turned off, before any folder probe.
        [TestMethod]
        public async Task PostRun_AddFeatureWithTheFlagOff_InAFolderWithoutTests_IsStillFeatureTasksOff()
        {
            // Arrange
            Start(featureTasksEnabled: false);
            Write(_root, "App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");

            // Act
            using var response = await _client.PostAsJsonAsync(new Uri("/api/runs", UriKind.Relative), Request("add a discount code", TaskKindNames.AddFeature));

            // Assert
            Assert.AreEqual(RunErrorCodes.FeatureTasksOff, (await response.Content.ReadFromJsonAsync<ResultError>()).Code);
        }

        // AB#862: without the token the start is refused before the folder is looked at.
        [TestMethod]
        public async Task PostRun_AddFeatureInAFolderWithoutTests_WithoutToken_Returns401()
        {
            // Arrange
            Start(featureTasksEnabled: true);
            using var anonymous = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

            // Act
            using var response = await anonymous.PostAsJsonAsync(new Uri("/api/runs", UriKind.Relative), Request("add a discount code", TaskKindNames.AddFeature));

            // Assert
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.AreEqual(0, RunsIn(_root));
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task GetLimits_SaysWhetherFeatureTasksAreOn(bool featureTasksEnabled)
        {
            // Arrange
            Start(featureTasksEnabled);

            // Act
            var limits = await new SystemHelper(_client).GetLimitsAsync();

            // Assert
            Assert.AreEqual(featureTasksEnabled, limits.FeatureTasksEnabled);
        }

        private void Start(bool featureTasksEnabled)
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-taskkind-{Guid.NewGuid():N}.db");
            _root = Directory.CreateTempSubdirectory("aqueen-taskkind-root-").FullName;

            _factory = new WebApplicationFactory<AQueenApp.Program>()
                .WithWebHostBuilder(b =>
                {
                    b.UseSetting("ConnectionStrings:Default", $"Data Source={_dbPath}");
                    b.UseTestApiToken();
                    b.ConfigureTestServices(services =>
                    {
                        services.PostConfigure<FeatureTasksOptions>(o => o.Enabled = featureTasksEnabled);
                        if (featureTasksEnabled)
                        {
                            services.PostConfigure<ContractCompilerOptions>(o => o.Mode = ContractCompilerMode.Live);
                        }

                        // No run executes here, so the Live guard's ledger-key check is not under test.
                        foreach (var hosted in services
                            .Where(d => d.ServiceType == typeof(IHostedService)
                                && (d.ImplementationType == typeof(RunExecutionService) || d.ImplementationType == typeof(LiveCompilerStartupGuard)))
                            .ToList())
                        {
                            services.Remove(hosted);
                        }

                        services.PostConfigure<RunWorkspaceOptions>(o => o.AllowedWorkingRoots = [_root]);
                    });
                });

            var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<AQueenContext>>();
            using (var context = dbFactory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }).WithApiToken();
            _runs = new RunHelper(_client);
        }

        private RunRequestDto Request(string goal, string kind) => new() { Goal = goal, WorkingDir = _root, Kind = kind };

        private int RunsIn(string dir)
            => _factory.Services.GetRequiredService<IRunIndex>().GetAll().Count(r => string.Equals(r.WorkingDir, dir, StringComparison.Ordinal));

        // AB#884: an "Add a feature" start needs a discoverable test project in its folder.
        private static void WithTestProject(string dir)
            => Write(dir, "tests/App.Tests/App.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        private static void Write(string dir, string relativePath, string content)
        {
            var path = Path.Combine(dir, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, content);
        }
    }
}
