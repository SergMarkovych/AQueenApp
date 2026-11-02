using System.Text.Json;
using AQueen.App.Business.Run;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#847: an audit re-derived on start has no rubric evidence or memory provenance (neither
    // is persisted), so it never passes a run: a pass lands in ReviewQueue for a human, a fail
    // is still a finding. The Lane that decides whether a run is skipped comes from a verified
    // outcome.json only; one that does not verify is audited, never read as "not Light".
    public partial class RuntimeLoopTests
    {
        [TestMethod]
        public async Task LightLaneAudit_Rederived_JudgePasses_LandsInReviewQueue()
        {
            // Arrange
            var (runStore, runId) = await RunSignedLightRunAsync().ConfigureAwait(false);
            var restarted = LightLanes.Queue(runStore);
            Assert.AreEqual(1, await restarted.RederiveAsync(CancellationToken.None).ConfigureAwait(false), "precondition");
            Assert.IsTrue(restarted.TryDequeue(out var request), "precondition");

            // Act
            var record = await Auditor(runStore, score: 0.95, []).AuditAsync(request, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(runId, request.RunId);
            Assert.AreEqual(GateL2Status.Pass, record.GateL2.Status, "the judge itself agreed");
            Assert.IsNotNull(record.Decision, "a re-derived audit never passes a run on its own");
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, record.Decision.Verdict);
            Assert.AreEqual(NextAction.EscalateHuman, record.Decision.NextAction);
            Assert.IsFalse(record.Tampered, "no audit file was planted");
            Assert.AreEqual("acc-policy-1.0+audit:" + LightLaneAuditor.RederivedReason, record.Decision.DecidedBy.PolicyVersion,
                "the reviewer sees why the run is in the queue");
            Assert.IsTrue(await runStore.VerifyAcceptanceAuditAsync(request.Decision, record, CancellationToken.None).ConfigureAwait(false),
                "the run API honours the superseding decision");
        }

        [TestMethod]
        public async Task LightLaneAudit_Rederived_JudgeFails_IsAFinding()
        {
            // Arrange
            var (runStore, _) = await RunSignedLightRunAsync().ConfigureAwait(false);
            var restarted = LightLanes.Queue(runStore);
            await restarted.RederiveAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(restarted.TryDequeue(out var request), "precondition");

            // Act
            var record = await Auditor(runStore, score: 0.1, []).AuditAsync(request, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(GateL2Status.Fail, record.GateL2.Status);
            Assert.IsTrue(record.Finding);
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, record.Decision.Verdict);
            Assert.AreEqual(GateL2Status.Fail, record.Decision.GateL2.Status);
            Assert.AreEqual("acc-policy-1.0+audit:" + LightLaneAuditor.RederivedReason, record.Decision.DecidedBy.PolicyVersion);
        }

        // Run code flips the Lane in outcome.json to Full, which breaks outcome.json.sig. The
        // run is not skipped as "not Light": it is audited whatever the sample says (here none
        // would) and lands in ReviewQueue even when the judge agrees.
        [TestMethod]
        public async Task LightLaneAudit_Rederive_TamperedOutcomeLane_IsAudited_AndLandsInReviewQueue()
        {
            // Arrange
            var (runStore, runId) = await RunSignedLightRunAsync().ConfigureAwait(false);
            var outcomePath = Path.Combine(runStore.RunDirectory(runId), "outcome.json");
            var outcome = JsonSerializer.Deserialize<Outcome>(await File.ReadAllTextAsync(outcomePath).ConfigureAwait(false), AQueenJson.Options);
            Assert.AreEqual(GovernanceLane.Light, outcome.Lane, "precondition");
            await File.WriteAllTextAsync(outcomePath, JsonSerializer.Serialize(outcome with { Lane = GovernanceLane.Full }, AQueenJson.Indented))
                .ConfigureAwait(false);
            Assert.IsFalse(await runStore.VerifyOutcomeAsync(runId, CancellationToken.None).ConfigureAwait(false), "precondition: the signature breaks");
            var restarted = LightLanes.Queue(runStore, sampleRate: 0, corroboration: Corroborated);

            // Act
            var rederived = await restarted.RederiveAsync(CancellationToken.None).ConfigureAwait(false);
            var dequeued = restarted.TryDequeue(out var request);
            var record = dequeued
                ? await Auditor(runStore, score: 0.95, []).AuditAsync(request, CancellationToken.None).ConfigureAwait(false)
                : null;

            // Assert
            Assert.AreEqual(1, rederived, "an outcome that does not verify is never read as \"not Light\"");
            Assert.IsTrue(dequeued);
            Assert.AreEqual(runId, request.RunId);
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, record.Decision.Verdict);
            Assert.AreEqual(NextAction.EscalateHuman, record.Decision.NextAction);
            Assert.AreEqual("acc-policy-1.0+audit:" + LightLaneAuditor.OutcomeUnverifiedReason, record.Decision.DecidedBy.PolicyVersion);
        }

        [TestMethod]
        public async Task LightLaneAudit_Rederive_VerifiedFullLaneOutcome_IsSkipped()
        {
            // Arrange
            var runStore = SignedLightLaneStore();
            var queen = BuildQueen(
                new FakeModelGateway(Respond), runStore, new ThrowingMemoryRecall(isArmed: false),
                riskHints: new FixedRiskHint(null), lightLaneEnabled: true, audits: LightLanes.Queue(runStore));
            var runId = Ulid.New();
            var outcome = await queen.RunAsync(runId, LightGoal(), _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(GovernanceLane.Full, outcome.Lane, "precondition");
            Assert.IsTrue(await runStore.VerifyOutcomeAsync(runId, CancellationToken.None).ConfigureAwait(false), "precondition: signed");
            var restarted = LightLanes.Queue(runStore, sampleRate: 1.0);

            // Act
            var rederived = await restarted.RederiveAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, rederived);
            Assert.IsFalse(restarted.TryDequeue(out _), "a verified Full-lane run is never audited post hoc");
        }

        // Corrupting outcome.json is no way around the audit: with no outcome to judge, the
        // verified sealed decision (an accepted lane skip) is superseded into ReviewQueue on
        // start, without a judge call (nothing is queued for one).
        [TestMethod]
        public async Task LightLaneAudit_Rederive_UnreadableOutcome_LightRun_SupersedesIntoReviewQueue_WithoutTheJudge()
        {
            // Arrange
            var (runStore, runId) = await RunSignedLightRunAsync().ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(runStore.RunDirectory(runId), "outcome.json"), "{ not json").ConfigureAwait(false);
            var sealedDecision = await runStore.ReadVerifiedAcceptanceAsync(runId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsNotNull(sealedDecision, "precondition: the sealed decision still verifies");
            var acceptance = new RecordingAcceptanceRecorder();
            var restarted = LightLanes.Queue(runStore, sampleRate: 0, acceptance, Corroborated);

            // Act
            var rederived = await restarted.RederiveAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, rederived, "nothing is queued for the judge");
            Assert.IsFalse(restarted.TryDequeue(out _));
            var (exists, record) = await runStore.ReadAcceptanceAuditAsync(runId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(exists, "an audit record is written");
            Assert.IsTrue(record.Finding);
            Assert.IsTrue(AcceptanceDecisionFactory.IsSkippedByLane(record.GateL2), "no judge ran, so no score is recorded");
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, record.Decision.Verdict);
            Assert.AreEqual(NextAction.EscalateHuman, record.Decision.NextAction);
            Assert.AreEqual("acc-policy-1.0+audit:" + LightLaneAuditor.OutcomeUnreadableReason, record.Decision.DecidedBy.PolicyVersion);
            Assert.AreEqual(0, AcceptanceDecisionValidator.Validate(record.Decision).Count);
            Assert.IsTrue(await runStore.VerifyAcceptanceAuditAsync(sealedDecision, record, CancellationToken.None).ConfigureAwait(false));
            CollectionAssert.AreEqual(
                new[] { RecordingAcceptanceRecorder.Record, RecordingAcceptanceRecorder.Record },
                acceptance.Calls.Select(c => c.Op).ToList());
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, acceptance.Calls[1].Summary.Verdict);
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, acceptance.Calls[0].Summary.Verdict, "the row is in review before the record is written");
            Assert.AreEqual(0, await LightLanes.Queue(runStore, sampleRate: 1.0).RederiveAsync(CancellationToken.None).ConfigureAwait(false),
                "the verified record is not superseded again");
        }

        // The Queen writes outcome.json before it seals the decision, so a verified sealed decision
        // without outcome.json means the file was deleted: that is no way around the audit either.
        [TestMethod]
        public async Task LightLaneAudit_Rederive_DeletedOutcome_HintOnlyLightRun_IsServedReviewQueue()
        {
            // Arrange
            var (runStore, runId) = await RunSignedLightRunAsync().ConfigureAwait(false);
            var runDir = runStore.RunDirectory(runId);
            File.Delete(Path.Combine(runDir, "outcome.json"));
            File.Delete(Path.Combine(runDir, RunStore.OutcomeSignatureFileName));
            var restarted = LightLanes.Queue(runStore);

            // Act
            var rederived = await restarted.RederiveAsync(CancellationToken.None).ConfigureAwait(false);
            var served = await ServedAcceptance.ReadAsync(runStore, runId, recorded: null, runCreatedAt: null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, rederived, "nothing is queued for the judge");
            Assert.IsFalse(restarted.TryDequeue(out _));
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, served.Decision.Verdict);
            Assert.AreEqual("acc-policy-1.0+audit:" + LightLaneAuditor.OutcomeMissingReason, served.Decision.DecidedBy.PolicyVersion);
        }

        // An accepted decision whose seal does not verify is served for human review, so a
        // restart moves the run row off "accepted" too, not only the acceptance read.
        [TestMethod]
        public async Task LightLaneAudit_Rederive_RewrittenAcceptance_RecordsTheUnverifiedRowSummary()
        {
            // Arrange
            var (runStore, runId) = await RunSignedLightRunAsync().ConfigureAwait(false);
            var path = Path.Combine(runStore.RunDirectory(runId), "acceptance.json");
            var text = await File.ReadAllTextAsync(path).ConfigureAwait(false);
            await File.WriteAllTextAsync(path, text.Replace("\"attempt\": 1", "\"attempt\": 2", StringComparison.Ordinal)).ConfigureAwait(false);
            var acceptance = new RecordingAcceptanceRecorder();

            // Act
            var rederived = await LightLanes.Queue(runStore, sampleRate: 1.0, acceptance).RederiveAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, rederived, "an unverified decision is never used to derive an audit");
            var call = acceptance.Calls.Single(c => c.RunId == runId);
            Assert.AreEqual(RecordingAcceptanceRecorder.Record, call.Op);
            Assert.AreEqual(new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.Unverified, true), call.Summary);
        }

        // The Queen records the row's verdict only after sealing acceptance.json, so a row with a
        // verdict and no acceptance.json means the file was deleted: the row moves to review.
        [TestMethod]
        public async Task LightLaneAudit_Rederive_DeletedAcceptance_RecordedRun_RecordsTheUnverifiedRowSummary()
        {
            // Arrange
            var acceptance = new RecordingAcceptanceRecorder();
            var (runStore, runId) = await RunSignedLightRunAsync(acceptance).ConfigureAwait(false);
            Assert.AreEqual(AcceptanceVerdict.Accepted, acceptance.Calls.Last(c => c.RunId == runId).Summary.Verdict, "precondition");
            File.Delete(Path.Combine(runStore.RunDirectory(runId), "acceptance.json"));

            // Act
            var rederived = await LightLanes.Queue(runStore, acceptance: acceptance).RederiveAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, rederived);
            var last = acceptance.Calls.Last(c => c.RunId == runId);
            Assert.AreEqual(RecordingAcceptanceRecorder.Record, last.Op);
            Assert.AreEqual(new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.Unverified, false), last.Summary);
        }

        // A run with no recorded verdict and no acceptance.json is mid-flight or was never decided.
        [TestMethod]
        public async Task LightLaneAudit_Rederive_NoAcceptance_UnrecordedRun_IsLeftAlone()
        {
            // Arrange
            var runStore = SignedLightLaneStore();
            var runId = Ulid.New();
            Directory.CreateDirectory(runStore.RunDirectory(runId));
            var acceptance = new RecordingAcceptanceRecorder();

            // Act
            var rederived = await LightLanes.Queue(runStore, acceptance: acceptance).RederiveAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, rederived);
            Assert.AreEqual(0, acceptance.Calls.Count);
        }

        // A Full-lane run whose sealed decision proves L2 ran needs no Light-lane audit, outcome or not.
        [TestMethod]
        public async Task LightLaneAudit_Rederive_UnreadableOutcome_FullLaneRun_WritesNoAudit()
        {
            // Arrange
            var runStore = SignedLightLaneStore();
            var queen = BuildQueen(
                new FakeModelGateway(Respond), runStore, new ThrowingMemoryRecall(isArmed: false),
                riskHints: new FixedRiskHint(null), lightLaneEnabled: true, audits: LightLanes.Queue(runStore));
            var runId = Ulid.New();
            var outcome = await queen.RunAsync(runId, LightGoal(), _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(GovernanceLane.Full, outcome.Lane, "precondition");
            await File.WriteAllTextAsync(Path.Combine(runStore.RunDirectory(runId), "outcome.json"), "{ not json").ConfigureAwait(false);
            var restarted = LightLanes.Queue(runStore, sampleRate: 1.0);

            // Act
            var rederived = await restarted.RederiveAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, rederived);
            Assert.IsFalse(runStore.HasAcceptanceAudit(runId));
        }

        // As production wires it: the ledger chain and outcome.json are both signed.
        private RunStore SignedLightLaneStore()
            => new(_runsRoot, ChainSigner(), new HmacOutcomeSigner(ChainSigner()));

        private async Task<(RunStore Store, Ulid RunId)> RunSignedLightRunAsync(IRunAcceptanceRecorder acceptance = null)
        {
            var runStore = SignedLightLaneStore();
            var queen = BuildQueen(
                new FakeModelGateway(Respond), runStore, new ThrowingMemoryRecall(isArmed: false),
                riskHints: new FixedRiskHint(RiskClass.Low), lightLaneEnabled: true, audits: LightLanes.Queue(runStore, sampleRate: 1.0),
                acceptance: acceptance);
            var runId = Ulid.New();
            var outcome = await queen.RunAsync(runId, LightGoal(), _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(OutcomeResult.Success, outcome.Result, "precondition: " + outcome.CriticNotes);
            Assert.AreEqual(GovernanceLane.Light, outcome.Lane, "precondition");
            Assert.IsTrue(await runStore.VerifyOutcomeAsync(runId, CancellationToken.None).ConfigureAwait(false), "precondition: signed");
            return (runStore, runId);
        }
    }
}
