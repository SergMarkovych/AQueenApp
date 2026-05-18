using System.Text.Json;
using AQueen.App.Engine.Deliberation;
using AQueen.Types;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#35: when ReferenceTestsRunner flips finalResult to Failure but the
    // Ant didn't emit FailureHandling (its own in-loop verification passed),
    // Queen synthesizes a FailureHandling so the Healer responds the same
    // way it does to Ant-detected failures. Per ADR-0010 mechanical-truth-
    // end-to-end.
    [TestClass]
    public class QueenSynthesizeFailureTests
    {
        [TestMethod]
        public void SynthesizeReferenceTestFailure_CarriesFailedCriterionIds()
        {
            var ledger = new List<ExecutionLedgerEntry>();
            var augmented = new List<CriterionResult>
            {
                new CriterionResult("tests-pass", CriterionStatus.Pass),
                new CriterionResult("ref-tests-negatives", CriterionStatus.Fail),
                new CriterionResult("ref-tests-edge-cases", CriterionStatus.Fail),
            };

            var failure = Queen.SynthesizeReferenceTestFailure(ledger, augmented);

            Assert.AreEqual(StopCondition.VerificationFailed, failure.StopCondition);
            Assert.AreEqual("queen", failure.EscalationTarget);
            Assert.IsTrue(failure.HealerCandidate);
            Assert.AreEqual("v1-reference-tests-failure", failure.CapturedObservedState.SchemaRef);

            // The payload must carry the failed criterion ids so the Healer
            // artifact has enough context to diagnose without reading other files.
            var payload = failure.CapturedObservedState.Payload;
            var failedCriteria = payload.GetProperty("failedCriteria").EnumerateArray()
                .Select(e => e.GetString())
                .ToList();
            CollectionAssert.Contains(failedCriteria, "ref-tests-negatives");
            CollectionAssert.Contains(failedCriteria, "ref-tests-edge-cases");
            Assert.AreEqual(2, failedCriteria.Count, "Only the failed criteria should appear; tests-pass is excluded");
        }

        [TestMethod]
        public void SynthesizeReferenceTestFailure_PropagatesLedgerEntryIds()
        {
            var ledger = new List<ExecutionLedgerEntry>
            {
                BuildLedgerEntry(),
                BuildLedgerEntry(),
                BuildLedgerEntry(),
            };
            var expectedRefs = ledger.Select(e => e.EntryId).ToList();
            var augmented = new List<CriterionResult>
            {
                new CriterionResult("ref-tests", CriterionStatus.Fail),
            };

            var failure = Queen.SynthesizeReferenceTestFailure(ledger, augmented);

            CollectionAssert.AreEqual(expectedRefs, failure.LedgerRefs.ToList(),
                "Ledger refs must preserve the agent's in-loop history for forensic recovery");
        }

        [TestMethod]
        public void SynthesizeReferenceTestFailure_EmptyLedger_ProducesValidShape()
        {
            // Edge case: agent ran but emitted zero ledger entries (extremely
            // short run). The synthesizer must still produce a FailureHandling
            // that the Healer + RunStore can serialize.
            var failure = Queen.SynthesizeReferenceTestFailure(
                ledger: [],
                augmentedCriteria: [new CriterionResult("ref-tests", CriterionStatus.Fail)]);

            Assert.AreEqual(0, failure.LedgerRefs.Count);
            Assert.AreEqual(0, failure.LastActions.Count);
            Assert.IsNull(failure.VerificationFailure);
            Assert.AreEqual(string.Empty, failure.EnvironmentSnapshotRef);
        }

        [TestMethod]
        public void SynthesizeReferenceTestFailure_SerializesAsValidJson()
        {
            // Regression: the FailureHandling must round-trip through
            // RunStore.WriteFailureArtifactAsync (which uses AQueenJson).
            // Verify it serializes without exceptions.
            var failure = Queen.SynthesizeReferenceTestFailure(
                ledger: [],
                augmentedCriteria: [new CriterionResult("ref-tests", CriterionStatus.Fail)]);

            var json = JsonSerializer.Serialize(failure);

            StringAssert.Contains(json, "verificationFailed");
            StringAssert.Contains(json, "ref-tests");
        }

        // AB#45: Queen promotes Failure→Success when the Ant's failure was
        // a criteria-evaluation artifact (CriteriaEvaluator.cs returns false
        // for any non-ExitCode / non-FileUnchanged check kind, so a
        // ReferenceTestsCheck in success criteria always causes AllPass to
        // return false even when the agent's edit was correct). Only the
        // VerificationFailed StopCondition is eligible for promotion;
        // genuine failures stand.
        [TestMethod]
        public void IsCriteriaDrivenFailure_VerificationFailedStopCondition_ReturnsTrue()
        {
            var fh = BuildFailureHandling(StopCondition.VerificationFailed);
            Assert.IsTrue(Queen.IsCriteriaDrivenFailure(fh));
        }

        [TestMethod]
        [DataRow(StopCondition.ContractViolated)]
        [DataRow(StopCondition.MaxStepsExceeded)]
        [DataRow(StopCondition.TimeoutExceeded)]
        [DataRow(StopCondition.TokenBudgetExceeded)]
        [DataRow(StopCondition.CostBudgetExceeded)]
        [DataRow(StopCondition.ModelError)]
        public void IsCriteriaDrivenFailure_OtherStopConditions_ReturnFalse(StopCondition cond)
        {
            // Genuine failure modes: the agent violated the contract, ran
            // out of budget, hit max steps, timed out, or the model
            // errored. Even if ref-tests subsequently pass against whatever
            // state the agent reached, these failures stand — they tell us
            // something the truth-source-passed signal does not erase.
            var fh = BuildFailureHandling(cond);
            Assert.IsFalse(Queen.IsCriteriaDrivenFailure(fh),
                $"StopCondition.{cond} must not be promotable to Success — genuine failure.");
        }

        [TestMethod]
        public void IsCriteriaDrivenFailure_NullFailureHandling_ReturnsFalse()
        {
            // Defensive: if Ant returned Failure without FailureHandling we
            // can't attribute the cause — conservatively do not promote.
            Assert.IsFalse(Queen.IsCriteriaDrivenFailure(null));
        }

        private static FailureHandling BuildFailureHandling(StopCondition cond)
        {
            var empty = JsonDocument.Parse("{}").RootElement;
            return new FailureHandling(
                StopCondition: cond,
                CapturedObservedState: new Observation("v1-ide-observation", empty),
                LastActions: [],
                VerificationFailure: null,
                EnvironmentSnapshotRef: string.Empty,
                LedgerRefs: [],
                EscalationTarget: "queen",
                HealerCandidate: true);
        }

        private static ExecutionLedgerEntry BuildLedgerEntry()
        {
            var empty = JsonDocument.Parse("{}").RootElement;
            var now = DateTimeOffset.UtcNow;
            return new ExecutionLedgerEntry(
                EntryId: Ulid.New(),
                RunId: Ulid.New(),
                TaskId: Ulid.New(),
                ContractId: Ulid.New(),
                StepNumber: 1,
                ActorId: "ide-ant",
                ObservedState: new Observation("v1-ide-observation", empty),
                Interpretation: new Interpretation("(empty)", []),
                ChosenAction: new AgentAction(ActionKind.ReadFile, empty),
                RejectedActions: [],
                ExpectedResult: new Expectation("none", empty),
                ActualResult: new ActionResult(ActionResultStatus.Ok, empty, null, 0),
                VerificationResult: new Verification(VerificationStatus.Partial, "none", []),
                Confidence: 1.0m,
                Usage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0")),
                StartedAt: now,
                FinishedAt: now);
        }
    }
}
