using System.Text.Json;
using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Deliberation;
using AQueen.Types;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Memory;
using AQueen.Types.Serialization;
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
        public void IsPromotableStopCondition_VerificationFailedStopCondition_ReturnsTrue()
        {
            var fh = BuildFailureHandling(StopCondition.VerificationFailed);
            Assert.IsTrue(Queen.IsPromotableStopCondition(fh));
        }

        [TestMethod]
        [DataRow(StopCondition.ContractViolated)]
        [DataRow(StopCondition.MaxStepsExceeded)]
        [DataRow(StopCondition.TimeoutExceeded)]
        [DataRow(StopCondition.TokenBudgetExceeded)]
        [DataRow(StopCondition.CostBudgetExceeded)]
        [DataRow(StopCondition.ModelError)]
        public void IsPromotableStopCondition_OtherStopConditions_ReturnFalse(StopCondition cond)
        {
            // Genuine failure modes: the agent violated the contract, ran
            // out of budget, hit max steps, timed out, or the model
            // errored. Even if ref-tests subsequently pass against whatever
            // state the agent reached, these failures stand — they tell us
            // something the truth-source-passed signal does not erase.
            var fh = BuildFailureHandling(cond);
            Assert.IsFalse(Queen.IsPromotableStopCondition(fh),
                $"StopCondition.{cond} must not be promotable to Success — genuine failure.");
        }

        [TestMethod]
        public void IsPromotableStopCondition_NullFailureHandling_ReturnsFalse()
        {
            // Defensive: if Ant returned Failure without FailureHandling we
            // can't attribute the cause — conservatively do not promote.
            Assert.IsFalse(Queen.IsPromotableStopCondition(null));
        }

        // AB#46 integration-shape test for the actual ApplyReferenceTestPatching
        // function — covers both directions of the result-reconciliation logic
        // that the original AB#45 PR added but didn't have a load-bearing
        // test for. Direction 1 (Success→Failure) was already covered by
        // ReferenceTestFailurePipelineTests for the synthesizer path; here we
        // pin the function's behavior at the call-site boundary.

        [TestMethod]
        public void ApplyReferenceTestPatching_AntFailure_AllRefTestsPass_PromotesToSuccess()
        {
            // The smoke-bench-uncovered bug AB#45 fixed: agent corrects
            // src/Calculator.cs, Ant text-stops, in-loop AllPass=false
            // (ReferenceTestsCheck always evaluates false in-loop), Ant
            // returns Failure+VerificationFailed. ReferenceTestsRunner
            // confirms ref-tests pass. Queen must promote to Success.
            var fh = BuildFailureHandling(StopCondition.VerificationFailed);
            var augmented = new List<CriterionResult>
            {
                new CriterionResult("ref-tests-pass", CriterionStatus.Pass),
            };

            var (result, handling) = Queen.ApplyReferenceTestPatching(
                OutcomeResult.Failure, fh, augmented, []);

            Assert.AreEqual(OutcomeResult.Success, result,
                "Ant=Failure + VerificationFailed + all ref-tests Pass must promote to Success");
            Assert.IsNull(handling,
                "Promotion must clear the spurious FailureHandling so Healer doesn't fire on a success");
        }

        [TestMethod]
        public void ApplyReferenceTestPatching_AntSuccess_RefTestFail_DemotesToFailureAndSynthesizes()
        {
            // The AB#35 path: Ant's own loop was happy, but the post-Ant
            // ref-test run finds a Fail. Must demote and synthesize a
            // FailureHandling so the Healer dispatch fires.
            var augmented = new List<CriterionResult>
            {
                new CriterionResult("ref-tests-pass", CriterionStatus.Fail),
            };

            var (result, handling) = Queen.ApplyReferenceTestPatching(
                OutcomeResult.Success, antFailureHandling: null, augmented, []);

            Assert.AreEqual(OutcomeResult.Failure, result);
            Assert.IsNotNull(handling,
                "Synthesizer must produce a FailureHandling when none was supplied");
            Assert.AreEqual(StopCondition.VerificationFailed, handling!.StopCondition);
        }

        [TestMethod]
        [DataRow(StopCondition.ContractViolated)]
        [DataRow(StopCondition.MaxStepsExceeded)]
        [DataRow(StopCondition.TimeoutExceeded)]
        [DataRow(StopCondition.TokenBudgetExceeded)]
        [DataRow(StopCondition.CostBudgetExceeded)]
        [DataRow(StopCondition.ModelError)]
        public void ApplyReferenceTestPatching_GenuineFailure_NotPromoted(StopCondition cond)
        {
            // Genuine failure modes never reach the in-loop criteria gate
            // anyway, but the StopCondition narrowing makes the intent
            // unambiguous: ref-tests passing after a contract violation /
            // timeout / budget exhaustion does NOT erase the structural
            // failure.
            var fh = BuildFailureHandling(cond);
            var augmented = new List<CriterionResult>
            {
                new CriterionResult("ref-tests-pass", CriterionStatus.Pass),
            };

            var (result, handling) = Queen.ApplyReferenceTestPatching(
                OutcomeResult.Failure, fh, augmented, []);

            Assert.AreEqual(OutcomeResult.Failure, result,
                $"StopCondition.{cond} must not be promoted by passing ref-tests");
            Assert.IsNotNull(handling, "Original FailureHandling must be preserved");
            Assert.AreEqual(cond, handling!.StopCondition);
        }

        [TestMethod]
        public void ApplyReferenceTestPatching_EmptyCriteria_NoPromotion()
        {
            // Empty-criteria guard: All(Pass) over an empty list is
            // vacuously true. The Count > 0 guard at the call site
            // prevents this from silently promoting every Failure.
            var fh = BuildFailureHandling(StopCondition.VerificationFailed);
            var augmented = new List<CriterionResult>();

            var (result, handling) = Queen.ApplyReferenceTestPatching(
                OutcomeResult.Failure, fh, augmented, []);

            Assert.AreEqual(OutcomeResult.Failure, result,
                "Empty criteria must not promote — vacuous truth would erase real failures");
            Assert.IsNotNull(handling);
        }

        [TestMethod]
        public void ApplyReferenceTestPatching_MixedCriteria_DoesNotPromote()
        {
            // Even with VerificationFailed StopCondition, if any
            // augmented criterion is still Fail (e.g. ref-tests pass
            // but ExitCodeCheck still fail), no promotion.
            var fh = BuildFailureHandling(StopCondition.VerificationFailed);
            var augmented = new List<CriterionResult>
            {
                new CriterionResult("ref-tests-pass", CriterionStatus.Pass),
                new CriterionResult("tests-pass",     CriterionStatus.Fail),
            };

            var (result, handling) = Queen.ApplyReferenceTestPatching(
                OutcomeResult.Failure, fh, augmented, []);

            Assert.AreEqual(OutcomeResult.Failure, result);
            Assert.IsNotNull(handling);
        }

        [TestMethod]
        public void ApplyReferenceTestPatching_NoChange_PassesThrough()
        {
            // Ant=Success with all criteria Pass: nothing to patch.
            var augmented = new List<CriterionResult>
            {
                new CriterionResult("tests-pass", CriterionStatus.Pass),
            };

            var (result, handling) = Queen.ApplyReferenceTestPatching(
                OutcomeResult.Success, antFailureHandling: null, augmented, []);

            Assert.AreEqual(OutcomeResult.Success, result);
            Assert.IsNull(handling);
        }

        // A Failure the Queen promotes to Success records the Ant's original stop.
        [TestMethod]
        public void ResolvePromotedFrom_QueenPromotesFailure_ReturnsAntStopCondition()
        {
            var fh = BuildFailureHandling(StopCondition.VerificationFailed);
            var augmented = new List<CriterionResult>
            {
                new CriterionResult("ref-tests-pass", CriterionStatus.Pass),
            };
            var ant = BuildAntResult(OutcomeResult.Failure, fh, promotedFrom: null);
            var (finalResult, _) = Queen.ApplyReferenceTestPatching(ant.Result, ant.FailureHandling, augmented, []);

            var promotedFrom = Queen.ResolvePromotedFrom(ant, finalResult);

            Assert.AreEqual(OutcomeResult.Success, finalResult, "Precondition: the Queen promoted the run.");
            Assert.AreEqual(StopCondition.VerificationFailed, promotedFrom);
        }

        [TestMethod]
        public void ResolvePromotedFrom_AntReverifyPromotion_CarriesAntMarker()
        {
            var ant = BuildAntResult(OutcomeResult.Success, failureHandling: null, promotedFrom: StopCondition.Stuck);

            var promotedFrom = Queen.ResolvePromotedFrom(ant, OutcomeResult.Success);

            Assert.AreEqual(StopCondition.Stuck, promotedFrom);
        }

        [TestMethod]
        public void ResolvePromotedFrom_NormalSuccess_IsNull()
        {
            var ant = BuildAntResult(OutcomeResult.Success, failureHandling: null, promotedFrom: null);

            Assert.IsNull(Queen.ResolvePromotedFrom(ant, OutcomeResult.Success));
        }

        // A non-success final outcome was not promoted, whatever the Ant reported:
        // an un-promoted Failure, or a promoted Ant Success the reference tests demoted.
        [TestMethod]
        public void ResolvePromotedFrom_FinalNonSuccess_IsNull()
        {
            var failed = BuildAntResult(OutcomeResult.Failure, BuildFailureHandling(StopCondition.VerificationFailed), promotedFrom: null);
            var demoted = BuildAntResult(OutcomeResult.Success, failureHandling: null, promotedFrom: StopCondition.MaxStepsExceeded);

            var fromFailed = Queen.ResolvePromotedFrom(failed, OutcomeResult.Failure);
            var fromDemoted = Queen.ResolvePromotedFrom(demoted, OutcomeResult.Failure);

            Assert.IsNull(fromFailed);
            Assert.IsNull(fromDemoted);
        }

        // AB#747: the fail-closed total-failure path. When ResolveAsync throws, Queen
        // maps every recalled claim to Resolved=false so the total failure raises the
        // Critic floor exactly like a single unresolved claim — never fail-open to null.
        [TestMethod]
        public void AllUnresolved_MapsEveryClaimToUnresolved_WithReasonAndPreservedIds()
        {
            var c1 = ProvenanceClaim();
            var c2 = ProvenanceClaim();
            var recall = new RecallContext([c1, c2]);

            var results = Queen.AllUnresolved(recall, "provenance resolution failed: IOException");

            Assert.AreEqual(2, results.Count);
            Assert.IsTrue(results.All(r => !r.Resolved), "every claim must be unresolved on total failure");
            Assert.IsTrue(results.All(r => r.Reason == "provenance resolution failed: IOException"));
            Assert.AreEqual(c1.EventId, results[0].EventId);
            Assert.AreEqual(c1.SourceRunId, results[0].SourceRunId);
            Assert.AreEqual(c2.EventId, results[1].EventId);
        }

        private static RecalledClaim ProvenanceClaim() => new(
            EventId: Ulid.New(),
            SourceRunId: Ulid.New(),
            Kind: MemoryEventKind.Decision,
            Subject: "goal",
            Content: JsonSerializer.Deserialize<JsonElement>("{\"v\":1}", AQueenJson.Options),
            RecordedAt: DateTimeOffset.UtcNow,
            ConflictsWith: [],
            SupersededCount: 0,
            Suspect: true);

        private static AntRunResult BuildAntResult(
            OutcomeResult result, FailureHandling? failureHandling, StopCondition? promotedFrom)
            => new(
                Result: result,
                TotalSteps: 1,
                TotalDurationMs: 0,
                TotalUsage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0")),
                SuccessCriteria: [],
                Ledger: [],
                FailureHandling: failureHandling,
                PromotedFrom: promotedFrom);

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
