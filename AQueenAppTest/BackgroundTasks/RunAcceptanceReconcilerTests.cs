using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Messages;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#839: the startup pass fills the run-list summary of every succeeded governed run
    // that has a decision on disk but none on its row (runs from before AB#839, and a host
    // killed between writing a decision and recording it), with the verdict
    // GET /api/runs/{id}/acceptance serves. It never overwrites a recorded summary.
    // AB#854: failed governed runs are filled too, but a failed run is never recorded accepted.
    [TestClass]
    public class RunAcceptanceReconcilerTests
    {
        private string _runsRoot;
        private InMemoryRunIndex _index;
        private RunStore _store;
        private RunAcceptanceReconciler _reconciler;

        [TestInitialize]
        public void Setup()
        {
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-reconcile-{Guid.NewGuid():N}");
            _index = new InMemoryRunIndex(TimeProvider.System);
            _store = new RunStore(_runsRoot, LightLanes.Signer());
            _reconciler = new RunAcceptanceReconciler(_index, _store, NullLogger<RunAcceptanceReconciler>.Instance);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task Reconcile_SucceededRunWithoutASummary_RecordsTheServedVerdict()
        {
            // Arrange
            var runId = SucceededRun(RunMode.Governed);
            var decision = await SealAsync(runId, GovernanceLane.Full, evidencePresent: false).ConfigureAwait(false);

            // Act
            var filled = await _reconciler.ReconcileAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, filled);
            Assert.AreEqual(RunAcceptanceSummary.From(decision), _index.Get(runId).Acceptance);
            Assert.AreEqual(RunAcceptanceReasons.NoChanges, _index.Get(runId).Acceptance.Reason);
        }

        [TestMethod]
        public async Task Reconcile_LightRunWithAVerifiedFinding_RecordsTheReviewQueueVerdict()
        {
            // Arrange
            var runId = SucceededRun(RunMode.Governed);
            var sealedDecision = await SealAsync(runId, GovernanceLane.Light, evidencePresent: true).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            var fail = new GateL2Result(GateL2Status.Fail, 0.2, 0.8, false, now);
            var superseding = AcceptanceDecisionFactory.SupersedeOnAudit(sealedDecision, fail, "acc-policy-1.0+audit", now);
            await _store.WriteAcceptanceAuditAsync(
                Ulid.Parse(runId),
                new AcceptanceAuditRecord(sealedDecision.DecisionId, sealedDecision.LedgerEventRef, fail, true, now, superseding),
                CancellationToken.None).ConfigureAwait(false);

            // Act
            await _reconciler.ReconcileAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(
                new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.AuditFinding, true),
                _index.Get(runId).Acceptance);
        }

        // AB#880: a row with no summary cannot vouch that an accepted lane skip was never due for
        // its audit (a host killed mid-audit), so without a verified audit record it goes to review.
        [TestMethod]
        public async Task Reconcile_AcceptedLaneSkipWithoutAVerifiedAudit_RecordsReviewQueue()
        {
            // Arrange
            var runId = SucceededRun(RunMode.Governed);
            await SealAsync(runId, GovernanceLane.Light, evidencePresent: true).ConfigureAwait(false);

            // Act
            await _reconciler.ReconcileAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(
                new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.Unverified, true),
                _index.Get(runId).Acceptance);
        }

        [TestMethod]
        public async Task Reconcile_LeavesEveryOtherRowAlone()
        {
            // Arrange
            var baseline = SucceededRun(RunMode.APrime);
            await SealAsync(baseline, GovernanceLane.Full, evidencePresent: true).ConfigureAwait(false);
            var failedBaseline = FailedRun(RunMode.APrime);
            await SealAsync(failedBaseline, GovernanceLane.Full, evidencePresent: true).ConfigureAwait(false);
            var recorded = SucceededRun(RunMode.Governed);
            await SealAsync(recorded, GovernanceLane.Full, evidencePresent: true).ConfigureAwait(false);
            var kept = new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.AuditFinding, true);
            _index.RecordAcceptance(recorded, kept);
            var undecided = SucceededRun(RunMode.Governed);

            // Act
            var filled = await _reconciler.ReconcileAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, filled);
            Assert.IsNull(_index.Get(baseline).Acceptance, "a baseline run is never judged");
            Assert.IsNull(_index.Get(failedBaseline).Acceptance, "a failed baseline run is never judged either");
            Assert.AreEqual(kept, _index.Get(recorded).Acceptance, "a recorded summary is never overwritten");
            Assert.IsNull(_index.Get(undecided).Acceptance, "no decision on disk, nothing to record");
        }

        [TestMethod]
        public async Task Reconcile_SucceededRunWithAnAcceptedDecision_RecordsAccepted()
        {
            // Arrange
            var runId = SucceededRun(RunMode.Governed);
            var decision = await SealAsync(runId, GovernanceLane.Full, evidencePresent: true).ConfigureAwait(false);

            // Act
            var filled = await _reconciler.ReconcileAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, filled);
            Assert.AreEqual(RunAcceptanceSummary.From(decision), _index.Get(runId).Acceptance);
            Assert.AreEqual(AcceptanceVerdict.Accepted, _index.Get(runId).Acceptance.Verdict);
        }

        // AB#854: a legacy failed run with a decision on disk gets the verdict it serves.
        [TestMethod]
        public async Task Reconcile_FailedRunWithARejectedDecision_RecordsTheServedVerdict()
        {
            // Arrange
            var runId = FailedRun(RunMode.Governed);
            var decision = await SealAsync(runId, GovernanceLane.Full, evidencePresent: false).ConfigureAwait(false);

            // Act
            var filled = await _reconciler.ReconcileAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, filled);
            Assert.AreEqual(RunAcceptanceSummary.From(decision), _index.Get(runId).Acceptance);
            Assert.AreEqual(AcceptanceVerdict.Rejected, _index.Get(runId).Acceptance.Verdict);
        }

        // AB#854 under AB#880: the row is a floor, and a failed row cannot vouch for an accepted
        // decision on disk, so the reconcile records it for review, and the run then serves review.
        [TestMethod]
        public async Task Reconcile_FailedRunWithAnAcceptedDecisionOnDisk_RecordsReviewQueue_NeverAccepted()
        {
            // Arrange
            var runId = FailedRun(RunMode.Governed);
            var decision = await SealAsync(runId, GovernanceLane.Full, evidencePresent: true).ConfigureAwait(false);
            Assert.AreEqual(AcceptanceVerdict.Accepted, decision.Verdict, "precondition: the sealed decision on disk says accepted");

            // Act
            var filled = await _reconciler.ReconcileAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, filled);
            Assert.AreEqual(
                new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.Unverified, true),
                _index.Get(runId).Acceptance);
            var served = await ServedAcceptance.ReadAsync(
                _store, Ulid.Parse(runId), _index.Get(runId).Acceptance, legacyGate: null, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, served.Decision.Verdict, "the recorded row floors what the run serves");
        }

        // AB#854: a failed run's review decision (rejected on its last attempt) is recorded as it reads.
        [TestMethod]
        public async Task Reconcile_FailedRunWithAReviewQueueDecision_RecordsItUnchanged()
        {
            // Arrange
            var runId = FailedRun(RunMode.Governed);
            var decision = await SealAsync(runId, GovernanceLane.Full, evidencePresent: true, checksPass: false, attempt: 4).ConfigureAwait(false);
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, decision.Verdict, "precondition");

            // Act
            var filled = await _reconciler.ReconcileAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, filled);
            Assert.AreEqual(
                new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.AttemptsExhausted, true),
                _index.Get(runId).Acceptance);
        }

        [TestMethod]
        public async Task Reconcile_SecondPass_ChangesNothing()
        {
            // Arrange
            var succeeded = SucceededRun(RunMode.Governed);
            await SealAsync(succeeded, GovernanceLane.Full, evidencePresent: true).ConfigureAwait(false);
            var failed = FailedRun(RunMode.Governed);
            await SealAsync(failed, GovernanceLane.Full, evidencePresent: true).ConfigureAwait(false);
            var first = await _reconciler.ReconcileAsync(CancellationToken.None).ConfigureAwait(false);
            var succeededAfterFirst = _index.Get(succeeded).Acceptance;
            var failedAfterFirst = _index.Get(failed).Acceptance;

            // Act
            var second = await _reconciler.ReconcileAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(2, first, "precondition");
            Assert.AreEqual(0, second);
            Assert.AreEqual(succeededAfterFirst, _index.Get(succeeded).Acceptance);
            Assert.AreEqual(failedAfterFirst, _index.Get(failed).Acceptance);
        }

        [TestMethod]
        public async Task Reconcile_AnUnreadableDecision_DoesNotStopTheRest()
        {
            // Arrange
            var broken = SucceededRun(RunMode.Governed);
            Directory.CreateDirectory(_store.RunDirectory(Ulid.Parse(broken)));
            await File.WriteAllTextAsync(Path.Combine(_store.RunDirectory(Ulid.Parse(broken)), "acceptance.json"), "{ not json").ConfigureAwait(false);
            var good = SucceededRun(RunMode.Governed);
            await SealAsync(good, GovernanceLane.Full, evidencePresent: true).ConfigureAwait(false);

            // Act
            var filled = await _reconciler.ReconcileAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, filled);
            Assert.IsNull(_index.Get(broken).Acceptance);
            Assert.AreEqual(AcceptanceVerdict.Accepted, _index.Get(good).Acceptance.Verdict);
        }

        private string SucceededRun(RunMode mode)
        {
            var runId = _index.Register("goal", "wd", mode: mode).RunId;
            _index.MarkRunning(runId);
            _index.Complete(runId, Outcome(Ulid.Parse(runId), GovernanceLane.Full));
            return runId;
        }

        private string FailedRun(RunMode mode)
        {
            var runId = _index.Register("goal", "wd", mode: mode).RunId;
            _index.MarkRunning(runId);
            _index.Fail(runId, "boom", RunStopReason.Error);
            return runId;
        }

        private async Task<AcceptanceDecision> SealAsync(string runId, GovernanceLane lane, bool evidencePresent, bool checksPass = true, int attempt = 1)
        {
            var now = DateTimeOffset.UtcNow;
            var ulid = Ulid.Parse(runId);
            var decision = AcceptanceDecisionFactory.Create(
                "dec-task-a1", "task", "sha256:c", "sha256:e",
                new GateL1Result(checksPass ? GateStatus.Pass : GateStatus.Fail, CriteriaTotal: 1, CriteriaPassed: checksPass ? 1 : 0, now),
                lane == GovernanceLane.Light
                    ? AcceptanceDecisionFactory.SkippedByLane(0.8, holdoutApplied: false, now)
                    : new GateL2Result(GateL2Status.Pass, 0.9, 0.8, false, now),
                evidencePresent, requiresVerification: true, attempt: attempt, maxAttempts: 4,
                policyVersion: "acc-policy-1.0", createdAt: now);
            var sealedDecision = await _store.WriteAcceptanceAsync(decision, ulid, CancellationToken.None).ConfigureAwait(false);
            await _store.WriteOutcomeAsync(Outcome(ulid, lane), CancellationToken.None).ConfigureAwait(false);
            return sealedDecision;
        }

        private static Outcome Outcome(Ulid runId, GovernanceLane lane) => new(
            RunId: runId, ContractId: Ulid.New(), TaskId: Ulid.New(), Result: OutcomeResult.Success,
            TotalSteps: 1, TotalDurationMs: 1, TotalUsage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0")),
            SuccessCriteria: [], CriticVerdict: CriticVerdict.Pass, CriticNotes: "ok", FailureHandling: null,
            Lane: lane, ResolvedLane: lane);
    }
}
