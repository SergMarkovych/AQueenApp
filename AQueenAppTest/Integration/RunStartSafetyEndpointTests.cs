using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using AQueen.App.BackgroundTasks;
using AQueen.App.Data;
using AQueen.App.Data.Runs;
using AQueen.Dto;
using AQueen.Helper;
using AQueen.Types;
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
    // AB#857: starting a task safely, through the real HTTP stack, the production DI graph
    // and the migrated SQLite schema (the unique Idempotency-Key index is the guard under
    // concurrency): repeated and concurrent starts with one key, a key reused for another
    // request, the lookup by key, follow-up lineage, the limits shown before Start and the
    // project folder's uncommitted-changes check. The executor is removed, so started runs
    // stay Pending and never reach a model.
    [TestClass]
    public class RunStartSafetyEndpointTests
    {
        private string _dbPath;
        private string _root;
        private WebApplicationFactory<AQueenApp.Program> _factory;
        private HttpClient _client;
        private RunHelper _runs;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-startsafety-{Guid.NewGuid():N}.db");
            _root = DotNetFolders.Seed(Directory.CreateTempSubdirectory("aqueen-startsafety-root-").FullName);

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
                        services.PostConfigure<ContractBudgetOptions>(o =>
                        {
                            o.CostBudgetUsd = 5m;
                            o.TimeoutMinutes = 15;
                        });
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

            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task PostRun_SameKeyTwice_StartsOneRun()
        {
            // Arrange
            var key = NewKey();

            // Act
            var first = await _runs.StartRunAsync(Request("add tax"), key);
            var second = await _runs.StartRunAsync(Request("add tax"), key);

            // Assert
            Assert.AreEqual(first.RunId, second.RunId);
            Assert.IsFalse(first.Replayed);
            Assert.IsTrue(second.Replayed);
            Assert.AreEqual(1, RowsWithKey(key));
        }

        [TestMethod]
        public async Task PostRun_KeyReusedForAnotherGoal_Returns409()
        {
            // Arrange
            var key = NewKey();
            await _runs.StartRunAsync(Request("add tax"), key);

            // Act
            using var response = await PostAsync(Request("remove tax"), key);

            // Assert
            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
            StringAssert.Contains(await response.Content.ReadAsStringAsync(), "ERRRUN009");
            Assert.AreEqual(1, RunsInThisTestsFolder());
        }

        [TestMethod]
        public async Task PostRun_ConcurrentRequestsWithOneKey_StartOneRun()
        {
            // Arrange
            var key = NewKey();

            // Act
            var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => PostAsync(Request("add tax"), key)));

            // Assert
            try
            {
                Assert.IsTrue(responses.All(r => r.StatusCode == HttpStatusCode.Accepted),
                    string.Join(", ", responses.Select(r => (int)r.StatusCode)));
                var ids = await Task.WhenAll(responses.Select(r => r.Content.ReadFromJsonAsync<AQueen.Messages.RunAcceptedMessage>()));
                Assert.AreEqual(1, ids.Select(a => a.RunId).Distinct().Count(), "every request must get the same run");
                Assert.AreEqual(1, RowsWithKey(key));
                Assert.AreEqual(1, RunsInThisTestsFolder());
            }
            finally
            {
                foreach (var response in responses)
                {
                    response.Dispose();
                }
            }
        }

        [TestMethod]
        public async Task GetRunByKey_FindsTheStartedRun_AndNullForAnUnusedKey()
        {
            // Arrange
            var key = NewKey();
            var started = await _runs.StartRunAsync(Request("add tax"), key);

            // Act
            var found = await _runs.GetRunByIdempotencyKeyAsync(key);
            var unused = await _runs.GetRunByIdempotencyKeyAsync(NewKey());

            // Assert
            Assert.AreEqual(started.RunId, found.RunId);
            Assert.IsNull(unused);
        }

        [TestMethod]
        public async Task PostRun_FollowsRunId_IsStoredAndReturned()
        {
            // Arrange
            var parent = await _runs.StartRunAsync(Request("add tax"));
            var request = Request("also round to cents");
            request.FollowsRunId = parent.RunId;

            // Act
            var child = await _runs.StartRunAsync(request);
            var read = await _runs.GetRunAsync(child.RunId);
            using var unknown = await PostAsync(new RunRequestDto { Goal = "g", WorkingDir = _root, FollowsRunId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1" }, key: null);

            // Assert
            Assert.AreEqual(parent.RunId, read.FollowsRunId);
            Assert.AreEqual(parent.RunId, _factory.Services.GetRequiredService<IRunIndex>().Get(child.RunId).FollowsRunId);
            Assert.AreEqual(HttpStatusCode.BadRequest, unknown.StatusCode);
        }

        [TestMethod]
        public async Task GetLimits_ServesTheConfiguredBudgetsAndStepLimit()
        {
            // Act
            var limits = await new SystemHelper(_client).GetLimitsAsync();

            // Assert
            Assert.AreEqual(new Money("USD", "5.00"), limits.CostBudget);
            Assert.AreEqual(TimeSpan.FromMinutes(15), limits.Timeout.Value);
            var governed = limits.Modes.Single(m => m.Mode == RunMode.Governed);
            Assert.AreEqual(30, governed.MaxSteps);
            // The run history this host sees may not be this test's own (AB#853: an empty
            // ConnectionStrings:Default in appsettings.Development.json can override UseSetting
            // and point the host at a shared aqueen.db), so only the contract between the
            // typical cost and its sample is checked here (the median and the threshold are
            // SystemFacadeLimitsTests').
            Assert.AreEqual(governed.TypicalCost is null, governed.TypicalCostSampleSize == 0);
            Assert.IsTrue(governed.TypicalCost is null || governed.TypicalCostSampleSize >= 5);
        }

        [TestMethod]
        public async Task GetWorkingTree_ReportsUncommittedChangesInTheProjectFolder()
        {
            // Arrange
            var folder = Path.Combine(_root, "repo");
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, "a.txt"), "a\n");
            if (!Git(folder, "init", "-q") || !Git(folder, "add", "-A") || !Git(folder, "commit", "-q", "-m", "first"))
            {
                Assert.Inconclusive("git is not usable here.");
            }

            var projects = new ProjectHelper(_client);
            var project = await projects.CreateProjectAsync(new ProjectRequestDto { Name = $"dirty-{Guid.NewGuid():N}", WorkingDir = folder });

            // Act
            var clean = await projects.GetWorkingTreeAsync(project.ProjectId);
            await File.WriteAllTextAsync(Path.Combine(folder, "a.txt"), "changed\n");
            var dirty = await projects.GetWorkingTreeAsync(project.ProjectId);
            using var unknown = await _client.GetAsync(new Uri("/api/projects/01HV0M5W2K7Z3PXY7ZB9C0NTR1/working-tree", UriKind.Relative));

            // Assert
            Assert.IsFalse(clean.HasUncommittedChanges);
            Assert.IsTrue(dirty.HasUncommittedChanges);
            Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
        }

        private RunRequestDto Request(string goal) => new() { Goal = goal, WorkingDir = _root };

        private static string NewKey() => $"test-{Guid.NewGuid():N}";

        private Task<HttpResponseMessage> PostAsync(RunRequestDto request, string key)
        {
            var message = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/runs", UriKind.Relative))
            {
                Content = JsonContent.Create(request),
            };
            if (key is not null)
            {
                message.Headers.Add("Idempotency-Key", key);
            }

            return _client.SendAsync(message);
        }

        // The host's database may not be this test's alone (AB#853); this test's runs are the
        // ones in _root.
        private int RunsInThisTestsFolder()
            => _factory.Services.GetRequiredService<IRunIndex>().GetAll().Count(r => string.Equals(r.WorkingDir, _root, StringComparison.Ordinal));

        private int RowsWithKey(string key)
        {
            using var context = _factory.Services.GetRequiredService<IDbContextFactory<AQueenContext>>().CreateDbContext();
            return context.Runs.Count(r => r.IdempotencyKey == key);
        }

        private static bool Git(string dir, params string[] args)
        {
            var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in (string[])["-c", "user.email=test@example.invalid", "-c", "user.name=test", "-c", "commit.gpgsign=false", .. args])
            {
                psi.ArgumentList.Add(arg);
            }

            try
            {
                using var process = Process.Start(psi);
                process.StandardOutput.ReadToEnd();
                process.StandardError.ReadToEnd();
                process.WaitForExit();
                return process.ExitCode == 0;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return false;
            }
        }
    }
}
