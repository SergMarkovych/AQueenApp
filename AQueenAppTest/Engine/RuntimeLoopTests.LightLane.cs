using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Memory;
using AQueen.Types.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ADR-0023 Phase 2: the Light lane behind its off-by-default switch, through the real Queen.
    public partial class RuntimeLoopTests
    {
        [TestMethod]
        public async Task Queen_RunAsync_LightSwitchOn_LowHint_ExecutesLight_AndRecordsL2SkippedByLane()
        {
            // Arrange
            var calls = new List<string>();
            var gateway = new FakeModelGateway(req =>
            {
                calls.Add(req.CallerActorId);
                return Respond(req);
            });
            var ant = new LaneRecordingAnt(PlainSuccess());
            var runStore = new RunStore(_runsRoot);
            var queen = BuildQueen(
                gateway, runStore, new ThrowingMemoryRecall(isArmed: false), ant,
                riskHints: new FixedRiskHint(RiskClass.Low), lightLaneEnabled: true);
            var runId = Ulid.New();

            // Act
            var outcome = await queen.RunAsync(runId, LightGoal(), _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var (decision, json) = await ReadAcceptanceAsync(runStore, runId).ConfigureAwait(false);
            Assert.AreEqual(GovernanceLane.Light, outcome.Lane);
            Assert.AreEqual(GovernanceLane.Light, ant.SeenLane, "the ant executes the Light lane");
            Assert.AreEqual(0, calls.Count, "no LLM judgment layer runs: " + string.Join(", ", calls));
            Assert.AreEqual(GateL2Status.Skipped, decision.GateL2.Status);
            Assert.AreEqual(GateL2SkipReason.Lane, decision.GateL2.SkippedBy);
            Assert.IsNull(decision.GateL2.Score);
            Assert.IsNull(decision.GateL2.Judges);
            Assert.AreEqual("acc-policy-1.0+lane.light", decision.DecidedBy.PolicyVersion);
            Assert.AreEqual("skipped", json["gateL2"]?["status"]?.GetValue<string>());
            Assert.AreEqual("lane", json["gateL2"]?["skippedBy"]?.GetValue<string>());
            Assert.IsFalse(json["gateL2"]!.AsObject().ContainsKey("score"), "a skipped judge records no score");
            StringAssert.Contains(outcome.CriticNotes, "L2 judge skipped by lane (Light)");
            Assert.AreEqual(AcceptanceVerdict.Rejected, decision.Verdict, "no diff, so no evidence: never accepted");
            Assert.AreEqual(0, AcceptanceDecisionValidator.Validate(decision).Count);
        }

        [TestMethod]
        [DataRow("none")]
        [DataRow("medium")]
        [DataRow("high")]
        public async Task Queen_RunAsync_LightSwitchOn_NotLowRisk_ExecutesFull_WithTheJudge(string hintName)
        {
            // Arrange
            RiskClass? hint = hintName == "none" ? null : Enum.Parse<RiskClass>(hintName, ignoreCase: true);
            var criticCalls = 0;
            var gateway = new FakeModelGateway(req =>
            {
                if (string.Equals(req.CallerActorId, "critic", StringComparison.Ordinal))
                {
                    criticCalls++;
                }
                return Respond(req);
            });
            var ant = new LaneRecordingAnt(PlainSuccess());
            var runStore = new RunStore(_runsRoot);
            var queen = BuildQueen(
                gateway, runStore, new ThrowingMemoryRecall(isArmed: false), ant,
                riskHints: new FixedRiskHint(hint), lightLaneEnabled: true);
            var runId = Ulid.New();

            // Act
            var outcome = await queen.RunAsync(runId, LightGoal(), _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var (decision, _) = await ReadAcceptanceAsync(runStore, runId).ConfigureAwait(false);
            Assert.AreEqual(GovernanceLane.Full, outcome.Lane, hintName);
            Assert.AreEqual(GovernanceLane.Full, ant.SeenLane, hintName);
            Assert.IsTrue(criticCalls > 0, "the L2 judge runs on the Full lane");
            Assert.AreEqual(GateL2Status.Pass, decision.GateL2.Status);
            Assert.IsNull(decision.GateL2.SkippedBy);
            Assert.AreEqual("acc-policy-1.0", decision.DecidedBy.PolicyVersion);
        }

        [TestMethod]
        [DataRow("none")]
        [DataRow("low")]
        [DataRow("medium")]
        [DataRow("high")]
        public async Task Queen_RunAsync_LightSwitchOff_ExecutesFullForEveryHint(string hintName)
        {
            // Arrange
            RiskClass? hint = hintName == "none" ? null : Enum.Parse<RiskClass>(hintName, ignoreCase: true);
            var ant = new LaneRecordingAnt(PlainSuccess());
            var runStore = new RunStore(_runsRoot);
            var audits = LightLanes.Queue(runStore, sampleRate: 1.0);
            var queen = BuildQueen(
                new FakeModelGateway(Respond), runStore, new ThrowingMemoryRecall(isArmed: false), ant,
                riskHints: new FixedRiskHint(hint), lightLaneEnabled: false, audits: audits);
            var runId = Ulid.New();

            // Act
            var outcome = await queen.RunAsync(runId, LightGoal(), _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var (decision, json) = await ReadAcceptanceAsync(runStore, runId).ConfigureAwait(false);
            Assert.AreEqual(GovernanceLane.Full, outcome.Lane, hintName);
            Assert.AreEqual(GovernanceLane.Full, ant.SeenLane, hintName);
            Assert.AreEqual(GateL2Status.Pass, decision.GateL2.Status);
            Assert.IsFalse(json["gateL2"]!.AsObject().ContainsKey("skippedBy"), "the Full-lane record is unchanged");
            Assert.IsFalse(audits.TryDequeue(out _), "a Full-lane run is never audited post hoc");
        }

        // D4 never-skip: a claimed done whose criteria fail still ends Failure on Light, and
        // the skipped judge never reads as a pass.
        [TestMethod]
        public async Task Queen_RunAsync_LightLane_ClaimedDoneWithFailingCriteria_EndsFailure()
        {
            // Arrange
            var ant = new LaneRecordingAnt(new AntRunResult(
                OutcomeResult.Success, 1, 0, FakeUsage(), [new CriterionResult("tests-pass", CriterionStatus.Fail)], [], null));
            var runStore = new RunStore(_runsRoot);
            var queen = BuildQueen(
                new FakeModelGateway(Respond), runStore, new ThrowingMemoryRecall(isArmed: false), ant,
                riskHints: new FixedRiskHint(RiskClass.Low), lightLaneEnabled: true);
            var runId = Ulid.New();

            // Act
            var outcome = await queen.RunAsync(runId, LightGoal(), _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var (decision, _) = await ReadAcceptanceAsync(runStore, runId).ConfigureAwait(false);
            Assert.AreEqual(GovernanceLane.Light, outcome.Lane);
            Assert.AreEqual(OutcomeResult.Failure, outcome.Result);
            Assert.AreEqual(CriticVerdict.Fail, outcome.CriticVerdict);
            Assert.AreEqual(GateStatus.Fail, decision.GateL1.Status);
            Assert.AreEqual(GateL2Status.Skipped, decision.GateL2.Status);
            Assert.AreNotEqual(AcceptanceVerdict.Accepted, decision.Verdict);
        }

        // The real loop on Light: L2, the SemanticGrader and Gate-1 make no call; the
        // deterministic spine (criteria, evidence, chained ledger, sealed decision) holds,
        // and the accepted run is queued for the post-hoc audit.
        [TestMethod]
        public async Task Queen_RunAsync_LightLane_RealLoop_KeepsTheDeterministicSpine_AndQueuesTheAudit()
        {
            // Arrange
            var calls = new List<string>();
            var gateway = new FakeModelGateway(req =>
            {
                calls.Add(req.CallerActorId);
                return Respond(req);
            });
            var runStore = new RunStore(_runsRoot, ChainSigner());
            var audits = LightLanes.Queue(runStore, sampleRate: 1.0);
            var queen = BuildQueen(
                gateway, runStore, new ThrowingMemoryRecall(isArmed: false),
                riskHints: new FixedRiskHint(RiskClass.Low), lightLaneEnabled: true, audits: audits);
            var runId = Ulid.New();

            // Act
            var outcome = await queen.RunAsync(runId, LightGoal(), _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var (decision, _) = await ReadAcceptanceAsync(runStore, runId).ConfigureAwait(false);
            var ledger = await runStore.ReadLedgerAsync(runId, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(OutcomeResult.Success, outcome.Result, outcome.CriticNotes);
            Assert.AreEqual(GovernanceLane.Light, outcome.Lane);
            Assert.IsNull(outcome.SemanticGrade, "the SemanticGrader is skipped on Light");
            CollectionAssert.DoesNotContain(calls, "critic");
            CollectionAssert.DoesNotContain(calls, "semantic-grader");
            CollectionAssert.DoesNotContain(calls, "gate1");
            Assert.IsTrue(ledger.Count >= 2 && ledger.All(e => e.EntryHmac is not null), "the ledger chain verifies");
            Assert.AreEqual(AcceptanceVerdict.Accepted, decision.Verdict);
            Assert.AreEqual(GateStatus.Pass, decision.GateL1.Status);
            Assert.IsTrue(decision.FalseCompletionGuard.EvidencePresent);
            Assert.AreEqual(GateL2Status.Skipped, decision.GateL2.Status);
            Assert.IsNotNull(decision.LedgerEventRef, "the decision is sealed into the chain");
            Assert.AreEqual(0, AcceptanceDecisionValidator.Validate(decision).Count);
            Assert.IsTrue(audits.TryDequeue(out var request), "an accepted, sampled Light run is queued for audit");
            Assert.AreEqual(runId, request.RunId);
            Assert.AreEqual(decision.LedgerEventRef, request.Decision.LedgerEventRef);
        }

        // D5: the audit appends a record; a finding (L2 fail on the L1 pass) supersedes the
        // sealed decision into ReviewQueue without touching acceptance.json.
        [TestMethod]
        public async Task LightLaneAudit_Finding_AppendsSupersedingReviewQueueRecord_SealedDecisionUntouched()
        {
            // Arrange
            var (runStore, runId, request) = await RunSampledLightRunAsync().ConfigureAwait(false);
            var acceptancePath = Path.Combine(runStore.RunDirectory(runId), "acceptance.json");
            var sealedBytes = await File.ReadAllBytesAsync(acceptancePath).ConfigureAwait(false);
            var auditCalls = new List<string>();
            var auditor = Auditor(runStore, score: 0.1, auditCalls);

            // Act
            var record = await auditor.AuditAsync(request, CancellationToken.None).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(new[] { "critic-audit" }, auditCalls);
            Assert.IsTrue(record.Finding);
            Assert.AreEqual(GateL2Status.Fail, record.GateL2.Status);
            Assert.AreEqual(request.Decision.DecisionId, record.AuditsDecisionId);
            Assert.AreEqual(request.Decision.LedgerEventRef, record.AuditsLedgerEventRef);
            Assert.IsNotNull(record.LedgerEventRef, "the audit record is chained to the decision it audits");
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, record.Decision.Verdict);
            Assert.AreEqual(NextAction.EscalateHuman, record.Decision.NextAction);
            Assert.AreEqual(GateStatus.Pass, record.Decision.GateL1.Status);
            Assert.AreEqual(0, AcceptanceDecisionValidator.Validate(record.Decision).Count);
            CollectionAssert.AreEqual(sealedBytes, await File.ReadAllBytesAsync(acceptancePath).ConfigureAwait(false));
            var persisted = JsonSerializer.Deserialize<AcceptanceAuditRecord>(
                await File.ReadAllTextAsync(Path.Combine(runStore.RunDirectory(runId), RunStore.AcceptanceAuditFileName)).ConfigureAwait(false),
                AQueenJson.Options);
            Assert.AreEqual(record.LedgerEventRef, persisted.LedgerEventRef);
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, persisted.Decision.Verdict);
            var auditPath = Path.Combine(runStore.RunDirectory(runId), RunStore.AcceptanceAuditFileName);
            var auditBytes = await File.ReadAllBytesAsync(auditPath).ConfigureAwait(false);
            var again = await auditor.AuditAsync(request, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(record.LedgerEventRef, again.LedgerEventRef, "a verified record means the audit already ran");
            CollectionAssert.AreEqual(auditBytes, await File.ReadAllBytesAsync(auditPath).ConfigureAwait(false), "never rewritten");
            Assert.AreEqual(1, auditCalls.Count, "no second judge call");
        }

        [TestMethod]
        public async Task LightLaneAudit_Agreement_AppendsRecordWithoutSuperseding()
        {
            // Arrange
            var (runStore, _, request) = await RunSampledLightRunAsync().ConfigureAwait(false);
            var auditor = Auditor(runStore, score: 0.95, []);

            // Act
            var record = await auditor.AuditAsync(request, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(record.Finding);
            Assert.AreEqual(GateL2Status.Pass, record.GateL2.Status);
            Assert.IsNull(record.Decision);
        }

        // AB#839: the run list reads the verdict from the run row. The Queen records it right
        // after sealing the decision.
        [TestMethod]
        public async Task Queen_LightRun_Accepted_RecordsTheAcceptanceSummary()
        {
            // Arrange
            var acceptance = new RecordingAcceptanceRecorder();

            // Act
            var (_, runId, _) = await RunSampledLightRunAsync(acceptance).ConfigureAwait(false);

            // Assert
            var call = acceptance.Calls.Single();
            Assert.AreEqual(RecordingAcceptanceRecorder.Record, call.Op);
            Assert.AreEqual(runId, call.RunId);
            Assert.AreEqual(new RunAcceptanceSummary(AcceptanceVerdict.Accepted, RunAcceptanceReasons.Passed, true), call.Summary);
        }

        // AB#839: a finding supersedes the verdict the run API serves, so the row follows it.
        // AB#880: it moves to review before the record is written, so a crash between the two
        // leaves it in review, never empty for the startup reconcile to refill as "accepted".
        [TestMethod]
        public async Task LightLaneAudit_Finding_RecordsTheReviewQueueSummaryBeforeAndAfterTheWrite()
        {
            // Arrange
            var (runStore, runId, request) = await RunSampledLightRunAsync().ConfigureAwait(false);
            var acceptance = new RecordingAcceptanceRecorder();

            // Act
            await Auditor(runStore, score: 0.1, [], acceptance).AuditAsync(request, CancellationToken.None).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(
                new[] { RecordingAcceptanceRecorder.Record, RecordingAcceptanceRecorder.Record },
                acceptance.Calls.Select(c => c.Op).ToList());
            Assert.IsTrue(acceptance.Calls.All(c => c.RunId == runId));
            Assert.AreEqual(
                new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.AuditFinding, true),
                acceptance.Calls[1].Summary);
            Assert.AreEqual(acceptance.Calls[1].Summary, acceptance.Calls[0].Summary, "the row is in review before the record is written");
        }

        [TestMethod]
        public async Task LightLaneAudit_Agreement_LeavesTheSummaryAlone()
        {
            // Arrange
            var (runStore, _, request) = await RunSampledLightRunAsync().ConfigureAwait(false);
            var acceptance = new RecordingAcceptanceRecorder();

            // Act
            await Auditor(runStore, score: 0.95, [], acceptance).AuditAsync(request, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, acceptance.Calls.Count);
        }

        // AB#839: an audit that already ran (a restart after its write, before the row was set)
        // records the verdict the run API serves instead of leaving the row cleared.
        [TestMethod]
        public async Task LightLaneAudit_AlreadyAudited_RecordsTheServedSummary()
        {
            // Arrange
            var (runStore, runId, request) = await RunSampledLightRunAsync().ConfigureAwait(false);
            await Auditor(runStore, score: 0.1, []).AuditAsync(request, CancellationToken.None).ConfigureAwait(false);
            var acceptance = new RecordingAcceptanceRecorder();

            // Act
            await Auditor(runStore, score: 0.1, [], acceptance).AuditAsync(request, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var call = acceptance.Calls.Single();
            Assert.AreEqual(RecordingAcceptanceRecorder.Record, call.Op);
            Assert.AreEqual(runId, call.RunId);
            Assert.AreEqual(new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.AuditFinding, true), call.Summary);
        }

        [TestMethod]
        public async Task LightLaneAuditQueue_Rederive_VerifiedAudit_RecordsTheServedSummary()
        {
            // Arrange
            var (runStore, runId, request) = await RunSampledLightRunAsync().ConfigureAwait(false);
            await Auditor(runStore, score: 0.1, []).AuditAsync(request, CancellationToken.None).ConfigureAwait(false);
            var acceptance = new RecordingAcceptanceRecorder();
            var restarted = LightLanes.Queue(runStore, sampleRate: 1.0, acceptance);

            // Act
            var rederived = await restarted.RederiveAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, rederived, "a verified audit is not run again");
            var call = acceptance.Calls.Single(c => c.RunId == runId);
            Assert.AreEqual(new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.AuditFinding, true), call.Summary);
        }

        // AB#839: the run API honours a finding only when it verifies against the sealed
        // decision. One that does not (no chain signer here) leaves the sealed verdict, so
        // the row goes back to it.
        [TestMethod]
        public async Task LightLaneAudit_FindingThatDoesNotVerify_RestoresTheSealedSummary()
        {
            // Arrange
            var (_, _, request) = await RunSampledLightRunAsync().ConfigureAwait(false);
            var unsigned = new RunStore(_runsRoot);
            var acceptance = new RecordingAcceptanceRecorder();

            // Act
            await Auditor(unsigned, score: 0.1, [], acceptance).AuditAsync(request, CancellationToken.None).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(
                new[] { RecordingAcceptanceRecorder.Record, RecordingAcceptanceRecorder.Record },
                acceptance.Calls.Select(c => c.Op).ToList());
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, acceptance.Calls[0].Summary.Verdict, "the row is in review before the record is written");
            Assert.AreEqual(RunAcceptanceSummary.From(request.Decision), acceptance.Calls[1].Summary);
        }

        // Should-fix 3: the sample is keyed by the server secret (an HMAC derived from the
        // ledger key), so run code cannot compute whether its run will be audited.
        [TestMethod]
        public async Task LightLaneAuditQueue_Sampling_IsKeyed_AtAboutTheConfiguredRate()
        {
            // Arrange
            var ids = Enumerable.Range(0, 2000).Select(_ => Ulid.New()).ToList();
            var keyA = LightLanes.Signer("key-a");
            var keyB = LightLanes.Signer("key-b");

            // Act
            var sampledA = await SampledAsync(keyA, ids, 0.2).ConfigureAwait(false);
            var sampledAgain = await SampledAsync(keyA, ids, 0.2).ConfigureAwait(false);
            var sampledB = await SampledAsync(keyB, ids, 0.2).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(sampledA.Count is > 300 and < 500, $"expected about 20% of 2000; got {sampledA.Count}");
            CollectionAssert.AreEqual(sampledA, sampledAgain, "deterministic for one key");
            CollectionAssert.AreNotEqual(sampledA, sampledB, "a different key samples a different set");
            Assert.AreEqual(0, (await SampledAsync(keyA, ids, 0).ConfigureAwait(false)).Count);
            Assert.AreEqual(0, (await SampledAsync(keyA, ids, double.NaN).ConfigureAwait(false)).Count);
            Assert.AreEqual(ids.Count, (await SampledAsync(keyA, ids, 1).ConfigureAwait(false)).Count);
            Assert.AreEqual(0.2, new AcceptancePolicy().SampleRate, "owner decision 4");
        }

        // Should-fix 3 / critic (c): nothing in the run tree marks a run as sampled, so a run
        // cannot learn its sample or dodge it by deleting a file. A restart re-derives every due
        // audit from the run tree with the keyed sample.
        [TestMethod]
        public async Task LightLaneAudit_MarkerDeletedAndRestart_TheAuditStillHappens()
        {
            // Arrange
            var (runStore, runId, _) = await RunSampledLightRunAsync().ConfigureAwait(false);
            var runDir = runStore.RunDirectory(runId);
            foreach (var marker in Directory.EnumerateFiles(runDir, "*pending*"))
            {
                File.Delete(marker);
            }
            var restarted = LightLanes.Queue(runStore, sampleRate: 1.0);

            // Act
            var rederived = await restarted.RederiveAsync(CancellationToken.None).ConfigureAwait(false);
            var dequeued = restarted.TryDequeue(out var request);
            var record = await Auditor(runStore, score: 0.1, []).AuditAsync(request, CancellationToken.None).ConfigureAwait(false);
            var afterAudit = await LightLanes.Queue(runStore, sampleRate: 1.0).RederiveAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, rederived);
            Assert.IsTrue(dequeued);
            Assert.AreEqual(runId, request.RunId);
            Assert.IsTrue(record.Finding, "the re-derived audit judges the run");
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, record.Decision.Verdict);
            Assert.AreEqual(0, afterAudit, "a run with a verified audit record is not audited again");
        }

        // Only a corroborated Low (owner decision 2026-10-27) can go unsampled, so the double stands in for it.
        [TestMethod]
        public async Task LightLaneAudit_SampledAndUnsampledRuns_LeaveTheSameRunTree()
        {
            // Arrange
            var (sampledStore, sampledId, _) = await RunSampledLightRunAsync().ConfigureAwait(false);
            await File.WriteAllTextAsync(_calculatorPath, _originalCalculator).ConfigureAwait(false);
            var unsampledStore = SignedLightLaneStore();
            var unsampledAudits = LightLanes.Queue(unsampledStore, sampleRate: 0, corroboration: Corroborated);
            var queen = BuildQueen(
                new FakeModelGateway(Respond), unsampledStore, new ThrowingMemoryRecall(isArmed: false),
                riskHints: new FixedRiskHint(RiskClass.Low), lightLaneEnabled: true, audits: unsampledAudits);
            var unsampledId = Ulid.New();

            // Act
            var outcome = await queen.RunAsync(unsampledId, LightGoal(), _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);
            var restartedUnsampled = await LightLanes.Queue(unsampledStore, sampleRate: 0, corroboration: Corroborated).RederiveAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(OutcomeResult.Success, outcome.Result, outcome.CriticNotes);
            Assert.IsFalse(unsampledAudits.TryDequeue(out _), "precondition: not sampled");
            CollectionAssert.AreEquivalent(FileNames(sampledStore, sampledId), FileNames(unsampledStore, unsampledId),
                "the run tree does not reveal the sample");
            Assert.AreEqual(0, restartedUnsampled, "an unsampled run is not audited on restart");
        }

        [TestMethod]
        public async Task LightLaneAudit_Restart_RewrittenAcceptance_IsNotTrusted()
        {
            // Arrange: run code rewrites the sealed decision after the run.
            var (runStore, runId, _) = await RunSampledLightRunAsync().ConfigureAwait(false);
            var path = Path.Combine(runStore.RunDirectory(runId), "acceptance.json");
            var text = await File.ReadAllTextAsync(path).ConfigureAwait(false);
            await File.WriteAllTextAsync(path, text.Replace("\"attempt\": 1", "\"attempt\": 2", StringComparison.Ordinal)).ConfigureAwait(false);

            // Act
            var rederived = await LightLanes.Queue(runStore, sampleRate: 1.0).RederiveAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, rederived, "a decision whose seal does not verify is never used to derive an audit");
        }

        // ADR-0023 owner decision 2026-10-27: the owner hint is the only route to Low, so no
        // signal corroborates a Light run's Low today and every accepted Light run is due for the
        // audit at the default rate, whatever the keyed sample says.
        [TestMethod]
        public async Task LightLaneAuditQueue_HintOnlyLow_EveryRunIsDue_AtTheDefaultRate()
        {
            // Arrange
            var ids = Enumerable.Range(0, 500).Select(_ => Ulid.New()).ToList();
            var logger = new CapturingQueueLogger();
            var queue = LightLanes.Queue(new RunStore(_runsRoot, ChainSigner()), new AcceptancePolicy().SampleRate, logger: logger);
            var keyed = await SampledAsync(ChainSigner(), ids, new AcceptancePolicy().SampleRate).ConfigureAwait(false);

            // Act
            var due = new List<Ulid>();
            foreach (var id in ids)
            {
                if (await queue.IsDueAsync(id, null, CancellationToken.None).ConfigureAwait(false))
                {
                    due.Add(id);
                }
            }

            // Assert
            Assert.IsTrue(keyed.Count < ids.Count, "precondition: the keyed sample alone skips runs");
            CollectionAssert.AreEqual(ids, due, "every hint-only Low Light run is audited");
            Assert.AreEqual(ids.Count, logger.Messages.Count(m => m.Contains(LightLaneAuditQueue.OwnerHintOnlyReason, StringComparison.Ordinal)),
                "each forced audit logs its reason");
        }

        // The keyed sample stays for a future corroborating signal: once one corroborates the Low,
        // the default 20% keyed sample decides again.
        [TestMethod]
        public async Task LightLaneAuditQueue_CorroboratedLow_UsesTheKeyedDefaultSample()
        {
            // Arrange
            var ids = Enumerable.Range(0, 2000).Select(_ => Ulid.New()).ToList();
            var defaultRate = new AcceptancePolicy().SampleRate;
            var queue = LightLanes.Queue(new RunStore(_runsRoot, ChainSigner()), defaultRate, corroboration: Corroborated);

            // Act
            var due = new List<Ulid>();
            foreach (var id in ids)
            {
                if (await queue.IsDueAsync(id, null, CancellationToken.None).ConfigureAwait(false))
                {
                    due.Add(id);
                }
            }

            // Assert
            Assert.AreEqual(0.2, defaultRate, "owner decision 4: the default rate is unchanged");
            CollectionAssert.AreEqual(await SampledAsync(ChainSigner(), ids, defaultRate).ConfigureAwait(false), due);
            Assert.IsTrue(due.Count is > 300 and < 500, $"expected about 20% of 2000; got {due.Count}");
        }

        // The rule holds through a host kill: a hint-only Low run the keyed sample skips is
        // queued on submit, and a restart re-derives it until its audit record exists.
        [TestMethod]
        public async Task LightLaneAudit_HintOnlyLow_UnsampledByTheKey_IsQueued_AndRederivedOnRestart()
        {
            // Arrange
            var runStore = new RunStore(_runsRoot, ChainSigner());
            var audits = LightLanes.Queue(runStore);
            var queen = BuildQueen(
                new FakeModelGateway(Respond), runStore, new ThrowingMemoryRecall(isArmed: false),
                riskHints: new FixedRiskHint(RiskClass.Low), lightLaneEnabled: true, audits: audits);
            var runId = await UnsampledRunIdAsync(new AcceptancePolicy().SampleRate).ConfigureAwait(false);

            // Act
            var outcome = await queen.RunAsync(runId, LightGoal(), _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);
            var queuedOnSubmit = audits.TryDequeue(out _);
            var restarted = LightLanes.Queue(runStore);
            var rederived = await restarted.RederiveAsync(CancellationToken.None).ConfigureAwait(false);
            var dequeued = restarted.TryDequeue(out var request);

            // Assert
            Assert.AreEqual(OutcomeResult.Success, outcome.Result, outcome.CriticNotes);
            Assert.AreEqual(GovernanceLane.Light, outcome.Lane);
            Assert.IsTrue(queuedOnSubmit, "a hint-only Low run is audited although the key does not sample it");
            Assert.AreEqual(1, rederived, "the host kill before the audit does not drop it");
            Assert.IsTrue(dequeued);
            Assert.AreEqual(runId, request.RunId);
        }

        // The rule reaches Light runs only: a Full-lane run is not queued on submit or on restart.
        [TestMethod]
        public async Task LightLaneAudit_HintOnlyRule_FullLaneRun_IsNeverAudited()
        {
            // Arrange
            var runStore = new RunStore(_runsRoot, ChainSigner());
            var audits = LightLanes.Queue(runStore);
            var queen = BuildQueen(
                new FakeModelGateway(Respond), runStore, new ThrowingMemoryRecall(isArmed: false),
                riskHints: new FixedRiskHint(null), lightLaneEnabled: true, audits: audits);
            var runId = Ulid.New();

            // Act
            var outcome = await queen.RunAsync(runId, LightGoal(), _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);
            var rederived = await LightLanes.Queue(runStore).RederiveAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(GovernanceLane.Full, outcome.Lane);
            Assert.IsFalse(audits.TryDequeue(out _), "a Full-lane run is judged inline, never audited post hoc");
            Assert.AreEqual(0, rederived);
        }

        private static ILowRiskCorroboration Corroborated { get; } = new FixedCorroboration(true);

        private static async Task<Ulid> UnsampledRunIdAsync(double rate)
        {
            while (true)
            {
                var id = Ulid.New();
                if (!await LightLaneAuditQueue.IsSampledAsync(ChainSigner(), id, rate, CancellationToken.None).ConfigureAwait(false))
                {
                    return id;
                }
            }
        }

        private static string[] FileNames(RunStore store, Ulid runId)
            => Directory.EnumerateFiles(store.RunDirectory(runId)).Select(Path.GetFileName).ToArray();

        private static async Task<List<Ulid>> SampledAsync(ILedgerChainSigner signer, List<Ulid> ids, double rate)
        {
            var sampled = new List<Ulid>();
            foreach (var id in ids)
            {
                if (await LightLaneAuditQueue.IsSampledAsync(signer, id, rate, CancellationToken.None).ConfigureAwait(false))
                {
                    sampled.Add(id);
                }
            }
            return sampled;
        }

        // Should-fix 1: an escalated run's delegate edits bypass the Light floor, so an
        // escalated Light run is always reviewed on Full (the judge runs) and is not audited.
        [TestMethod]
        public async Task Queen_RunAsync_LightLane_EscalatedRun_IsReviewedOnFull()
        {
            // Arrange
            var criticCalls = 0;
            var gateway = new FakeModelGateway(req =>
            {
                if (string.Equals(req.CallerActorId, "critic", StringComparison.Ordinal))
                {
                    criticCalls++;
                }
                return Respond(req);
            });
            var ant = new LaneRecordingAnt(PlainSuccess() with { Escalated = true });
            var runStore = new RunStore(_runsRoot);
            var audits = LightLanes.Queue(runStore, sampleRate: 1.0);
            var queen = BuildQueen(
                gateway, runStore, new ThrowingMemoryRecall(isArmed: false), ant,
                riskHints: new FixedRiskHint(RiskClass.Low), lightLaneEnabled: true, audits: audits);
            var runId = Ulid.New();

            // Act
            var outcome = await queen.RunAsync(runId, LightGoal(), _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var (decision, _) = await ReadAcceptanceAsync(runStore, runId).ConfigureAwait(false);
            Assert.IsTrue(outcome.Escalated, "precondition");
            Assert.AreEqual(1, criticCalls, "the escalated run is judged");
            Assert.IsFalse(AcceptanceDecisionFactory.IsSkippedByLane(decision.GateL2));
            Assert.AreEqual(GateL2Status.Pass, decision.GateL2.Status);
            Assert.AreEqual("acc-policy-1.0+lane.light>full:escalated", decision.DecidedBy.PolicyVersion);
            Assert.IsFalse(audits.TryDequeue(out _), "a judged run needs no post-hoc audit");
        }

        // Should-fix 2: an acceptance-audit.json planted by run code before the audit is
        // tampering. The run is audited whatever the sample says, and the audit records a
        // superseding ReviewQueue decision even when the judge agrees.
        [TestMethod]
        public async Task Queen_RunAsync_LightLane_PlantedAuditFile_IsAudited_AndLandsInReviewQueue()
        {
            // Arrange
            var runStore = new RunStore(_runsRoot, ChainSigner());
            var audits = LightLanes.Queue(runStore, sampleRate: 0);
            var queen = BuildQueen(
                new FakeModelGateway(Respond), runStore, new ThrowingMemoryRecall(isArmed: false),
                riskHints: new FixedRiskHint(RiskClass.Low), lightLaneEnabled: true, audits: audits);
            var runId = Ulid.New();
            var runDir = runStore.RunDirectory(runId);
            Directory.CreateDirectory(runDir);
            await File.WriteAllTextAsync(Path.Combine(runDir, RunStore.AcceptanceAuditFileName), "{\"planted\":true}").ConfigureAwait(false);

            // Act
            var outcome = await queen.RunAsync(runId, LightGoal(), _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);
            var queued = audits.TryDequeue(out var request);
            var record = queued
                ? await Auditor(runStore, score: 0.95, []).AuditAsync(request, CancellationToken.None).ConfigureAwait(false)
                : null;

            // Assert
            Assert.AreEqual(OutcomeResult.Success, outcome.Result, outcome.CriticNotes);
            Assert.IsTrue(queued, "a planted audit file forces the audit, whatever the sample");
            Assert.IsTrue(record.Finding);
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, record.Decision.Verdict);
            Assert.AreEqual(NextAction.EscalateHuman, record.Decision.NextAction);
        }

        private string LightGoal() => $"Make all tests in {_fixtureDir} pass without modifying test files.";

        private static ILedgerChainSigner ChainSigner() => LightLanes.Signer();

        private async Task<(RunStore Store, Ulid RunId, LightLaneAuditRequest Request)> RunSampledLightRunAsync(IRunAcceptanceRecorder acceptance = null)
        {
            var runStore = SignedLightLaneStore();
            var audits = LightLanes.Queue(runStore, sampleRate: 1.0);
            var queen = BuildQueen(
                new FakeModelGateway(Respond), runStore, new ThrowingMemoryRecall(isArmed: false),
                riskHints: new FixedRiskHint(RiskClass.Low), lightLaneEnabled: true, audits: audits, acceptance: acceptance);
            var runId = Ulid.New();
            var outcome = await queen.RunAsync(runId, LightGoal(), _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(OutcomeResult.Success, outcome.Result, "precondition: " + outcome.CriticNotes);
            Assert.IsTrue(audits.TryDequeue(out var request), "precondition: the run was queued for audit");
            return (runStore, runId, request);
        }

        private static LightLaneAuditor Auditor(RunStore runStore, double score, List<string> calls, IRunAcceptanceRecorder acceptance = null)
        {
            var gateway = new FakeModelGateway(req =>
            {
                calls.Add(req.CallerActorId);
                return ToolUseResponse(
                    "call-assessment", "submit_assessment",
                    new JsonObject { ["score"] = score, ["rationale"] = "audit judge" }, "audit");
            });
            return new LightLaneAuditor(
                new Critic(gateway), runStore, acceptance ?? new RecordingAcceptanceRecorder(), Options.Create(new AcceptancePolicy()), NullLogger<LightLaneAuditor>.Instance);
        }

        private static async Task<(AcceptanceDecision Decision, JsonObject Json)> ReadAcceptanceAsync(RunStore runStore, Ulid runId)
        {
            var text = await File.ReadAllTextAsync(Path.Combine(runStore.RunDirectory(runId), "acceptance.json")).ConfigureAwait(false);
            return (JsonSerializer.Deserialize<AcceptanceDecision>(text, AQueenJson.Options), JsonNode.Parse(text)!.AsObject());
        }

        // A future corroborating signal (scorecard, positive compiler signal), fixed for the test.
        private sealed class FixedCorroboration(bool corroborated) : ILowRiskCorroboration
        {
            public Task<bool> IsCorroboratedAsync(Ulid runId, ExecutionContract contract, CancellationToken ct)
                => Task.FromResult(corroborated);
        }

        private sealed class CapturingQueueLogger : ILogger<LightLaneAuditQueue>
        {
            public List<string> Messages { get; } = [];

            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception exception,
                Func<TState, Exception, string> formatter)
                => Messages.Add(formatter(state, exception));
        }

        // Records the lane the Queen hands the ant, then returns a fixed result.
        private sealed class LaneRecordingAnt(AntRunResult result) : IExecutionAnt
        {
            public GovernanceLane? SeenLane { get; private set; }

            public Task<AntRunResult> RunAsync(ExecutionContract contract, RecallContext recall, CancellationToken ct)
                => throw new InvalidOperationException("the Queen passes the lane");

            public Task<AntRunResult> RunAsync(ExecutionContract contract, RecallContext recall, GovernanceLane lane, CancellationToken ct)
            {
                SeenLane = lane;
                return Task.FromResult(result);
            }
        }
    }
}
