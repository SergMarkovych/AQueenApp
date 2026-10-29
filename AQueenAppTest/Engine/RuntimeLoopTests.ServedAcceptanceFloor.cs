using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Tests.Business.Run;
using AQueen.Tests.Mocks;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#880: once the run row records a run in review, GET /api/runs/{id}/acceptance never
    // serves it accepted, whatever run code later does to the files in its run tree.
    public partial class RuntimeLoopTests
    {
        // A planted audit file forced the audit of a run the keyed sample would skip. With the
        // audit record deleted, a restart finds the run not due, so only the row remembers it.
        [TestMethod]
        public async Task LightLaneAudit_ForcedAudit_AuditRecordDeletedThenRestart_IsServedReviewQueue()
        {
            // Arrange
            var index = new InMemoryRunIndex(TimeProvider.System);
            var acceptance = new RunIndexAcceptanceRecorder(index);
            var runStore = SignedLightLaneStore();
            var corroborated = new FixedCorroboration(corroborated: true);
            var audits = LightLanes.Queue(runStore, sampleRate: 0, acceptance, corroborated);
            var queen = BuildQueen(
                new FakeModelGateway(Respond), runStore, new ThrowingMemoryRecall(isArmed: false),
                riskHints: new FixedRiskHint(RiskClass.Low), lightLaneEnabled: true, audits: audits, acceptance: acceptance);
            var runId = Ulid.Parse(index.Register(LightGoal(), _fixtureDir).RunId);
            var auditPath = Path.Combine(runStore.RunDirectory(runId), RunStore.AcceptanceAuditFileName);
            Directory.CreateDirectory(runStore.RunDirectory(runId));
            await File.WriteAllTextAsync(auditPath, "{\"planted\":true}").ConfigureAwait(false);
            var outcome = await queen.RunAsync(runId, LightGoal(), _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(OutcomeResult.Success, outcome.Result, "precondition: " + outcome.CriticNotes);
            Assert.IsTrue(audits.TryDequeue(out var request), "precondition: the planted file forced the audit");
            await Auditor(runStore, score: 0.95, [], acceptance).AuditAsync(request, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, acceptance.Recorded(runId).Verdict, "precondition: the row records the review");
            File.Delete(auditPath);
            var restarted = LightLanes.Queue(runStore, sampleRate: 0, acceptance, corroborated);
            Assert.AreEqual(0, await restarted.RederiveAsync(CancellationToken.None).ConfigureAwait(false), "precondition: the sample says not due");
            var facade = new RunFacade(
                index, new RunQueue(), runStore, new RunCancellationRegistry(index), new StubRunInputAwaiter(),
                StubWorkingDirPolicy.Unconfigured, new InMemoryProjectStore(TimeProvider.System), PhaseRecorders.For(runStore),
                PauseServices.For(index, runStore), NullLogger<RunFacade>.Instance);

            // Act
            var result = await facade.GetAcceptanceAsync(runId.Value).ConfigureAwait(false);
            var served = await ServedAcceptance.ReadAsync(runStore, runId, acceptance.Recorded(runId), CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, result.Value.Verdict, "the restart does not restore the accepted decision");
            Assert.AreEqual(NextAction.EscalateHuman, result.Value.NextAction);
            Assert.AreEqual(RunAcceptanceReasons.AuditRecordMissing, served.Summary.Reason);
        }
    }
}
