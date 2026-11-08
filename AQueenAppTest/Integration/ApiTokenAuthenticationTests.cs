using System.Net;
using System.Net.Http.Headers;
using AQueen.App.BackgroundTasks;
using AQueen.App.Data;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Configurations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Integration
{
    // AB#862: every API endpoint needs the host's bearer token (fallback policy); the
    // dashboard files and /health stay anonymous. Real HTTP stack and production DI graph,
    // with an in-memory host secret store holding a known token.
    [TestClass]
    public class ApiTokenAuthenticationTests
    {
        private const string UnknownRunId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1";

        private string _dbPath;
        private string _root;
        private WebApplicationFactory<AQueenApp.Program> _factory;
        private HttpClient _client;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-apitoken-{Guid.NewGuid():N}.db");
            _root = DotNetFolders.Seed(Directory.CreateTempSubdirectory("aqueen-apitoken-root-").FullName);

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

            _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        }

        [TestCleanup]
        public void Cleanup()
        {
            _client?.Dispose();
            _factory?.Dispose();
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { }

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

        public static IEnumerable<object[]> ProtectedEndpoints =>
        [
            ["POST", "/api/runs"],
            ["POST", $"/api/runs/{UnknownRunId}/answer"],
            ["POST", $"/api/runs/{UnknownRunId}/cancel"],
            ["POST", "/api/projects"],
            ["PUT", $"/api/projects/{UnknownRunId}"],
            ["DELETE", $"/api/projects/{UnknownRunId}"],
            ["GET", "/api/runs"],
            ["GET", $"/api/runs/{UnknownRunId}"],
            ["GET", "/api/projects"],
            ["GET", "/api/system/model"],
            // AB#857 (#231 / #238): safe task start lookup, limits, working tree, Ship stage.
            ["POST", $"/api/runs/{UnknownRunId}/keep"],
            ["POST", $"/api/runs/{UnknownRunId}/discard"],
            ["GET", $"/api/runs/{UnknownRunId}/ship"],
            ["GET", "/api/runs/by-key/0d2b1c9e-7a52-4c1f-9a0e-3f6f8f1f2a10"],
            ["GET", $"/api/projects/{UnknownRunId}/working-tree"],
            ["GET", "/api/system/limits"],
            // AB#875: a feature run's proof.
            ["GET", $"/api/runs/{UnknownRunId}/proof"],
            // AB#905: a refused compile's drafts (GET contract) and the undelivered question (GET run, above).
            ["GET", $"/api/runs/{UnknownRunId}/contract"],
        ];

        [TestMethod]
        [DynamicData(nameof(ProtectedEndpoints))]
        public async Task Endpoint_WithoutToken_Returns401(string method, string path)
        {
            // Arrange
            using var request = Request(method, path);

            // Act
            using var response = await _client.SendAsync(request);

            // Assert
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.AreEqual(ApiTokenContract.Scheme, response.Headers.WwwAuthenticate.Single().Scheme);
        }

        [TestMethod]
        [DynamicData(nameof(ProtectedEndpoints))]
        public async Task Endpoint_WithWrongToken_Returns401(string method, string path)
        {
            // Arrange — same length, last character changed.
            var wrong = ApiTokens.TestToken[..^1] + (ApiTokens.TestToken[^1] == 'x' ? 'y' : 'x');
            using var request = Request(method, path);
            request.Headers.Authorization = new AuthenticationHeaderValue(ApiTokenContract.Scheme, wrong);

            // Act
            using var response = await _client.SendAsync(request);

            // Assert
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [TestMethod]
        [DataRow("access_token")]
        [DataRow("token")]
        [DataRow("api_key")]
        public async Task PostEndpoint_WithTokenInQueryString_Returns401(string parameter)
        {
            foreach (var path in new[]
            {
                "/api/runs", $"/api/runs/{UnknownRunId}/answer", $"/api/runs/{UnknownRunId}/cancel", "/api/projects",
                $"/api/runs/{UnknownRunId}/keep", $"/api/runs/{UnknownRunId}/discard",
            })
            {
                // Arrange
                using var request = Request("POST", $"{path}?{parameter}={Uri.EscapeDataString(ApiTokens.TestToken)}");

                // Act
                using var response = await _client.SendAsync(request);

                // Assert
                Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode, path);
            }
        }

        [TestMethod]
        [DataRow("Basic")]
        [DataRow("Token")]
        public async Task Endpoint_TokenUnderAnotherScheme_Returns401(string scheme)
        {
            // Arrange
            using var request = Request("GET", "/api/runs");
            request.Headers.Authorization = new AuthenticationHeaderValue(scheme, ApiTokens.TestToken);

            // Act
            using var response = await _client.SendAsync(request);

            // Assert
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        // Same auth decision as GET: 401 without / with a wrong token; with the token HEAD is
        // past authentication (the API maps GET only, so routing answers 405, not 401).
        [TestMethod]
        [DataRow(null, true)]
        [DataRow("wrong", true)]
        [DataRow(ApiTokens.TestToken, false)]
        public async Task HeadApi_GetsTheSameAuthDecisionAsGet(string token, bool refused)
        {
            foreach (var method in new[] { "GET", "HEAD" })
            {
                // Arrange
                using var request = Request(method, "/api/runs");
                if (token is not null)
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue(ApiTokenContract.Scheme, token);
                }

                // Act
                using var response = await _client.SendAsync(request);

                // Assert
                Assert.AreEqual(refused, response.StatusCode == HttpStatusCode.Unauthorized, $"{method}: {response.StatusCode}");
            }
        }

        [TestMethod]
        public async Task HeadIndexPage_IsServedAnonymouslyLikeGet()
        {
            // Act
            using var head = await _client.SendAsync(Request("HEAD", "/index.html"));
            using var get = await _client.SendAsync(Request("GET", "/index.html"));

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, head.StatusCode);
            Assert.AreEqual(get.StatusCode, head.StatusCode);
            Assert.AreEqual("text/html", head.Content.Headers.ContentType?.MediaType);
            Assert.IsTrue(head.Headers.CacheControl?.NoStore == true);
            Assert.AreEqual(0, (await head.Content.ReadAsByteArrayAsync()).Length, "HEAD carries no body");
        }

        // The handler takes exactly one Authorization value; two, even both correct, are refused.
        [TestMethod]
        [DataRow(ApiTokens.TestToken, ApiTokens.TestToken)]
        [DataRow(ApiTokens.TestToken, "wrong")]
        [DataRow("wrong", ApiTokens.TestToken)]
        public async Task TwoAuthorizationHeaders_Return401(string first, string second)
        {
            // Arrange
            using var request = Request("GET", "/api/runs");
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("Authorization", [$"Bearer {first}", $"Bearer {second}"]));

            // Act
            using var response = await _client.SendAsync(request);

            // Assert
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        // Pinned: the scheme name is case-insensitive (RFC 9110 11.1), the token is not.
        [TestMethod]
        [DataRow("bearer")]
        [DataRow("BEARER")]
        [DataRow("Bearer")]
        public async Task SchemeName_IsCaseInsensitive(string scheme)
        {
            // Arrange
            using var request = Request("GET", "/api/runs");
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("Authorization", $"{scheme} {ApiTokens.TestToken}"));

            // Act
            using var response = await _client.SendAsync(request);

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }

        [TestMethod]
        public async Task TokenInAnotherCase_Returns401()
        {
            // Arrange
            using var request = Request("GET", "/api/runs");
            request.Headers.Authorization = new AuthenticationHeaderValue(ApiTokenContract.Scheme, ApiTokens.TestToken.ToUpperInvariant());

            // Act
            using var response = await _client.SendAsync(request);

            // Assert
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [TestMethod]
        [DataRow("Bearer ")]
        [DataRow("Bearer")]
        [DataRow("Bearer a")]
        [DataRow("Bearer " + ApiTokens.TestToken + "x")]
        [DataRow("Bearer " + ApiTokens.TestToken + ApiTokens.TestToken)]
        public async Task WrongLengthToken_Returns401(string header)
        {
            // Arrange
            using var request = Request("GET", "/api/runs");
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("Authorization", header));

            // Act
            using var response = await _client.SendAsync(request);

            // Assert — a refusal, not a 500 from the comparison.
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        // AB#857 safe start / Follow up: an Idempotency-Key start (with followsRunId) without the
        // token is refused before the key is looked at.
        [TestMethod]
        public async Task PostRun_IdempotentFollowUpStart_WithoutToken_Returns401()
        {
            // Arrange
            using var request = Request("POST", "/api/runs", $"{{\"goal\":\"g\",\"workingDir\":{Json(_root)},\"followsRunId\":\"{UnknownRunId}\"}}");
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());

            // Act
            using var response = await _client.SendAsync(request);

            // Assert
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        // ADR-0025: a start with a task kind (valid or not) without the token is refused before the
        // kind is looked at, so an unknown kind never gets its own 400 unauthenticated.
        [TestMethod]
        [DataRow("add-feature")]
        [DataRow("new-app")]
        public async Task PostRun_WithAKind_WithoutToken_Returns401(string kind)
        {
            // Arrange
            using var request = Request("POST", "/api/runs", $"{{\"goal\":\"g\",\"workingDir\":{Json(_root)},\"kind\":\"{kind}\"}}");

            // Act
            using var response = await _client.SendAsync(request);

            // Assert
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        // ADR-0025: with the token, the kind reaches the facade: an unknown kind is its 400.
        [TestMethod]
        public async Task PostRun_WithAnUnknownKind_WithToken_ReachesTheFacade()
        {
            // Arrange
            using var request = Request("POST", "/api/runs", $"{{\"goal\":\"g\",\"workingDir\":{Json(_root)},\"kind\":\"new-app\"}}");
            request.Headers.Authorization = Bearer();

            // Act
            using var response = await _client.SendAsync(request);

            // Assert
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            StringAssert.Contains(await response.Content.ReadAsStringAsync(), "ERRRUN026");
        }

        [TestMethod]
        [DataRow("keep")]
        [DataRow("discard")]
        public async Task PostShipAction_WithToken_ReachesTheController(string action)
        {
            // Arrange
            using var request = Request("POST", $"/api/runs/{UnknownRunId}/{action}", "{\"confirm\":false}");
            request.Headers.Authorization = Bearer();

            // Act
            using var response = await _client.SendAsync(request);

            // Assert — the controller's own 404 for the unknown run, not 401.
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }

        [TestMethod]
        public async Task PostRun_WithToken_Returns202()
        {
            // Arrange
            using var request = Request("POST", "/api/runs", $"{{\"goal\":\"g\",\"workingDir\":{Json(_root)}}}");
            request.Headers.Authorization = Bearer();

            // Act
            using var response = await _client.SendAsync(request);

            // Assert
            Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        // ADR-0025 AD-5: the answer endpoint is behind the token; with it the controller
        // answers (404 for an unknown run), so a dashboard answer reaches the run.
        [TestMethod]
        public async Task PostAnswer_WithToken_ReachesTheController()
        {
            // Arrange
            using var request = Request("POST", $"/api/runs/{UnknownRunId}/answer", "{\"answer\":\"staging\"}");
            request.Headers.Authorization = Bearer();

            // Act
            using var response = await _client.SendAsync(request);

            // Assert
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }

        [TestMethod]
        public async Task PostCancel_WithToken_ReachesTheController()
        {
            // Arrange
            using var request = Request("POST", $"/api/runs/{UnknownRunId}/cancel");
            request.Headers.Authorization = Bearer();

            // Act
            using var response = await _client.SendAsync(request);

            // Assert
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }

        [TestMethod]
        public async Task PostProject_WithToken_Returns201()
        {
            // Arrange
            var dir = Directory.CreateDirectory(Path.Combine(_root, "p")).FullName;
            using var request = Request(
                "POST", "/api/projects", $"{{\"name\":\"p-{Guid.NewGuid():N}\",\"workingDir\":{Json(dir)},\"defaultRiskHint\":\"high\"}}");
            request.Headers.Authorization = Bearer();

            // Act
            using var response = await _client.SendAsync(request);

            // Assert
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        [TestMethod]
        public async Task GetRuns_WithToken_Returns200()
        {
            // Arrange
            using var request = Request("GET", "/api/runs");
            request.Headers.Authorization = Bearer();

            // Act
            using var response = await _client.SendAsync(request);

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }

        [TestMethod]
        [DataRow("/")]
        [DataRow("/index.html")]
        [DataRow("/app.js")]
        [DataRow("/app.css")]
        [DataRow("/health")]
        public async Task UiFilesAndHealth_WithoutToken_Return200(string path)
        {
            // Act
            using var response = await _client.GetAsync(new Uri(path, UriKind.Relative));

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }

        // The dashboard reads the token from the page it was served; a loopback Host gets it.
        [TestMethod]
        [DataRow("/")]
        [DataRow("/index.html")]
        public async Task IndexPage_LoopbackHost_CarriesTheTokenAndIsNotCached(string path)
        {
            // Act
            using var response = await _client.GetAsync(new Uri(path, UriKind.Relative));
            var body = await response.Content.ReadAsStringAsync();

            // Assert
            Assert.AreEqual("text/html", response.Content.Headers.ContentType?.MediaType);
            StringAssert.Contains(body, $"<meta name=\"aqueen-api-token\" content=\"{ApiTokens.TestToken}\">");
            Assert.IsTrue(response.Headers.CacheControl?.NoStore == true, "the page carrying the token must not be cached");
            StringAssert.Contains(body, "id=\"app-shell\"");
        }

        [TestMethod]
        public async Task IndexPage_CrossOriginRequest_OmitsTheToken()
        {
            // Arrange
            using var request = Request("GET", "/");
            request.Headers.Add("Origin", "http://evil.example");

            // Act
            using var response = await _client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.IsFalse(body.Contains(ApiTokens.TestToken, StringComparison.Ordinal), "a cross-origin request must not get the token");
            StringAssert.Contains(body, "<meta name=\"aqueen-api-token\" content=\"\">");
        }

        private static AuthenticationHeaderValue Bearer() => new(ApiTokenContract.Scheme, ApiTokens.TestToken);

        private static string Json(string value) => System.Text.Json.JsonSerializer.Serialize(value);

        private static HttpRequestMessage Request(string method, string path, string json = null)
        {
            var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
            if (json is not null || method is "POST" or "PUT")
            {
                request.Content = new StringContent(json ?? "{}", System.Text.Encoding.UTF8, "application/json");
            }

            return request;
        }
    }
}
