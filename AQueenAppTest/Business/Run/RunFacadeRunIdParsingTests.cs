using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Messages;
using AQueen.Tests.TestBase;
using AQueen.Types.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.Run
{
    // AB#773: a runId that is not a ULID must fail NotFound even when the index holds
    // a row under that id, so the result never depends on the lookup missing first.
    [TestClass]
    public class RunFacadeRunIdParsingTests : SqliteIntegrationTestBase
    {
        private string _runsRoot;
        private RunFacade _facade;

        [TestInitialize]
        public void Setup()
        {
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-runs-{Guid.NewGuid():N}");
            var index = new EfRunIndex(Factory, TimeProvider.System);
            var store = new RunStore(_runsRoot);
            _facade = new RunFacade(
                index, new RunQueue(), store, new RunCancellationRegistry(index), new StubRunInputAwaiter(),
                StubWorkingDirPolicy.Unconfigured, new InMemoryProjectStore(TimeProvider.System), PhaseRecorders.For(store),
                PauseServices.For(index, store), NullLogger<RunFacade>.Instance);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        [DataRow("ledger", "not-a-ulid")]
        [DataRow("ledger", "01HV0M5W2K7Z3PXY7ZB9C0NTR")]
        [DataRow("ledger", "01HV0M5W2K7Z3PXY7ZB9C0NTRU")]
        [DataRow("contract", "not-a-ulid")]
        [DataRow("contract", "01HV0M5W2K7Z3PXY7ZB9C0NTR")]
        [DataRow("contract", "01HV0M5W2K7Z3PXY7ZB9C0NTRU")]
        [DataRow("acceptance", "not-a-ulid")]
        [DataRow("acceptance", "01HV0M5W2K7Z3PXY7ZB9C0NTR")]
        [DataRow("acceptance", "01HV0M5W2K7Z3PXY7ZB9C0NTRU")]
        [DataRow("agents", "not-a-ulid")]
        [DataRow("agents", "01HV0M5W2K7Z3PXY7ZB9C0NTR")]
        [DataRow("agents", "01HV0M5W2K7Z3PXY7ZB9C0NTRU")]
        [DataRow("diff", "not-a-ulid")]
        [DataRow("diff", "01HV0M5W2K7Z3PXY7ZB9C0NTR")]
        [DataRow("diff", "01HV0M5W2K7Z3PXY7ZB9C0NTRU")]
        [DataRow("progress", "not-a-ulid")]
        [DataRow("progress", "01HV0M5W2K7Z3PXY7ZB9C0NTR")]
        [DataRow("progress", "01HV0M5W2K7Z3PXY7ZB9C0NTRU")]
        public async Task RunArtifactRead_NonUlidRunIdWithAnIndexedRow_FailsNotFound(string read, string runId)
        {
            // Arrange
            SeedRow(runId);

            // Act
            var error = await ReadErrorAsync(read, runId).ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(error);
            Assert.AreEqual(RunErrorCodes.NotFound, error.Code);
        }

        private void SeedRow(string runId)
        {
            using var context = Factory.CreateDbContext();
            context.Runs.Add(new RunEntity
            {
                RunId = runId,
                Goal = "goal",
                WorkingDir = "wd",
                Status = RunStatus.Running,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            context.SaveChanges();
        }

        private async Task<ResultError> ReadErrorAsync(string read, string runId) => read switch
        {
            "ledger" => (await _facade.GetLedgerAsync(runId).ConfigureAwait(false)).Error,
            "contract" => (await _facade.GetContractAsync(runId).ConfigureAwait(false)).Error,
            "acceptance" => (await _facade.GetAcceptanceAsync(runId).ConfigureAwait(false)).Error,
            "agents" => (await _facade.GetAgentsAsync(runId).ConfigureAwait(false)).Error,
            "diff" => (await _facade.GetDiffAsync(runId).ConfigureAwait(false)).Error,
            "progress" => (await _facade.GetProgressAsync(runId).ConfigureAwait(false)).Error,
            _ => throw new ArgumentOutOfRangeException(nameof(read), read, "unknown run artifact read"),
        };
    }
}
