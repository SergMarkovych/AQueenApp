using System.Text.Json;
using AQueen.Types.Acceptance;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    // Born-verified enforcement (AB#751): the factory cannot emit 'accepted' without
    // a passing L1 and evidence; strict deserialize rejects unknown fields; the
    // validator flags a hand-crafted accepted-with-L1-fail decision.
    [TestClass]
    public class AcceptanceBornVerifiedTests
    {
        private const string Ref =
            "sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

        private static GateL1Result L1(GateStatus status) =>
            new(status, 1, status == GateStatus.Pass ? 1 : 0, DateTimeOffset.UtcNow,
                status == GateStatus.Pass ? null : [new GateL1Failure("c1", "failed")]);

        private static GateL2Result L2Pass() =>
            new(GateL2Status.Pass, 0.95, 0.8, false, DateTimeOffset.UtcNow,
                Judges: [new JudgeScore("critic-primary", 0.95)]);

        private static AcceptanceDecision Create(GateStatus l1, bool evidencePresent, GateL2Result l2) =>
            AcceptanceDecisionFactory.Create(
                decisionId: "dec-1",
                taskId: "task-1",
                contractRef: Ref,
                evidenceRef: Ref,
                gateL1: L1(l1),
                gateL2: l2,
                evidencePresent: evidencePresent,
                requiresVerification: true,
                attempt: 1,
                maxAttempts: 4,
                policyVersion: "acc-policy-1.0",
                createdAt: DateTimeOffset.UtcNow);

        [TestMethod]
        public void Factory_L1Pass_EvidencePresent_L2Pass_Accepts()
        {
            var d = Create(GateStatus.Pass, evidencePresent: true, L2Pass());
            Assert.AreEqual(AcceptanceVerdict.Accepted, d.Verdict);
            Assert.AreEqual(NextAction.EmitCompleted, d.NextAction);
        }

        [TestMethod]
        public void Factory_RefusesAccepted_WhenL1Fails()
        {
            var d = Create(GateStatus.Fail, evidencePresent: true, L2Pass());
            Assert.AreNotEqual(AcceptanceVerdict.Accepted, d.Verdict);
            Assert.AreEqual(AcceptanceVerdict.Rejected, d.Verdict);
            Assert.AreEqual(NextAction.ReturnToProducer, d.NextAction);
        }

        [TestMethod]
        public void Factory_RefusesAccepted_WhenNoEvidence()
        {
            var d = Create(GateStatus.Pass, evidencePresent: false, L2Pass());
            Assert.AreNotEqual(AcceptanceVerdict.Accepted, d.Verdict);
            Assert.IsFalse(d.FalseCompletionGuard.EvidencePresent);
        }

        [TestMethod]
        public void Factory_RefusesAccepted_WhenL2Fails()
        {
            var l2Fail = new GateL2Result(GateL2Status.Fail, 0.4, 0.8, false, DateTimeOffset.UtcNow,
                Judges: [new JudgeScore("critic-primary", 0.4)]);
            var d = Create(GateStatus.Pass, evidencePresent: true, l2Fail);
            Assert.AreEqual(AcceptanceVerdict.Rejected, d.Verdict);
        }

        [TestMethod]
        public void Factory_LastAttemptRejection_BecomesReviewQueue_EscalateHuman()
        {
            var d = AcceptanceDecisionFactory.Create(
                "dec-1", "task-1", Ref, Ref, L1(GateStatus.Fail), L2Pass(),
                evidencePresent: true, requiresVerification: true,
                attempt: 4, maxAttempts: 4, policyVersion: "acc-policy-1.0",
                createdAt: DateTimeOffset.UtcNow);
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, d.Verdict);
            Assert.AreEqual(NextAction.EscalateHuman, d.NextAction);
        }

        [TestMethod]
        public void StrictDeserialize_RejectsUnknownField()
        {
            const string json = """
                {
                  "schemaVersion": "1.0",
                  "decisionId": "dec-1",
                  "taskId": "task-1",
                  "contractRef": "sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
                  "evidenceRef": "sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
                  "verdict": "accepted",
                  "attempt": 1,
                  "maxAttempts": 4,
                  "gateL1": { "status": "pass", "criteriaTotal": 1, "criteriaPassed": 1, "ranAt": "2026-06-30T12:00:00+00:00" },
                  "falseCompletionGuard": { "bornVerified": true, "evidencePresent": true },
                  "decidedBy": { "component": "critic", "deterministicDecision": true },
                  "nextAction": "emit_completed",
                  "createdAt": "2026-06-30T12:00:00+00:00",
                  "bogusUnknownField": 42
                }
                """;

            Assert.ThrowsExactly<JsonException>(() =>
                JsonSerializer.Deserialize<AcceptanceDecision>(json, AQueenJson.Options));
        }

        [TestMethod]
        public void Validator_FlagsHandCraftedAcceptedWithL1Fail()
        {
            // Bypass the factory to forge an inconsistent decision (as a tampered or
            // buggy producer might). The validator must catch it.
            var forged = new AcceptanceDecision(
                DecisionId: "dec-1",
                TaskId: "task-1",
                ContractRef: Ref,
                EvidenceRef: Ref,
                Verdict: AcceptanceVerdict.Accepted,
                Attempt: 1,
                MaxAttempts: 4,
                GateL1: L1(GateStatus.Fail),
                FalseCompletionGuard: new FalseCompletionGuard(EvidencePresent: true),
                DecidedBy: new DecidedBy("acc-policy-1.0"),
                NextAction: NextAction.EmitCompleted,
                CreatedAt: DateTimeOffset.UtcNow,
                GateL2: L2Pass());

            var violations = AcceptanceDecisionValidator.Validate(forged);
            Assert.IsTrue(violations.Count > 0);
            Assert.IsTrue(violations.Any(v => v.Contains("gateL1.status == pass", StringComparison.Ordinal)),
                "expected a born-verified L1 violation; got: " + string.Join("; ", violations));
        }

        [TestMethod]
        public void Validator_FlagsAcceptedWithoutEvidence()
        {
            var forged = new AcceptanceDecision(
                DecisionId: "dec-1",
                TaskId: "task-1",
                ContractRef: Ref,
                EvidenceRef: Ref,
                Verdict: AcceptanceVerdict.Accepted,
                Attempt: 1,
                MaxAttempts: 4,
                GateL1: L1(GateStatus.Pass),
                FalseCompletionGuard: new FalseCompletionGuard(EvidencePresent: false),
                DecidedBy: new DecidedBy("acc-policy-1.0"),
                NextAction: NextAction.EmitCompleted,
                CreatedAt: DateTimeOffset.UtcNow,
                GateL2: L2Pass());

            var violations = AcceptanceDecisionValidator.Validate(forged);
            Assert.IsTrue(violations.Any(v => v.Contains("evidencePresent == true", StringComparison.Ordinal)),
                "expected an evidence-present violation; got: " + string.Join("; ", violations));
        }

        // ADR-0023 D4: a lane skip is explicit, non-blocking, and never a pass.
        [TestMethod]
        public void Factory_LaneSkippedL2_L1Pass_Evidence_Accepts_WithoutAnL2Pass()
        {
            // Arrange
            var skipped = AcceptanceDecisionFactory.SkippedByLane(0.8, holdoutApplied: false, DateTimeOffset.UtcNow);

            // Act
            var d = Create(GateStatus.Pass, evidencePresent: true, skipped);

            // Assert
            Assert.AreEqual(AcceptanceVerdict.Accepted, d.Verdict);
            Assert.AreEqual(GateL2Status.Skipped, d.GateL2.Status);
            Assert.AreEqual(GateL2SkipReason.Lane, d.GateL2.SkippedBy);
            Assert.IsNull(d.GateL2.Score);
            Assert.AreEqual(0, AcceptanceDecisionValidator.Validate(d).Count);
        }

        [TestMethod]
        [DataRow(GateStatus.Fail, true)]
        [DataRow(GateStatus.Pass, false)]
        public void Factory_LaneSkippedL2_RefusesAccepted_WithoutL1PassAndEvidence(GateStatus l1, bool evidencePresent)
        {
            // Act
            var d = Create(l1, evidencePresent, AcceptanceDecisionFactory.SkippedByLane(0.8, false, DateTimeOffset.UtcNow));

            // Assert
            Assert.AreNotEqual(AcceptanceVerdict.Accepted, d.Verdict);
        }

        [TestMethod]
        public void Factory_SkippedL2WithoutALaneReason_Rejects()
        {
            // Arrange
            var unexplained = new GateL2Result(GateL2Status.Skipped, null, 0.8, false, DateTimeOffset.UtcNow);
            var scored = AcceptanceDecisionFactory.SkippedByLane(0.8, false, DateTimeOffset.UtcNow) with { Score = 0.95 };

            // Act + Assert
            Assert.AreEqual(AcceptanceVerdict.Rejected, Create(GateStatus.Pass, true, unexplained).Verdict);
            Assert.AreEqual(AcceptanceVerdict.Rejected, Create(GateStatus.Pass, true, scored).Verdict);
        }

        [TestMethod]
        public void LaneSkippedL2_SerializesAsSkipped_WithNoScore_AndRoundTrips()
        {
            // Arrange
            var d = Create(GateStatus.Pass, true, AcceptanceDecisionFactory.SkippedByLane(0.8, false, DateTimeOffset.UtcNow));

            // Act
            var json = JsonSerializer.Serialize(d, AQueenJson.Options);
            var back = JsonSerializer.Deserialize<AcceptanceDecision>(json, AQueenJson.Options);

            // Assert
            StringAssert.Contains(json, "\"status\":\"skipped\"");
            StringAssert.Contains(json, "\"skippedBy\":\"lane\"");
            Assert.IsFalse(json.Contains("\"score\"", StringComparison.Ordinal), json);
            Assert.AreEqual(GateL2SkipReason.Lane, back.GateL2.SkippedBy);
            Assert.AreEqual(GateL2Status.Skipped, back.GateL2.Status);
        }

        [TestMethod]
        public void Validator_FlagsAcceptedWithAnUnexplainedOrScoredSkip()
        {
            // Arrange
            var accepted = Create(GateStatus.Pass, true, L2Pass());
            var unexplained = accepted with { GateL2 = new GateL2Result(GateL2Status.Skipped, null, 0.8, false, DateTimeOffset.UtcNow) };
            var scored = accepted with { GateL2 = AcceptanceDecisionFactory.SkippedByLane(0.8, false, DateTimeOffset.UtcNow) with { Score = 0.9 } };
            var reasonOnPass = accepted with { GateL2 = L2Pass() with { SkippedBy = GateL2SkipReason.Lane } };

            // Act + Assert
            Assert.IsTrue(AcceptanceDecisionValidator.Validate(unexplained).Count > 0);
            Assert.IsTrue(AcceptanceDecisionValidator.Validate(scored).Any(v => v.Contains("no score", StringComparison.Ordinal)));
            Assert.IsTrue(AcceptanceDecisionValidator.Validate(reasonOnPass).Any(v => v.Contains("skippedBy", StringComparison.Ordinal)));
        }

        // ADR-0023 D5: an audit finding supersedes into ReviewQueue; an agreeing audit does not.
        [TestMethod]
        public void SupersedeOnAudit_L2FailOnAcceptedL1Pass_IsReviewQueue_OriginalUnchanged()
        {
            // Arrange
            var original = Create(GateStatus.Pass, true, AcceptanceDecisionFactory.SkippedByLane(0.8, false, DateTimeOffset.UtcNow)) with { LedgerEventRef = "hmac:sealed" };
            var auditFail = new GateL2Result(GateL2Status.Fail, 0.2, 0.8, false, DateTimeOffset.UtcNow, Judges: [new JudgeScore("critic-primary", 0.2)]);

            // Act
            var superseding = AcceptanceDecisionFactory.SupersedeOnAudit(original, auditFail, "acc-policy-1.0+audit", DateTimeOffset.UtcNow);

            // Assert
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, superseding.Verdict);
            Assert.AreEqual(NextAction.EscalateHuman, superseding.NextAction);
            Assert.AreEqual(auditFail, superseding.GateL2);
            Assert.AreEqual("dec-1-audit", superseding.DecisionId);
            Assert.IsNull(superseding.LedgerEventRef);
            Assert.AreEqual(0, AcceptanceDecisionValidator.Validate(superseding).Count);
            Assert.AreEqual(AcceptanceVerdict.Accepted, original.Verdict);
            Assert.AreEqual("hmac:sealed", original.LedgerEventRef);
        }

        [TestMethod]
        public void SupersedeOnAudit_AgreeingAudit_OrNotAccepted_IsNull()
        {
            // Arrange
            var accepted = Create(GateStatus.Pass, true, AcceptanceDecisionFactory.SkippedByLane(0.8, false, DateTimeOffset.UtcNow));
            var rejected = Create(GateStatus.Fail, true, AcceptanceDecisionFactory.SkippedByLane(0.8, false, DateTimeOffset.UtcNow));
            var auditFail = new GateL2Result(GateL2Status.Fail, 0.2, 0.8, false, DateTimeOffset.UtcNow);

            // Act + Assert
            Assert.IsNull(AcceptanceDecisionFactory.SupersedeOnAudit(accepted, L2Pass(), "v", DateTimeOffset.UtcNow));
            Assert.IsNull(AcceptanceDecisionFactory.SupersedeOnAudit(rejected, auditFail, "v", DateTimeOffset.UtcNow));
        }
    }
}
