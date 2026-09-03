using System.Text.Json;
using AQueen.Types.Acceptance;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    // Round-trips the on-disk acceptance fixtures through deserialize -> serialize
    // -> deserialize -> serialize and proves the two serializations are byte-
    // identical, plus asserts the deserialized shape. Mirrors FixtureRoundTripTests.
    [TestClass]
    public class AcceptanceRoundTripTests
    {
        private static string LoadFixture(string name)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
            return File.ReadAllText(path);
        }

        [TestMethod]
        public void EvidenceBundle_DeserializesIntoExpectedShape()
        {
            var bundle = JsonSerializer.Deserialize<EvidenceBundle>(
                LoadFixture("evidence-bundle.json"), AQueenJson.Options);

            Assert.IsNotNull(bundle);
            Assert.AreEqual("1.0", bundle.SchemaVersion);
            Assert.AreEqual("task-001", bundle.TaskId);
            Assert.AreEqual("ide-ant", bundle.ProducedBy.AgentId);
            Assert.AreEqual("claude-sonnet", bundle.ProducedBy.Model);
            Assert.AreEqual(2, bundle.Artifacts.Count);
            Assert.AreEqual(ArtifactKind.Diff, bundle.Artifacts[0].Kind);
            Assert.AreEqual("text/x-diff", bundle.Artifacts[0].MediaType);
            Assert.AreEqual(ArtifactKind.File, bundle.Artifacts[1].Kind);
            Assert.IsNull(bundle.Artifacts[1].MediaType);
            Assert.AreEqual(1, bundle.CheckResults.Count);
            Assert.AreEqual(CheckType.Test, bundle.CheckResults[0].CheckType);
            Assert.AreEqual(GateStatus.Pass, bundle.CheckResults[0].Status);
            Assert.AreEqual(0, bundle.CheckResults[0].ExitCode);
            Assert.AreEqual(2, bundle.Claims.Count);
            Assert.AreEqual(87.5, bundle.Metrics["coveragePct"].GetDouble());
        }

        [TestMethod]
        public void EvidenceBundle_RoundTripsToStableJson()
        {
            var json = LoadFixture("evidence-bundle.json");
            var first = JsonSerializer.Deserialize<EvidenceBundle>(json, AQueenJson.Options);
            var firstJson = JsonSerializer.Serialize(first, AQueenJson.Options);
            var second = JsonSerializer.Deserialize<EvidenceBundle>(firstJson, AQueenJson.Options);
            var secondJson = JsonSerializer.Serialize(second, AQueenJson.Options);

            Assert.AreEqual(firstJson, secondJson);
        }

        [TestMethod]
        public void AcceptanceDecision_DeserializesIntoExpectedShape()
        {
            var decision = JsonSerializer.Deserialize<AcceptanceDecision>(
                LoadFixture("acceptance-decision.json"), AQueenJson.Options);

            Assert.IsNotNull(decision);
            Assert.AreEqual("dec-task-001-a1", decision.DecisionId);
            Assert.AreEqual(AcceptanceVerdict.Accepted, decision.Verdict);
            Assert.AreEqual(NextAction.EmitCompleted, decision.NextAction);
            Assert.AreEqual(GateStatus.Pass, decision.GateL1.Status);
            Assert.AreEqual(2, decision.GateL1.CriteriaTotal);
            Assert.AreEqual(2, decision.GateL1.CriteriaPassed);
            Assert.IsNotNull(decision.GateL2);
            Assert.AreEqual(GateL2Status.Pass, decision.GateL2.Status);
            Assert.AreEqual(0.95, decision.GateL2.Score);
            Assert.AreEqual(0.8, decision.GateL2.Threshold);
            Assert.IsFalse(decision.GateL2.HoldoutApplied);
            Assert.AreEqual(1, decision.GateL2.Judges.Count);
            Assert.AreEqual("critic-primary", decision.GateL2.Judges[0].JudgeId);
            Assert.IsTrue(decision.FalseCompletionGuard.BornVerified);
            Assert.IsTrue(decision.FalseCompletionGuard.EvidencePresent);
            Assert.AreEqual("critic", decision.DecidedBy.Component);
            Assert.IsTrue(decision.DecidedBy.DeterministicDecision);
            Assert.AreEqual("acc-policy-1.0", decision.DecidedBy.PolicyVersion);
            Assert.IsNull(decision.LedgerEventRef);
        }

        [TestMethod]
        public void AcceptanceDecision_RoundTripsToStableJson()
        {
            var json = LoadFixture("acceptance-decision.json");
            var first = JsonSerializer.Deserialize<AcceptanceDecision>(json, AQueenJson.Options);
            var firstJson = JsonSerializer.Serialize(first, AQueenJson.Options);
            var second = JsonSerializer.Deserialize<AcceptanceDecision>(firstJson, AQueenJson.Options);
            var secondJson = JsonSerializer.Serialize(second, AQueenJson.Options);

            Assert.AreEqual(firstJson, secondJson);
        }

        [TestMethod]
        public void AcceptanceDecision_FixtureIsBornVerifiedConsistent()
        {
            var decision = JsonSerializer.Deserialize<AcceptanceDecision>(
                LoadFixture("acceptance-decision.json"), AQueenJson.Options);

            var violations = AcceptanceDecisionValidator.Validate(decision);
            Assert.AreEqual(0, violations.Count,
                "fixture must satisfy born-verified invariants: " + string.Join("; ", violations));
        }
    }
}
