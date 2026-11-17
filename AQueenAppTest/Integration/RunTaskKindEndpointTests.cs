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
            WithTestProject(_root);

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
            var error = await response.Content.ReadFromJsonAsync<ResultError>();
            Assert.AreEqual(RunErrorCodes.UnknownTaskKind, error.Code);
            Assert.AreEqual("kind must be \"fix-bug\", \"add-feature\" or \"clean-up-code\".", error.Message);
        }

        // AB#913: with the flag off the refusal reads exactly as it did before "clean-up-code" existed.
        [TestMethod]
        public async Task PostRun_UnknownKindWithTheFlagOff_KeepsTheOldText()
        {
            // Arrange
            Start(featureTasksEnabled: false);

            // Act
            using var response = await _client.PostAsJsonAsync(new Uri("/api/runs", UriKind.Relative), Request("build an app", "new-app"));

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<ResultError>();
            Assert.AreEqual(RunErrorCodes.UnknownTaskKind, error.Code);
            Assert.AreEqual("kind must be \"fix-bug\" or \"add-feature\".", error.Message);
        }

        // ADR-0025 D2 (AB#913): "Clean up code" round-trips with its wire name while the flag is on.
        [TestMethod]
        public async Task PostRun_CleanUpCode_RoundTripsToGet()
        {
            // Arrange
            Start(featureTasksEnabled: true);
            WithTestProject(_root);

            // Act
            var started = await _runs.StartRunAsync(Request("refactor the invoice code", TaskKindNames.Refactor));
            var json = await _client.GetStringAsync(new Uri($"/api/runs/{started.RunId}", UriKind.Relative));

            // Assert
            Assert.AreEqual(TaskKind.Refactor, (await _runs.GetRunAsync(started.RunId)).Kind);
            StringAssert.Contains(json, "\"kind\":\"clean-up-code\"");
        }

        [TestMethod]
        public async Task PostRun_CleanUpCodeWithTheFlagOff_Returns400WithAPlainMessage()
        {
            // Arrange
            Start(featureTasksEnabled: false);
            WithTestProject(_root);

            // Act
            using var response = await _client.PostAsJsonAsync(new Uri("/api/runs", UriKind.Relative), Request("refactor the invoice code", TaskKindNames.Refactor));

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<ResultError>();
            Assert.AreEqual(RunErrorCodes.FeatureTasksOff, error.Code);
            Assert.AreEqual("Cleaning up code is turned off on this server. Start the task as \"fix-bug\" instead.", error.Message);
            Assert.AreEqual(0, RunsIn(_root));
        }

        [TestMethod]
        public async Task PostRun_FollowUpOfACleanUpWithoutKind_IsACleanUp()
        {
            // Arrange
            Start(featureTasksEnabled: true);
            WithTestProject(_root);
            var parent = await _runs.StartRunAsync(Request("refactor the invoice code", TaskKindNames.Refactor));
            var follow = Request("now split the tax code too", kind: null);
            follow.FollowsRunId = parent.RunId;

            // Act
            var started = await _runs.StartRunAsync(follow);

            // Assert
            Assert.AreEqual(TaskKind.Refactor, (await _runs.GetRunAsync(started.RunId)).Kind);
        }

        // ADR-0025 D4 (AB#913): with the flag on, a folder of nothing but .git is empty, and a new app is not yet.
        [TestMethod]
        public async Task PostRun_FlagOn_InAFolderWithOnlyGit_Returns400_NotYet()
        {
            // Arrange
            Start(featureTasksEnabled: true);
            Directory.CreateDirectory(Path.Combine(_root, ".git"));

            // Act
            using var response = await _client.PostAsJsonAsync(new Uri("/api/runs", UriKind.Relative), Request("build a csv to json app", TaskKindNames.AddFeature));

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<ResultError>();
            Assert.AreEqual(RunErrorCodes.NotDotNetProject, error.Code);
            Assert.AreEqual("This folder is empty. Starting a new app here isn't available yet; open a folder that already has a .NET project.", error.Message);
            Assert.AreEqual(0, RunsIn(_root));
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
            Assert.AreEqual("This folder has no test project, so a new feature can't be proven. Add a test project first.", error.Message);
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

        // AB#829: a bug fix is graded by "dotnet test exits 0" with at least one test run, so a .NET
        // folder without a test project could never pass: refused before anything is registered.
        [TestMethod]
        [DataRow(TaskKindNames.FixBug, true)]
        [DataRow(null, true)]
        [DataRow(TaskKindNames.FixBug, false)]
        public async Task PostRun_FixBugInAFolderWithoutATestProject_Returns400_AndRegistersNothing(string kind, bool featureTasksEnabled)
        {
            // Arrange
            Start(featureTasksEnabled);
            Write(_root, "App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");

            // Act
            using var response = await _client.PostAsJsonAsync(new Uri("/api/runs", UriKind.Relative), Request("fix the rounding", kind));

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<ResultError>();
            Assert.AreEqual(RunErrorCodes.NoTestProject, error.Code);
            Assert.AreEqual("This folder has no test project, so a fix can't be checked: AQueen checks a fix by running the folder's tests with dotnet test. Add a test project first.", error.Message);
            Assert.AreEqual(0, RunsIn(_root));
        }

        [TestMethod]
        [DataRow(TaskKindNames.FixBug)]
        [DataRow(null)]
        public async Task PostRun_FixBugInADotNetFolderWithATestProject_IsAccepted(string kind)
        {
            // Arrange
            Start(featureTasksEnabled: false);
            Write(_root, "App.sln", string.Empty);
            Write(_root, "src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            WithTestProject(_root);

            // Act
            var started = await _runs.StartRunAsync(Request("fix the rounding", kind));

            // Assert
            Assert.AreEqual(TaskKind.FixBug, (await _runs.GetRunAsync(started.RunId)).Kind);
        }

        // The tests/ folder only matters for new test files: a bug fix runs the root test project as it is.
        [TestMethod]
        public async Task PostRun_FixBugWithARootTestProjectWithoutATestsFolder_IsAccepted()
        {
            // Arrange
            Start(featureTasksEnabled: true);
            Write(_root, "App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup></Project>");
            Write(_root, "CalcTests.cs", "class CalcTests { }");

            // Act
            var started = await _runs.StartRunAsync(Request("fix the rounding", TaskKindNames.FixBug));

            // Assert
            Assert.AreEqual(TaskKind.FixBug, (await _runs.GetRunAsync(started.RunId)).Kind);
        }

        // AB#829 (AB#814): the runtime builds and tests .NET only; another kind of project is refused
        // at once, naming what was found, instead of failing after its budget is spent.
        [TestMethod]
        [DataRow("pyproject.toml", "Python", DisplayName = "pyproject.toml")]
        [DataRow("requirements.txt", "Python", DisplayName = "requirements.txt")]
        [DataRow("package.json", "JavaScript", DisplayName = "package.json")]
        public async Task PostRun_FixBugInAnotherKindOfProject_Returns400_NamingWhatItFound(string marker, string language)
        {
            // Arrange
            Start(featureTasksEnabled: false);
            Write(_root, marker, string.Empty);
            Write(_root, "app/main.py", "print('hi')");

            // Act
            using var response = await _client.PostAsJsonAsync(new Uri("/api/runs", UriKind.Relative), Request("fix the rounding", kind: null));

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<ResultError>();
            Assert.AreEqual(RunErrorCodes.NotDotNetProject, error.Code);
            Assert.AreEqual(
                $"This folder looks like a {language} project (it has {marker}). AQueen works only on .NET projects for now: it needs a .sln, .slnx or .csproj file to build and test a change.",
                error.Message);
            Assert.AreEqual(0, RunsIn(_root));
        }

        [TestMethod]
        public async Task PostRun_FixBugInAnEmptyFolder_Returns400_SayingItIsEmpty()
        {
            // Arrange
            Start(featureTasksEnabled: false);

            // Act
            using var response = await _client.PostAsJsonAsync(new Uri("/api/runs", UriKind.Relative), Request("fix the rounding", TaskKindNames.FixBug));

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<ResultError>();
            Assert.AreEqual(RunErrorCodes.NotDotNetProject, error.Code);
            Assert.AreEqual(
                "This folder is empty. AQueen works only on .NET projects for now: it needs a .sln, .slnx or .csproj file to build and test a change.",
                error.Message);
            Assert.AreEqual(0, RunsIn(_root));
        }

        // A project file only in build output or a tool folder is not the folder's own project.
        [TestMethod]
        [DataRow("README.md", DisplayName = "no project files")]
        [DataRow("bin/Debug/App.csproj", DisplayName = "only under bin")]
        [DataRow("node_modules/pkg/App.csproj", DisplayName = "only under node_modules")]
        [DataRow(".git/App.sln", DisplayName = "only under .git")]
        public async Task PostRun_FixBugInAFolderWithoutItsOwnProjectFile_Returns400(string onlyFile)
        {
            // Arrange
            Start(featureTasksEnabled: false);
            Write(_root, onlyFile, string.Empty);

            // Act
            using var response = await _client.PostAsJsonAsync(new Uri("/api/runs", UriKind.Relative), Request("fix the rounding", TaskKindNames.FixBug));

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<ResultError>();
            Assert.AreEqual(RunErrorCodes.NotDotNetProject, error.Code);
            Assert.AreEqual(
                "This folder has no .sln, .slnx or .csproj file. AQueen works only on .NET projects for now: it needs one to build and test a change.",
                error.Message);
        }

        // A Baseline (a_prime) run has no success-criteria gate, so neither refusal applies to it.
        [TestMethod]
        [DataRow("App.csproj", DisplayName = ".NET without a test project")]
        [DataRow("pyproject.toml", DisplayName = "Python")]
        public async Task PostRun_BaselineRun_IsAcceptedWhereAGovernedRunIsRefused(string onlyFile)
        {
            // Arrange
            Start(featureTasksEnabled: false);
            Write(_root, onlyFile, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            var request = Request("fix the rounding", TaskKindNames.FixBug);
            request.RunMode = RunMode.APrime;

            // Act
            var started = await _runs.StartRunAsync(request);

            // Assert
            Assert.AreEqual(RunMode.APrime, (await _runs.GetRunAsync(started.RunId)).Mode);
        }

        // The mode the check sees is the one the run registers with: the project's default.
        [TestMethod]
        public async Task PostRun_ForAProjectWhoseDefaultIsBaseline_InAPythonFolder_IsAccepted()
        {
            // Arrange
            Start(featureTasksEnabled: false);
            Write(_root, "pyproject.toml", string.Empty);
            var project = await new ProjectHelper(_client).CreateProjectAsync(
                new ProjectRequestDto { Name = $"py-{Guid.NewGuid():N}", WorkingDir = _root, DefaultRunMode = RunMode.APrime });

            // Act
            var started = await _runs.StartRunAsync(new RunRequestDto { Goal = "fix the rounding", ProjectId = project.ProjectId });

            // Assert
            Assert.AreEqual(RunMode.APrime, (await _runs.GetRunAsync(started.RunId)).Mode);
        }

        // As before this check, a bug fix in a folder whose layout cannot be read starts; only a
        // feature, which needs a test root, is refused there.
        [TestMethod]
        public async Task PostRun_FixBugWhenTheLayoutCannotBeRead_IsAccepted()
        {
            // Arrange
            Start(featureTasksEnabled: true);
            WithTestProject(_root);
            Write(_root, "src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            using var locked = new FileStream(Path.Combine(_root, "src", "App", "App.csproj"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            // Act
            var started = await _runs.StartRunAsync(Request("fix the rounding", TaskKindNames.FixBug));

            // Assert
            Assert.AreEqual(TaskKind.FixBug, (await _runs.GetRunAsync(started.RunId)).Kind);
        }

        // An "Add a feature" start in such a folder gets the same plain reason, not "no test project".
        [TestMethod]
        public async Task PostRun_AddFeatureInAPythonFolder_Returns400_NotADotNetProject()
        {
            // Arrange
            Start(featureTasksEnabled: true);
            Write(_root, "pyproject.toml", string.Empty);

            // Act
            using var response = await _client.PostAsJsonAsync(new Uri("/api/runs", UriKind.Relative), Request("add a discount code", TaskKindNames.AddFeature));

            // Assert
            Assert.AreEqual(RunErrorCodes.NotDotNetProject, (await response.Content.ReadFromJsonAsync<ResultError>()).Code);
            Assert.AreEqual(0, RunsIn(_root));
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
