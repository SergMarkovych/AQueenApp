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
            var audits = LightLanes.Queue(sampleRate: 1.0);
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
            var audits = LightLanes.Queue(sampleRate: 1.0);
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
            await Assert.ThrowsExactlyAsync<IOException>(
                () => auditor.AuditAsync(request, CancellationToken.None)).ConfigureAwait(false);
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

        [TestMethod]
        public void LightLaneAuditQueue_SamplesAboutTheConfiguredRate_Deterministically()
        {
            // Arrange
            var ids = Enumerable.Range(0, 2000).Select(_ => Ulid.New()).ToList();

            // Act
            var sampled = ids.Count(id => LightLaneAuditQueue.IsSampled(id, 0.2));

            // Assert
            Assert.IsTrue(sampled is > 300 and < 500, $"expected about 20% of 2000; got {sampled}");
            Assert.IsTrue(ids.All(id => LightLaneAuditQueue.IsSampled(id, 0.2) == LightLaneAuditQueue.IsSampled(id, 0.2)));
            Assert.IsFalse(ids.Any(id => LightLaneAuditQueue.IsSampled(id, 0)));
            Assert.IsFalse(ids.Any(id => LightLaneAuditQueue.IsSampled(id, double.NaN)));
            Assert.IsTrue(ids.All(id => LightLaneAuditQueue.IsSampled(id, 1)));
            Assert.AreEqual(0.2, new AcceptancePolicy().SampleRate, "owner decision 4");
        }

        private string LightGoal() => $"Make all tests in {_fixtureDir} pass without modifying test files.";

        private static ILedgerChainSigner ChainSigner()
            => new HmacLedgerChainSigner(new FixedSecretProvider(HmacLedgerChainSigner.KeyName, "light-lane-test-key"));

        private async Task<(RunStore Store, Ulid RunId, LightLaneAuditRequest Request)> RunSampledLightRunAsync()
        {
            var runStore = new RunStore(_runsRoot, ChainSigner());
            var audits = LightLanes.Queue(sampleRate: 1.0);
            var queen = BuildQueen(
                new FakeModelGateway(Respond), runStore, new ThrowingMemoryRecall(isArmed: false),
                riskHints: new FixedRiskHint(RiskClass.Low), lightLaneEnabled: true, audits: audits);
            var runId = Ulid.New();
            var outcome = await queen.RunAsync(runId, LightGoal(), _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(OutcomeResult.Success, outcome.Result, "precondition: " + outcome.CriticNotes);
            Assert.IsTrue(audits.TryDequeue(out var request), "precondition: the run was queued for audit");
            return (runStore, runId, request);
        }

        private static LightLaneAuditor Auditor(RunStore runStore, double score, List<string> calls)
        {
            var gateway = new FakeModelGateway(req =>
            {
                calls.Add(req.CallerActorId);
                return ToolUseResponse(
                    "call-assessment", "submit_assessment",
                    new JsonObject { ["score"] = score, ["rationale"] = "audit judge" }, "audit");
            });
            return new LightLaneAuditor(
                new Critic(gateway), runStore, Options.Create(new AcceptancePolicy()), NullLogger<LightLaneAuditor>.Instance);
        }

        private static async Task<(AcceptanceDecision Decision, JsonObject Json)> ReadAcceptanceAsync(RunStore runStore, Ulid runId)
        {
            var text = await File.ReadAllTextAsync(Path.Combine(runStore.RunDirectory(runId), "acceptance.json")).ConfigureAwait(false);
            return (JsonSerializer.Deserialize<AcceptanceDecision>(text, AQueenJson.Options), JsonNode.Parse(text)!.AsObject());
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
