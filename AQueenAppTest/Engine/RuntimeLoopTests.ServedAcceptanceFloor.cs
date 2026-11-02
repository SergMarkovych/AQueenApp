using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Repair;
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
            var served = await ServedAcceptance.ReadAsync(runStore, runId, acceptance.Recorded(runId), acceptance.RunCreatedAt(runId), CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, result.Value.Verdict, "the restart does not restore the accepted decision");
            Assert.AreEqual(NextAction.EscalateHuman, result.Value.NextAction);
            Assert.AreEqual(RunAcceptanceReasons.AuditRecordMissing, served.Summary.Reason);
        }

        // A finding moves the row to review before the audit record is written, so a host killed
        // in between leaves the row in review, never empty for the startup reconcile to refill
        // from the accepted decision on disk. The corrupted contract also fails the re-derive.
        [TestMethod]
        public async Task LightLaneAudit_HostKilledBeforeTheFindingIsWritten_ContractCorrupted_Restart_RowIsReviewQueue()
        {
            // Arrange
            var index = new InMemoryRunIndex(TimeProvider.System);
            var killing = new KilledAfterArmedWriteRecorder(new RunIndexAcceptanceRecorder(index));
            var (runStore, runId, audits) = await RunIndexedLightRunAsync(index, killing).ConfigureAwait(false);
            Assert.AreEqual(AcceptanceVerdict.Accepted, index.Get(runId.Value).Acceptance.Verdict, "precondition");
            Assert.IsTrue(audits.TryDequeue(out var request), "precondition: the live run was queued for audit");
            killing.Arm();
            var killed = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => Auditor(runStore, score: 0.1, [], killing).AuditAsync(request, CancellationToken.None)).ConfigureAwait(false);
            Assert.AreEqual(KilledAfterArmedWriteRecorder.Message, killed.Message, "precondition");
            Assert.IsFalse(runStore.HasAcceptanceAudit(runId), "precondition: the host died before the audit record was written");
            await File.WriteAllTextAsync(Path.Combine(runStore.RunDirectory(runId), "contract.json"), "{ not json").ConfigureAwait(false);

            // Act
            await LightLanes.Queue(runStore, sampleRate: 1.0, killing, Corroborated).RederiveAsync(CancellationToken.None).ConfigureAwait(false);
            await new RunAcceptanceReconciler(index, runStore, NullLogger<RunAcceptanceReconciler>.Instance)
                .ReconcileAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, index.Get(runId.Value).Acceptance?.Verdict);
        }

        // A host killed before the queued audit ran, then contract.json corrupted: the re-derive
        // cannot rebuild the request, so the run is superseded into review without the judge.
        [TestMethod]
        public async Task LightLaneAudit_Rederive_ContractCorrupted_BeforeTheAudit_IsSupersededIntoReviewQueue()
        {
            // Arrange
            var index = new InMemoryRunIndex(TimeProvider.System);
            var acceptance = new RunIndexAcceptanceRecorder(index);
            var (runStore, runId, _) = await RunIndexedLightRunAsync(index, acceptance).ConfigureAwait(false);
            Assert.AreEqual(AcceptanceVerdict.Accepted, index.Get(runId.Value).Acceptance.Verdict, "precondition");
            await File.WriteAllTextAsync(Path.Combine(runStore.RunDirectory(runId), "contract.json"), "{ not json").ConfigureAwait(false);
            var restarted = LightLanes.Queue(runStore, sampleRate: 1.0, acceptance, Corroborated);

            // Act
            var rederived = await restarted.RederiveAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, rederived, "nothing is queued for the judge");
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, index.Get(runId.Value).Acceptance?.Verdict);
            var (exists, record) = await runStore.ReadAcceptanceAuditAsync(runId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(exists, "an audit record is written");
            Assert.AreEqual("acc-policy-1.0+audit:" + LightLaneAuditor.EvidenceUnreadableReason, record.Decision.DecidedBy.PolicyVersion);
            Assert.AreEqual(NextAction.EscalateHuman, record.Decision.NextAction);
        }

        // Corrupting the other evidence the audit is rebuilt from is no way around it either.
        [TestMethod]
        [DataRow("ledger.jsonl")]
        [DataRow("diff.json")]
        public async Task LightLaneAudit_Rederive_EvidenceCorrupted_BeforeTheAudit_RowIsReviewQueue(string file)
        {
            // Arrange
            var index = new InMemoryRunIndex(TimeProvider.System);
            var acceptance = new RunIndexAcceptanceRecorder(index);
            var (runStore, runId, _) = await RunIndexedLightRunAsync(index, acceptance).ConfigureAwait(false);
            Assert.AreEqual(AcceptanceVerdict.Accepted, index.Get(runId.Value).Acceptance.Verdict, "precondition");
            await File.WriteAllTextAsync(Path.Combine(runStore.RunDirectory(runId), file), "{ not json").ConfigureAwait(false);
            var restarted = LightLanes.Queue(runStore, sampleRate: 1.0, acceptance, Corroborated);

            // Act
            var rederived = await restarted.RederiveAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, rederived, "nothing is queued for the judge");
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, index.Get(runId.Value).Acceptance?.Verdict);
        }

        // A transient failure to set the row of a run whose audit already passed is not a
        // reason to supersede it: the verified passing record stays, and the next start sets
        // the row from it.
        [TestMethod]
        public async Task LightLaneAudit_Rederive_VerifiedPassingAudit_RecordFailsOnce_StaysAcceptedOnTheNextStart()
        {
            // Arrange
            var index = new InMemoryRunIndex(TimeProvider.System);
            var flaky = new KilledAfterArmedWriteRecorder(new RunIndexAcceptanceRecorder(index));
            var (runStore, runId, audits) = await RunIndexedLightRunAsync(index, flaky).ConfigureAwait(false);
            Assert.IsTrue(audits.TryDequeue(out var request), "precondition: the live run was queued for audit");
            var passed = await Auditor(runStore, score: 0.95, [], flaky).AuditAsync(request, CancellationToken.None).ConfigureAwait(false);
            Assert.IsFalse(passed.Finding, "precondition: the audit passed the run");
            flaky.Arm();
            await LightLanes.Queue(runStore, sampleRate: 1.0, flaky, Corroborated).RederiveAsync(CancellationToken.None).ConfigureAwait(false);

            // Act
            await LightLanes.Queue(runStore, sampleRate: 1.0, flaky, Corroborated).RederiveAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(AcceptanceVerdict.Accepted, index.Get(runId.Value).Acceptance?.Verdict);
            var (exists, record) = await runStore.ReadAcceptanceAuditAsync(runId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(exists);
            Assert.IsFalse(record.Finding, "the passing audit record is not overwritten");
            Assert.IsNull(record.Decision);
        }

        private async Task<(RunStore Store, Ulid RunId, LightLaneAuditQueue Audits)> RunIndexedLightRunAsync(InMemoryRunIndex index, IRunAcceptanceRecorder acceptance)
        {
            var runStore = SignedLightLaneStore();
            var audits = LightLanes.Queue(runStore, sampleRate: 1.0, acceptance, Corroborated);
            var queen = BuildQueen(
                new FakeModelGateway(Respond), runStore, new ThrowingMemoryRecall(isArmed: false),
                riskHints: new FixedRiskHint(RiskClass.Low), lightLaneEnabled: true, audits: audits, acceptance: acceptance);
            var runId = Ulid.Parse(index.Register(LightGoal(), _fixtureDir).RunId);
            index.MarkRunning(runId.Value);
            var outcome = await queen.RunAsync(runId, LightGoal(), _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(OutcomeResult.Success, outcome.Result, "precondition: " + outcome.CriticNotes);
            Assert.AreEqual(GovernanceLane.Light, outcome.Lane, "precondition");
            index.Complete(runId.Value, outcome);
            return (runStore, runId, audits);
        }

        // Stands in for a host killed right after the first run-row write it makes once armed.
        private sealed class KilledAfterArmedWriteRecorder(IRunAcceptanceRecorder inner) : IRunAcceptanceRecorder
        {
            public const string Message = "the host was killed";

            private bool _armed;

            public void Arm() => _armed = true;

            public void Record(Ulid runId, RunAcceptanceSummary summary)
            {
                inner.Record(runId, summary);
                Fire();
            }

            public void Clear(Ulid runId)
            {
                inner.Clear(runId);
                Fire();
            }

            public RunAcceptanceSummary Recorded(Ulid runId) => inner.Recorded(runId);

            public DateTimeOffset? RunCreatedAt(Ulid runId) => inner.RunCreatedAt(runId);

            private void Fire()
            {
                if (_armed)
                {
                    _armed = false;
                    throw new InvalidOperationException(Message);
                }
            }
        }
    }
}
