using System.Net;
using System.Text.Json;
using AQueen.App.Data;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Helper;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Integration
{
    // AB#813: the run-detail endpoints through the real HTTP stack — status-code
    // mapping (200 / 204 / 404), the typed RunHelper client, and CompletedAt over
    // real SQLite. Same host setup as WebUiSmokeTests: production DI graph,
    // throwaway SQLite file.
    [TestClass]
    public class RunDetailEndpointTests
    {
        private const string UnknownRunId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1";

        private string _dbPath;
        private WebApplicationFactory<AQueenApp.Program> _factory;
        private HttpClient _client;
        private readonly List<string> _runDirectories = [];

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-detail-{Guid.NewGuid():N}.db");

            // AB#832: a ledger key, so the production RunStore signs outcome.json.
            _factory = new WebApplicationFactory<AQueenApp.Program>()
                .WithWebHostBuilder(b => b
                    .UseSetting("ConnectionStrings:Default", $"Data Source={_dbPath}")
                    .UseTestApiToken()
                    .ConfigureTestServices(services => services.AddSingleton(SignedRunStores.LedgerSigner())));

            var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<AQueenContext>>();
            using (var context = dbFactory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }).WithApiToken();
        }

        [TestMethod]
        [DataRow("contract")]
        [DataRow("acceptance")]
        [DataRow("diff")]
        [DataRow("progress")]
        public async Task GetArtifact_NotWrittenYet_Returns204(string artifact)
        {
            // Arrange
            var runId = RegisterRun();

            // Act
            var response = await _client.GetAsync(new Uri($"/api/runs/{runId}/{artifact}", UriKind.Relative));

            // Assert
            Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
        }

        [TestMethod]
        [DataRow("contract")]
        [DataRow("acceptance")]
        [DataRow("agents")]
        [DataRow("diff")]
        [DataRow("progress")]
        public async Task GetArtifact_UnknownRun_Returns404(string artifact)
        {
            // Act
            var response = await _client.GetAsync(new Uri($"/api/runs/{UnknownRunId}/{artifact}", UriKind.Relative));

            // Assert
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }

        [TestMethod]
        public async Task GetAgents_NoCallsYet_Returns200WithEmptyAgents()
        {
            // Arrange
            var runId = RegisterRun();

            // Act
            var response = await _client.GetAsync(new Uri($"/api/runs/{runId}/agents", UriKind.Relative));
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual(0, body.RootElement.GetProperty("agents").GetArrayLength());
        }

        [TestMethod]
        public async Task GetAcceptance_Decision_SerializesEnumsAsSnakeCase()
        {
            // Arrange
            var runId = RegisterRun();
            await SealFixtureAcceptanceAsync(runId);

            // Act
            var response = await _client.GetAsync(new Uri($"/api/runs/{runId}/acceptance", UriKind.Relative));
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            // Assert — the type-level converters are the wire contract.
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var root = body.RootElement;
            Assert.AreEqual("accepted", root.GetProperty("verdict").GetString());
            Assert.AreEqual("emit_completed", root.GetProperty("nextAction").GetString());
            Assert.AreEqual("pass", root.GetProperty("gateL1").GetProperty("status").GetString());
            Assert.AreEqual("pass", root.GetProperty("gateL2").GetProperty("status").GetString());
        }

        [TestMethod]
        public async Task GetDiff_Snapshot_SerializesEntryStatusAsSnakeCase()
        {
            // Arrange — diff.json stores the status numerically; the API must not.
            var runId = RegisterRun();
            CopyFixtureIntoRunDirectory(runId, "diff.json");

            // Act
            var response = await _client.GetAsync(new Uri($"/api/runs/{runId}/diff", UriKind.Relative));
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("modified", body.RootElement.GetProperty("entries")[0].GetProperty("status").GetString());
        }

        [TestMethod]
        public async Task GetProgress_RecordedStages_SerializesPhasesAsSnakeCase()
        {
            // Arrange
            var runId = RegisterRun();
            var start = new DateTimeOffset(2026, 10, 19, 4, 45, 0, TimeSpan.Zero);
            WriteProgress(runId, new RunProgress(
                runId, RunPhase.ReferenceTests, start.AddSeconds(30),
                [
                    new RunPhaseMark(RunPhase.Planning, start),
                    new RunPhaseMark(RunPhase.Acting, start.AddSeconds(1)),
                    new RunPhaseMark(RunPhase.ReferenceTests, start.AddSeconds(30)),
                ]));

            // Act
            var response = await _client.GetAsync(new Uri($"/api/runs/{runId}/progress", UriKind.Relative));
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            // Assert - the wire strings the dashboard keys its pipeline lanes on.
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var root = body.RootElement;
            Assert.AreEqual(runId, root.GetProperty("runId").GetString());
            Assert.AreEqual("reference_tests", root.GetProperty("phase").GetString());
            Assert.IsTrue(root.GetProperty("phaseStartedAt").TryGetDateTimeOffset(out _));
            CollectionAssert.AreEqual(
                new[] { "planning", "acting", "reference_tests" },
                root.GetProperty("history").EnumerateArray().Select(m => m.GetProperty("phase").GetString()).ToArray());
            Assert.IsTrue(root.GetProperty("history")[0].GetProperty("startedAt").TryGetDateTimeOffset(out _));
        }

        [TestMethod]
        public async Task GetProgress_OwnerWait_SerializesWaitFieldsAndOmitsAbsentOnes()
        {
            // Arrange — AB#837: one wait ended, a second one in progress.
            var waiting = RegisterRun();
            var idle = RegisterRun();
            var start = new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero);
            WriteProgress(waiting, new RunProgress(
                waiting, RunPhase.Acting, start, [new RunPhaseMark(RunPhase.Acting, start)],
                OwnerWaitMs: 360000, AwaitingAnswerSince: start.AddMinutes(7), AnswerDeadline: start.AddMinutes(37)));
            WriteProgress(idle, new RunProgress(idle, RunPhase.Acting, start, [new RunPhaseMark(RunPhase.Acting, start)]));

            // Act
            var waitingResponse = await _client.GetAsync(new Uri($"/api/runs/{waiting}/progress", UriKind.Relative));
            using var waitingBody = JsonDocument.Parse(await waitingResponse.Content.ReadAsStringAsync());
            var idleResponse = await _client.GetAsync(new Uri($"/api/runs/{idle}/progress", UriKind.Relative));
            using var idleBody = JsonDocument.Parse(await idleResponse.Content.ReadAsStringAsync());

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, waitingResponse.StatusCode);
            var root = waitingBody.RootElement;
            Assert.AreEqual(360000, root.GetProperty("ownerWaitMs").GetInt64());
            Assert.AreEqual(start.AddMinutes(7), root.GetProperty("awaitingAnswerSince").GetDateTimeOffset());
            Assert.AreEqual(start.AddMinutes(37), root.GetProperty("answerDeadline").GetDateTimeOffset());
            Assert.AreEqual(HttpStatusCode.OK, idleResponse.StatusCode);
            var idleRoot = idleBody.RootElement;
            Assert.IsFalse(idleRoot.TryGetProperty("ownerWaitMs", out _), "absent wait fields are omitted, not null.");
            Assert.IsFalse(idleRoot.TryGetProperty("awaitingAnswerSince", out _));
            Assert.IsFalse(idleRoot.TryGetProperty("answerDeadline", out _));
        }

        [TestMethod]
        public async Task RunHelperGetProgress_RoundTripsAndReturnsNullWhenAbsent()
        {
            // Arrange
            var helper = new RunHelper(_client);
            var absent = RegisterRun();
            var runId = RegisterRun();
            var start = new DateTimeOffset(2026, 10, 19, 4, 45, 0, TimeSpan.Zero);
            WriteProgress(runId, new RunProgress(runId, RunPhase.DomainChecks, start, [new RunPhaseMark(RunPhase.DomainChecks, start)]));

            // Act
            var none = await helper.GetProgressAsync(absent);
            var progress = await helper.GetProgressAsync(runId);

            // Assert
            Assert.IsNull(none);
            Assert.IsNotNull(progress);
            Assert.AreEqual(RunPhase.DomainChecks, progress.Phase);
            Assert.AreEqual(start, progress.PhaseStartedAt);
            Assert.AreEqual(1, progress.History.Count);
        }

        [TestMethod]
        public async Task RunHelperGetContract_SealedContract_ReturnsTheProjection()
        {
            // Arrange
            var runId = RegisterRun();
            CopyFixtureIntoRunDirectory(runId, "contract.json");
            var helper = new RunHelper(_client);

            // Act
            var contract = await helper.GetContractAsync(runId);

            // Assert
            Assert.IsNotNull(contract);
            Assert.AreEqual(3, contract.Criteria.Count);
            Assert.AreEqual(TimeSpan.FromMinutes(15), contract.Timeout.Value);
            Assert.AreEqual("5.00", contract.CostBudget.Amount);
        }

        [TestMethod]
        public async Task GetContract_ProseOnlyCriterion_Returns200WithAJudgedCriterion()
        {
            // Arrange — AB#859: a prose-only criterion (no machine check) once threw a null
            // reference in the projection and the endpoint answered 500.
            var runId = RegisterRun();
            var store = _factory.Services.GetRequiredService<RunStore>();
            _runDirectories.Add(store.RunDirectory(Ulid.Parse(runId)));
            var fixture = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "RunDetail", "contract.json"));
            var contract = JsonSerializer.Deserialize<ExecutionContract>(fixture, AQueen.Types.Serialization.AQueenJson.Options);
            var prose = new SuccessCriterion("importer-readable", "the importer stays readable", Check: null, ProseOnly: true);
            var checkless = new SuccessCriterion("unchecked", "nothing checks this", Check: null);
            await store.WriteContractAsync(contract with { RunId = Ulid.Parse(runId), SuccessCriteria = [.. contract.SuccessCriteria, prose, checkless] }, CancellationToken.None);

            // Act
            var response = await _client.GetAsync(new Uri($"/api/runs/{runId}/contract", UriKind.Relative));
            var text = await response.Content.ReadAsStringAsync();

            // Assert — a check-less criterion that is not prose-only claims no kind (omitted).
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, text);
            using var body = JsonDocument.Parse(text);
            var criteria = body.RootElement.GetProperty("criteria").EnumerateArray().ToList();
            CollectionAssert.AreEqual(
                new[] { "exitCode", "fileUnchanged", "referenceTests", "judged", null },
                criteria.Select(c => c.TryGetProperty("checkKind", out var kind) ? kind.GetString() : null).ToArray());
        }

        [TestMethod]
        public async Task GetAcceptance_JudgedCriteria_ListsEachScore_AndWhetherItMetTheBar()
        {
            // Arrange — AB#876: the judges' score per prose-only criterion, on the sealed record.
            var runId = RegisterRun();
            var store = _factory.Services.GetRequiredService<RunStore>();
            _runDirectories.Add(store.RunDirectory(Ulid.Parse(runId)));
            var json = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "RunDetail", "acceptance.json"));
            var fixture = JsonSerializer.Deserialize<AQueen.Types.Acceptance.AcceptanceDecision>(json, AQueen.Types.Serialization.AQueenJson.Options);
            var decision = fixture with
            {
                Verdict = AQueen.Types.Acceptance.AcceptanceVerdict.Rejected,
                NextAction = AQueen.Types.Acceptance.NextAction.ReturnToProducer,
                GateL2 = fixture.GateL2 with
                {
                    Status = AQueen.Types.Acceptance.GateL2Status.Fail,
                    Criteria = [new("importer-readable", 0.4), new("docs-clear", 0.95)],
                },
            };
            await store.WriteAcceptanceAsync(decision, Ulid.Parse(runId), CancellationToken.None);

            // Act
            var response = await _client.GetAsync(new Uri($"/api/runs/{runId}/acceptance", UriKind.Relative));
            var text = await response.Content.ReadAsStringAsync();

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, text);
            using var body = JsonDocument.Parse(text);
            var criteria = body.RootElement.GetProperty("gateL2").GetProperty("criteria").EnumerateArray().ToList();
            Assert.AreEqual("rejected", body.RootElement.GetProperty("verdict").GetString());
            CollectionAssert.AreEqual(new[] { "importer-readable", "docs-clear" }, criteria.Select(c => c.GetProperty("criterionId").GetString()).ToArray());
            CollectionAssert.AreEqual(new[] { false, true }, criteria.Select(c => c.GetProperty("met").GetBoolean()).ToArray());
            Assert.AreEqual(0.4, criteria[0].GetProperty("score").GetDouble());
        }

        [TestMethod]
        public void ProductionCritic_ResolvesWithTheRunStore()
        {
            // Arrange / Act — AB#876: DI picks the Critic constructor that journals the judge.
            using var scope = _factory.Services.CreateScope();
            var critic = scope.ServiceProvider.GetRequiredService<AQueen.App.Engine.Repair.Critic>();

            // Assert — no model is called: the journal seam is read off the built instance.
            var runStore = typeof(AQueen.App.Engine.Repair.Critic)
                .GetField("_runStore", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                ?.GetValue(critic);
            Assert.AreSame(_factory.Services.GetRequiredService<RunStore>(), runStore);
        }

        [TestMethod]
        public async Task RunHelperGetAcceptance_NoDecisionYet_ReturnsNull()
        {
            // Arrange
            var helper = new RunHelper(_client);
            var runId = RegisterRun();

            // Act
            var acceptance = await helper.GetAcceptanceAsync(runId);

            // Assert — 204 is "not yet", not an error.
            Assert.IsNull(acceptance);
        }

        [TestMethod]
        public async Task GetRun_TerminalRunOverRealSqlite_CarriesCompletedAt()
        {
            // Arrange
            var index = _factory.Services.GetRequiredService<IRunIndex>();
            var runId = index.Register("detail goal", "wd").RunId;
            index.Fail(runId, "boom", RunStopReason.Error);

            // Act
            var response = await _client.GetAsync(new Uri($"/api/runs/{runId}", UriKind.Relative));
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.IsTrue(body.RootElement.GetProperty("completedAt").TryGetDateTimeOffset(out _),
                "a terminal run must carry its persisted CompletedAt");
        }

        [TestMethod]
        public async Task GetRun_SignedOutcome_IsVerified()
        {
            // Arrange
            var runId = CompleteRun();
            await WriteOutcomeAsync(_factory.Services.GetRequiredService<RunStore>(), runId);

            // Act
            using var body = await GetRunBodyAsync(runId);

            // Assert
            Assert.IsTrue(body.RootElement.GetProperty("outcomeVerified").GetBoolean());
        }

        [TestMethod]
        public async Task GetRun_LegacyUnsignedOutcome_IsServedButNotVerified()
        {
            // Arrange — outcome.json written before AB#832 (no outcome.json.sig).
            var runId = CompleteRun();
            var runsRoot = Path.GetDirectoryName(_factory.Services.GetRequiredService<RunStore>().RunDirectory(Ulid.Parse(runId)));
            await WriteOutcomeAsync(new RunStore(runsRoot), runId);

            // Act
            using var body = await GetRunBodyAsync(runId);

            // Assert
            Assert.IsFalse(body.RootElement.GetProperty("outcomeVerified").GetBoolean());
            Assert.AreEqual(JsonValueKind.Object, body.RootElement.GetProperty("outcome").ValueKind, "a legacy outcome is still served");
        }

        [TestMethod]
        public async Task GetRun_NoOutcome_OmitsOutcomeVerified()
        {
            // Arrange
            var runId = RegisterRun();

            // Act
            using var body = await GetRunBodyAsync(runId);

            // Assert
            Assert.IsFalse(body.RootElement.TryGetProperty("outcomeVerified", out _));
        }

        // AB#868: a failed criterion's reason is persisted with the run's outcome and served on
        // the run detail; a criterion without one has no reason property.
        [TestMethod]
        public async Task GetRun_FailedCriterionReason_IsPersistedAndServed()
        {
            // Arrange
            var index = _factory.Services.GetRequiredService<IRunIndex>();
            var runId = index.Register("detail goal", "wd").RunId;
            index.MarkRunning(runId);
            index.Complete(runId, OutcomeFor(runId) with
            {
                Result = OutcomeResult.Failure,
                SuccessCriteria =
                [
                    new CriterionResult("tests-pass", CriterionStatus.Fail, "test assertions are neutralized: Assert resolves to A.Assert in A"),
                    new CriterionResult("tests-untouched", CriterionStatus.Pass),
                ],
            });

            // Act
            using var body = await GetRunBodyAsync(runId);

            // Assert
            var criteria = body.RootElement.GetProperty("outcome").GetProperty("successCriteria");
            Assert.AreEqual("test assertions are neutralized: Assert resolves to A.Assert in A", criteria[0].GetProperty("reason").GetString());
            Assert.IsFalse(criteria[1].TryGetProperty("reason", out _), "a criterion without a reason omits it");
        }

        private string CompleteRun()
        {
            var index = _factory.Services.GetRequiredService<IRunIndex>();
            var runId = index.Register("detail goal", "wd").RunId;
            index.MarkRunning(runId);
            index.Complete(runId, OutcomeFor(runId));
            return runId;
        }

        private async Task WriteOutcomeAsync(RunStore store, string runId)
        {
            _runDirectories.Add(store.RunDirectory(Ulid.Parse(runId)));
            await store.WriteOutcomeAsync(OutcomeFor(runId), CancellationToken.None);
        }

        private async Task<JsonDocument> GetRunBodyAsync(string runId)
        {
            var response = await _client.GetAsync(new Uri($"/api/runs/{runId}", UriKind.Relative));
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        }

        private static Outcome OutcomeFor(string runId) => new(
            RunId: Ulid.Parse(runId),
            ContractId: Ulid.New(),
            TaskId: Ulid.New(),
            Result: OutcomeResult.Success,
            TotalSteps: 1,
            TotalDurationMs: 1,
            TotalUsage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0")),
            SuccessCriteria: [],
            CriticVerdict: CriticVerdict.Pass,
            CriticNotes: "ok",
            FailureHandling: null);

        // AB#875: a feature run's proof, read from the verified ledger.
        [TestMethod]
        public async Task GetProof_ProvenFeatureRun_Returns200WithTheRecord()
        {
            // Arrange
            var runId = RegisterRun();
            await AppendProofAsync(runId);

            // Act
            var response = await _client.GetAsync(new Uri($"/api/runs/{runId}/proof", UriKind.Relative));
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var test = body.RootElement.GetProperty("tests")[0];
            Assert.AreEqual("assertion", test.GetProperty("red").GetString());
            Assert.AreEqual("old-code", test.GetProperty("method").GetString());
            Assert.AreEqual("passed", test.GetProperty("green").GetString());
            Assert.IsTrue(body.RootElement.GetProperty("criteria")[0].GetProperty("proven").GetBoolean());
        }

        [TestMethod]
        public async Task GetProof_RunWithoutAProof_Returns204()
        {
            // Arrange
            var runId = RegisterRun();

            // Act
            var response = await _client.GetAsync(new Uri($"/api/runs/{runId}/proof", UriKind.Relative));

            // Assert
            Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
        }

        [TestMethod]
        public async Task GetProof_LedgerThatDoesNotVerify_Returns409WithErrrun029()
        {
            // Arrange
            var runId = RegisterRun();
            await AppendProofAsync(runId);
            var ledger = Path.Combine(_factory.Services.GetRequiredService<RunStore>().RunDirectory(Ulid.Parse(runId)), "ledger.jsonl");
            var text = await File.ReadAllTextAsync(ledger);
            await File.WriteAllTextAsync(ledger, text.Replace("feature proven", "feature PROVEN", StringComparison.Ordinal));

            // Act
            var response = await _client.GetAsync(new Uri($"/api/runs/{runId}/proof", UriKind.Relative));
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            // Assert
            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
            Assert.AreEqual("ERRRUN029", body.RootElement.GetProperty("code").GetString());
        }

        private async Task AppendProofAsync(string runId)
        {
            var store = _factory.Services.GetRequiredService<RunStore>();
            _runDirectories.Add(store.RunDirectory(Ulid.Parse(runId)));
            var workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-proof-wd-{Guid.NewGuid():N}");
            Directory.CreateDirectory(workingDir);
            _runDirectories.Add(workingDir);
            var contract = new AQueen.App.Engine.Deliberation.Planner().Plan("add a feature", workingDir, Ulid.Parse(runId));
            var record = new FeatureProofRecord
            {
                JournalKind = "feature-proof dotnet test",
                Step = 3,
                MappingDeclared = true,
                Tests = [new MappedTestProof("P.Tests.T.M", "c1", RedResult.Assertion, "Assert.Equal() Failure", ProofMethod.OldCode, GreenResult.Passed, null)],
                Criteria = [new CriterionProof("c1", true, null)],
                OldSuite = new OldSuiteProof(true, 3, 3, null),
                FrozenFiles = new FrozenFilesProof(true, null),
            };
            Assert.IsTrue(await store.AppendFeatureProofAsync(contract, record, CancellationToken.None));
            Assert.IsFalse(await store.AppendFeatureProofAsync(contract, record, CancellationToken.None), "the same (kind, step) is not appended twice");
        }

        [TestMethod]
        public void ProductionRunStore_SignsTheLedgerAndTheJournal()
        {
            // Arrange / Act — AB#849: the host's RunStore, from the real DI graph.
            var store = _factory.Services.GetRequiredService<RunStore>();

            // Assert — an unsigned journal is reachable only from a test-built RunStore.
            Assert.IsTrue(store.HasLedgerSigner);
            Assert.IsTrue(store.HasJournalSigner);
        }

        private string RegisterRun()
            => _factory.Services.GetRequiredService<IRunIndex>().Register("detail goal", "wd").RunId;

        private void WriteProgress(string runId, RunProgress progress)
        {
            var store = _factory.Services.GetRequiredService<RunStore>();
            _runDirectories.Add(store.RunDirectory(Ulid.Parse(runId)));
            store.WriteProgress(progress);
        }

        // AB#847: sealed by the production RunStore, as the Queen seals it; an accepted decision
        // that does not verify is never served as accepted.
        private async Task SealFixtureAcceptanceAsync(string runId)
        {
            var store = _factory.Services.GetRequiredService<RunStore>();
            _runDirectories.Add(store.RunDirectory(Ulid.Parse(runId)));
            var json = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "RunDetail", "acceptance.json"));
            var decision = JsonSerializer.Deserialize<AQueen.Types.Acceptance.AcceptanceDecision>(json, AQueen.Types.Serialization.AQueenJson.Options);
            await store.WriteAcceptanceAsync(decision, Ulid.Parse(runId), CancellationToken.None);
        }

        private void CopyFixtureIntoRunDirectory(string runId, string fileName)
        {
            var dir = _factory.Services.GetRequiredService<RunStore>().RunDirectory(Ulid.Parse(runId));
            Directory.CreateDirectory(dir);
            _runDirectories.Add(dir);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "RunDetail", fileName), Path.Combine(dir, fileName));
        }

        [TestCleanup]
        public void Cleanup()
        {
            _client?.Dispose();
            _factory?.Dispose();

            foreach (var dir in _runDirectories)
            {
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            }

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
    }
}
