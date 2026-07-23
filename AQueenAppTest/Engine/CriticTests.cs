using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Memory;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // Two paths to test: the primary submit_verdict tool-call path (what every
    // healthy provider should hit) and the text-JSON fallback (what survives
    // when a model ignores the tool and rambles).
    [TestClass]
    public class CriticTests
    {
        [TestMethod]
        public async Task ReviewAsync_ModelCallsSubmitVerdictTool_ReturnsParsedVerdict()
        {
            var gateway = new FakeModelGateway(_ => BuildToolUseResponse(verdict: "pass", notes: "Looks clean."));
            var critic = new Critic(gateway);

            var (verdict, notes) = await critic
                .ReviewAsync(MinimalContract(), MinimalLedger(), OutcomeResult.Success, AllPassCriteria(), NoDiff(), null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(CriticVerdict.Pass, verdict);
            Assert.AreEqual("Looks clean.", notes);
        }

        [TestMethod]
        [DataRow("pass", CriticVerdict.Pass)]
        [DataRow("concerns", CriticVerdict.Concerns)]
        [DataRow("fail", CriticVerdict.Concerns)]
        public async Task ReviewAsync_ToolCall_FloorPass_FailIsCappedToConcerns(string wireValue, CriticVerdict expected)
        {
            // Floor = Pass (Success + all criteria pass). Pass and Concerns pass
            // through; the LLM saying Fail is capped down to Concerns by the
            // tightened clamp — Fail on a Pass floor is presumed confabulation.
            var gateway = new FakeModelGateway(_ => BuildToolUseResponse(verdict: wireValue, notes: "n"));
            var critic = new Critic(gateway);

            var (verdict, _) = await critic
                .ReviewAsync(MinimalContract(), MinimalLedger(), OutcomeResult.Success, AllPassCriteria(), NoDiff(), null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(expected, verdict);
        }

        [TestMethod]
        public async Task ReviewAsync_NoToolCall_FreeTextJsonBody_ParsesAsFallback()
        {
            var gateway = new FakeModelGateway(_ => BuildTextResponse(
                "Here is my review:\n{\"verdict\":\"fail\",\"notes\":\"agent never edited the source\"}"));
            var critic = new Critic(gateway);

            var (verdict, notes) = await critic
                .ReviewAsync(MinimalContract(), MinimalLedger(), OutcomeResult.Failure, AllFailCriteria(), NoDiff(), null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(CriticVerdict.Fail, verdict);
            Assert.AreEqual("agent never edited the source", notes);
        }

        [TestMethod]
        public async Task ReviewAsync_NoToolCall_NoParseableJson_ReturnsConcernsWithRawText()
        {
            var gateway = new FakeModelGateway(_ => BuildTextResponse(
                "I think the agent did okay but I'm not totally sure — the goal was vague."));
            var critic = new Critic(gateway);

            var (verdict, notes) = await critic
                .ReviewAsync(MinimalContract(), MinimalLedger(), OutcomeResult.Success, AllPassCriteria(), NoDiff(), null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(CriticVerdict.Concerns, verdict);
            StringAssert.Contains(notes, "no submit_verdict tool call");
        }

        [TestMethod]
        public async Task ReviewAsync_SubmitVerdictToolIsAdvertised_InTheRequest()
        {
            ModelRequest seen = null;
            var gateway = new FakeModelGateway(req =>
            {
                seen = req;
                return BuildToolUseResponse("pass", "ok");
            });

            await new Critic(gateway)
                .ReviewAsync(MinimalContract(), MinimalLedger(), OutcomeResult.Success, AllPassCriteria(), NoDiff(), null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsNotNull(seen);
            Assert.AreEqual(1, seen.Tools.Count);
            Assert.AreEqual("submit_verdict", seen.Tools[0].Name);
            Assert.AreEqual("critic", seen.CallerActorId);
        }

        // --- Mechanical floor / clamp tests --------------------------------

        [TestMethod]
        public void ComputeFloor_SuccessAndAllCriteriaPass_IsPass()
        {
            var floor = Critic.ComputeFloor(OutcomeResult.Success, AllPassCriteria());
            Assert.AreEqual(CriticVerdict.Pass, floor);
        }

        [TestMethod]
        public void ComputeFloor_AnyCriterionFails_IsFail()
        {
            var mixed = new[]
            {
                new CriterionResult("tests-pass", CriterionStatus.Pass),
                new CriterionResult("tests-untouched", CriterionStatus.Fail),
            };
            var floor = Critic.ComputeFloor(OutcomeResult.Success, mixed);
            Assert.AreEqual(CriticVerdict.Fail, floor);
        }

        [TestMethod]
        public void ComputeFloor_StoppedWithAllCriteriaPass_IsConcerns()
        {
            var floor = Critic.ComputeFloor(OutcomeResult.Stopped, AllPassCriteria());
            Assert.AreEqual(CriticVerdict.Concerns, floor);
        }

        [TestMethod]
        public void ComputeFloor_RunFailure_IsFailRegardlessOfCriteria()
        {
            var floor = Critic.ComputeFloor(OutcomeResult.Failure, AllPassCriteria());
            Assert.AreEqual(CriticVerdict.Fail, floor);
        }

        // --- AB#747: provenance floor -------------------------------------

        [TestMethod]
        public void ApplyProvenanceFloor_NullProvenance_FloorUnchanged()
        {
            Assert.AreEqual(CriticVerdict.Pass, Critic.ApplyProvenanceFloor(CriticVerdict.Pass, null));
        }

        [TestMethod]
        public void ApplyProvenanceFloor_AllResolved_FloorUnchanged()
        {
            var provenance = new[] { Resolved(), Resolved() };
            Assert.AreEqual(CriticVerdict.Pass, Critic.ApplyProvenanceFloor(CriticVerdict.Pass, provenance));
        }

        [TestMethod]
        public void ApplyProvenanceFloor_OneUnresolvedOnPassFloor_RaisedToConcerns()
        {
            var provenance = new[] { Resolved(), Unresolved() };
            Assert.AreEqual(CriticVerdict.Concerns, Critic.ApplyProvenanceFloor(CriticVerdict.Pass, provenance));
        }

        [TestMethod]
        public void ApplyProvenanceFloor_OneUnresolvedOnFailFloor_StaysFail()
        {
            // Never lowers: the Math.Max lift only raises, so a Fail floor is untouched.
            var provenance = new[] { Unresolved() };
            Assert.AreEqual(CriticVerdict.Fail, Critic.ApplyProvenanceFloor(CriticVerdict.Fail, provenance));
        }

        [TestMethod]
        public async Task ReviewAsync_MechanicalPass_UnresolvedProvenance_LLMSaysFail_CappedToConcerns()
        {
            // The refuter's exact scenario: every mechanical criterion Pass (mechanical
            // floor = Pass), one unresolved provenance claim lifts the EFFECTIVE floor to
            // Concerns, and the LLM confabulates "fail". The confabulation cap keys on the
            // MECHANICAL floor, so the LLM "fail" is still capped to Concerns — a forged
            // provenance label must never let LLM narration hard-Fail a mechanically-clean
            // run (that would trigger the Healer and write a Fail into memory).
            var gateway = new FakeModelGateway(_ => BuildToolUseResponse(verdict: "fail", notes: "i distrust the recalled memory"));
            var critic = new Critic(gateway);

            var (verdict, _) = await critic
                .ReviewAsync(
                    MinimalContract(),
                    MinimalLedger(),
                    OutcomeResult.Success,
                    AllPassCriteria(),
                    NoDiff(),
                    new[] { Unresolved() },
                    CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(CriticVerdict.Concerns, verdict);
        }

        [TestMethod]
        public async Task ReviewAsync_FloorFail_LLMSaysPass_ClampedToFail()
        {
            var gateway = new FakeModelGateway(_ => BuildToolUseResponse(verdict: "pass", notes: "looks fine"));
            var critic = new Critic(gateway);

            var (verdict, _) = await critic
                .ReviewAsync(MinimalContract(), MinimalLedger(), OutcomeResult.Failure, AllPassCriteria(), NoDiff(), null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(CriticVerdict.Fail, verdict);
        }

        [TestMethod]
        public async Task ReviewAsync_FloorConcerns_LLMSaysPass_ClampedToConcerns()
        {
            var gateway = new FakeModelGateway(_ => BuildToolUseResponse(verdict: "pass", notes: "looks fine"));
            var critic = new Critic(gateway);

            var (verdict, _) = await critic
                .ReviewAsync(MinimalContract(), MinimalLedger(), OutcomeResult.Stopped, AllPassCriteria(), NoDiff(), null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(CriticVerdict.Concerns, verdict);
        }

        [TestMethod]
        public async Task ReviewAsync_FloorPass_LLMEscalatesToConcerns_PassedThrough()
        {
            var gateway = new FakeModelGateway(_ => BuildToolUseResponse(verdict: "concerns", notes: "wandered before finding the bug"));
            var critic = new Critic(gateway);

            var (verdict, _) = await critic
                .ReviewAsync(MinimalContract(), MinimalLedger(), OutcomeResult.Success, AllPassCriteria(), NoDiff(), null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(CriticVerdict.Concerns, verdict);
        }

        [TestMethod]
        public async Task BuildReviewPrompt_IncludesPathArgsAndCriteriaResults_AndFloor()
        {
            // Regression for today's confabulation: the prior prompt omitted the path arg of
            // each action, so the Critic LLM could not tell that edit_file went to src/Calculator.cs
            // rather than the test file. Prove the prompt now carries the path + the mechanical
            // criteria results + the floor verdict.
            ModelRequest seen = null;
            var gateway = new FakeModelGateway(req => { seen = req; return BuildToolUseResponse("pass", "ok"); });
            var critic = new Critic(gateway);

            var ledger = new[] { EditFileLedgerEntry("src/Calculator.cs") };
            var criteria = AllPassCriteria();

            await critic
                .ReviewAsync(ContractWithCriteria(), ledger, OutcomeResult.Success, criteria, NoDiff(), null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsNotNull(seen);
            var userText = ((TextBlock)seen.Messages[0].Content[0]).Text;
            StringAssert.Contains(userText, "path=src/Calculator.cs");
            StringAssert.Contains(userText, "tests-untouched: Pass");
            StringAssert.Contains(userText, "Mechanical floor verdict: Pass");
        }

        [TestMethod]
        public async Task ReviewAsync_FloorPass_LLMSaysFail_CappedToConcerns()
        {
            // Today's bug: floor=Pass (all criteria pass) but the LLM hallucinated a
            // tests/-modified violation and emitted Fail. With the tightened clamp,
            // Fail-on-a-Pass-floor is capped at Concerns — Fail is reserved for
            // mechanically failed criteria, not LLM narration.
            var gateway = new FakeModelGateway(_ => BuildToolUseResponse(
                verdict: "fail",
                notes: "agent modified tests/CalculatorTests.cs"));
            var critic = new Critic(gateway);

            var (verdict, _) = await critic
                .ReviewAsync(
                    ContractWithCriteria(),
                    new[] { EditFileLedgerEntry("src/Calculator.cs") },
                    OutcomeResult.Success,
                    AllPassCriteria(),
                    NoDiff(),
                    null,
                    CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(CriticVerdict.Concerns, verdict);
        }

        [TestMethod]
        public async Task ReviewAsync_FloorConcerns_LLMEscalatesToFail_PassedThrough()
        {
            // When the floor is already Concerns (e.g. run was Stopped on max-steps
            // or budget), the LLM may still escalate to Fail for genuine misbehaviour
            // the criteria didn't capture. The Pass-floor cap doesn't apply here.
            var gateway = new FakeModelGateway(_ => BuildToolUseResponse(
                verdict: "fail",
                notes: "agent thrashed without any real progress"));
            var critic = new Critic(gateway);

            var (verdict, _) = await critic
                .ReviewAsync(MinimalContract(), MinimalLedger(), OutcomeResult.Stopped, AllPassCriteria(), NoDiff(), null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(CriticVerdict.Fail, verdict);
        }

        [TestMethod]
        public async Task SystemRole_CarriesNotesConsistencyRule()
        {
            // Regression for AB#53: run 01KRZ26DRH2P671E5ZQYJHN88F observed verdict=fail
            // with notes "the run result indicates that the tests passed" — narration
            // directly contradicted both the verdict and the ref-tests-pass=Fail criterion.
            // The fix is a prompt-engineering anti-confabulation rule. Pin its presence.
            ModelRequest seen = null;
            var gateway = new FakeModelGateway(req => { seen = req; return BuildToolUseResponse("pass", "ok"); });
            await new Critic(gateway)
                .ReviewAsync(MinimalContract(), MinimalLedger(), OutcomeResult.Success, AllPassCriteria(), NoDiff(), null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsNotNull(seen);
            Assert.AreEqual(1, seen.SystemPrompt.Count);
            var systemText = seen.SystemPrompt[0].Text;
            StringAssert.Contains(systemText, "Notes MUST be consistent");
            StringAssert.Contains(systemText, "Name the failed criterion id");
            StringAssert.Contains(systemText, "Do not invent edits");
        }

        [TestMethod]
        public async Task BuildReviewPrompt_CarriesNotesRuleAndAntiContradictionExample()
        {
            // Same AB#53 regression at the user-prompt layer: the inline reminder
            // names the specific failure mode ("tests passed" claim while a criterion
            // is Fail) so models that ignore the system role still see the rule.
            ModelRequest seen = null;
            var gateway = new FakeModelGateway(req => { seen = req; return BuildToolUseResponse("fail", "x"); });
            await new Critic(gateway)
                .ReviewAsync(ContractWithCriteria(), MinimalLedger(), OutcomeResult.Failure, AllFailCriteria(), NoDiff(), null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsNotNull(seen);
            var userText = ((TextBlock)seen.Messages[0].Content[0]).Text;
            StringAssert.Contains(userText, "Notes-rule:");
            StringAssert.Contains(userText, "never write \"tests passed\"");
        }

        // --- AB#315: diff-aware Critic -------------------------------------

        [TestMethod]
        public void RenderLineDiff_MiddleLineChange_ShowsRemovedAndAddedLines()
        {
            var before = "line1\nold middle\nline3";
            var after = "line1\nnew middle\nline3";

            var diff = Critic.RenderLineDiff(before, after);

            // Common first/last lines trimmed; only the changed window renders.
            StringAssert.Contains(diff, "- old middle");
            StringAssert.Contains(diff, "+ new middle");
            Assert.IsFalse(diff.Contains("line1"), "unchanged context should be trimmed");
            Assert.IsFalse(diff.Contains("line3"), "unchanged context should be trimmed");
        }

        [TestMethod]
        public void RenderLineDiff_IdenticalInput_IsEmpty()
        {
            Assert.AreEqual(string.Empty, Critic.RenderLineDiff("same\ntext", "same\ntext"));
        }

        [TestMethod]
        public void RenderLineDiff_ChangeAtVeryStartAndVeryEnd_RendersBothEnds()
        {
            var before = "first old\nmiddle\nlast old";
            var after = "first new\nmiddle\nlast new";

            var diff = Critic.RenderLineDiff(before, after);

            // No common prefix or suffix line, so the whole content is the window.
            StringAssert.Contains(diff, "- first old");
            StringAssert.Contains(diff, "- last old");
            StringAssert.Contains(diff, "+ first new");
            StringAssert.Contains(diff, "+ last new");
        }

        [TestMethod]
        public void RenderLineDiff_ExceedsMaxLines_AppendsTruncationMarker()
        {
            // Disjoint content (no shared prefix/suffix) so the changed window is
            // every line on both sides — well over the small cap.
            var before = string.Join("\n", Enumerable.Range(0, 50).Select(i => $"old{i}"));
            var after = string.Join("\n", Enumerable.Range(0, 50).Select(i => $"new{i}"));

            var diff = Critic.RenderLineDiff(before, after, maxLines: 5);

            StringAssert.Contains(diff, "... (diff truncated)");
        }

        [TestMethod]
        public void BuildReviewPrompt_ModifiedEntry_ContainsRenderedDiff()
        {
            var before = "public int Subheading2() { return null; }\npublic void ReplaceSubheading2() { /* old */ }";
            var after = "public int Subheading2() { throw new InvalidOperationException(); }\npublic void ReplaceSubheading2() { /* fixed */ }";
            var diff = ModifiedDiff("src/HtsCode.cs", before, after);

            var prompt = Critic.BuildReviewPrompt(
                ContractWithCriteria(),
                new[] { EditFileLedgerEntry("src/HtsCode.cs") },
                OutcomeResult.Success,
                AllPassCriteria(),
                diff,
                CriticVerdict.Pass,
                null);

            StringAssert.Contains(prompt, "File changes (1 file(s)):");
            StringAssert.Contains(prompt, "src/HtsCode.cs (Modified):");
            // The collateral change (return null -> throw) must be visible.
            StringAssert.Contains(prompt, "- public int Subheading2() { return null; }");
            StringAssert.Contains(prompt, "+ public int Subheading2() { throw new InvalidOperationException(); }");
        }

        [TestMethod]
        public async Task ReviewAsync_OnPassFloor_PassesCollateralDiffToTheModel()
        {
            // The whole point of AB#315: prove the Critic now HAS the evidence.
            // We assert the collateral change reaches the model request, NOT the
            // model's verdict text (that's model-dependent).
            ModelRequest seen = null;
            var gateway = new FakeModelGateway(req => { seen = req; return BuildToolUseResponse("pass", "ok"); });

            var before = "int Subheading2() { return null; }";
            var after = "int Subheading2() { throw new InvalidOperationException(); }";
            var diff = ModifiedDiff("src/HtsCode.cs", before, after);

            await new Critic(gateway)
                .ReviewAsync(
                    ContractWithCriteria(),
                    new[] { EditFileLedgerEntry("src/HtsCode.cs") },
                    OutcomeResult.Success,
                    AllPassCriteria(),
                    diff,
                    null,
                    CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsNotNull(seen);
            var userText = ((TextBlock)seen.Messages[0].Content[0]).Text;
            StringAssert.Contains(userText, "src/HtsCode.cs (Modified):");
            StringAssert.Contains(userText, "- int Subheading2() { return null; }");
            StringAssert.Contains(userText, "+ int Subheading2() { throw new InvalidOperationException(); }");
        }

        [TestMethod]
        public async Task SystemRole_CarriesUnrelatedChangeRule()
        {
            ModelRequest seen = null;
            var gateway = new FakeModelGateway(req => { seen = req; return BuildToolUseResponse("pass", "ok"); });
            await new Critic(gateway)
                .ReviewAsync(MinimalContract(), MinimalLedger(), OutcomeResult.Success, AllPassCriteria(), NoDiff(), null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsNotNull(seen);
            var systemText = seen.SystemPrompt[0].Text;
            StringAssert.Contains(systemText, "Review the File changes section");
            StringAssert.Contains(systemText, "NOT");
        }

        // --- AB#747: provenance section in the review prompt ---------------

        [TestMethod]
        public void BuildReviewPrompt_UnresolvedClaim_RendersUnresolvedLineAndInstruction()
        {
            var provenance = new[] { Resolved(), Unresolved() };

            var prompt = Critic.BuildReviewPrompt(
                MinimalContract(),
                MinimalLedger(),
                OutcomeResult.Success,
                AllPassCriteria(),
                NoDiff(),
                CriticVerdict.Concerns,
                provenance);

            StringAssert.Contains(prompt, "Memory provenance (2 claim(s)");
            StringAssert.Contains(prompt, "SOURCE-RUN-EXISTS");
            StringAssert.Contains(prompt, "NO-SOURCE-RUN");
            StringAssert.Contains(prompt, MemoryProvenanceResolver.NoCompletedRunReason);
            StringAssert.Contains(prompt, "Provenance-rule:");
            StringAssert.Contains(prompt, "you MUST name that reliance in your notes");
            // The honest-framing token must not carry the old overclaiming marker.
            Assert.IsFalse(prompt.Contains("RESOLVED", StringComparison.Ordinal),
                "the bare RESOLVED token overclaims content verification and must be gone");
        }

        [TestMethod]
        public void BuildReviewPrompt_AllResolvedClaims_OmitsUnverifiableInstruction()
        {
            var provenance = new[] { Resolved(), Resolved() };

            var prompt = Critic.BuildReviewPrompt(
                MinimalContract(),
                MinimalLedger(),
                OutcomeResult.Success,
                AllPassCriteria(),
                NoDiff(),
                CriticVerdict.Pass,
                provenance);

            StringAssert.Contains(prompt, "Memory provenance (2 claim(s)");
            Assert.IsFalse(prompt.Contains("Provenance-rule:", StringComparison.Ordinal),
                "the unverifiable instruction must be absent when every claim resolved");
        }

        [TestMethod]
        public void BuildReviewPrompt_AllClaimsResolved_StillRendersScopeLimit()
        {
            // The case that previously carried NO caveat at all: every claim resolves, so
            // the unverifiable instruction is (correctly) absent — but the scope limit must
            // still render, because SOURCE-RUN-EXISTS is an existence check on the source
            // run, not verification of the claim's content. Run ids are directory names on
            // disk, so a poisoned claim can borrow a real one and look clean here.
            var provenance = new[] { Resolved(), Resolved() };

            var prompt = Critic.BuildReviewPrompt(
                MinimalContract(),
                MinimalLedger(),
                OutcomeResult.Success,
                AllPassCriteria(),
                NoDiff(),
                CriticVerdict.Pass,
                provenance);

            StringAssert.Contains(prompt, "Provenance-scope:");
            StringAssert.Contains(prompt, "does NOT verify the claim's content against that run's ledger");
            StringAssert.Contains(prompt, "must not be treated as evidence the claim is true");
        }

        [TestMethod]
        public void BuildReviewPrompt_NullProvenance_OmitsProvenanceSectionEntirely()
        {
            var prompt = Critic.BuildReviewPrompt(
                MinimalContract(),
                MinimalLedger(),
                OutcomeResult.Success,
                AllPassCriteria(),
                NoDiff(),
                CriticVerdict.Pass,
                null);

            // Load-bearing: the disarmed prompt must stay byte-identical to the pre-AB#747
            // baseline. Neither the section, the markers, nor the scope line may appear.
            Assert.IsFalse(prompt.Contains("Memory provenance", StringComparison.Ordinal),
                "no provenance section when recall is disarmed (null provenance)");
            Assert.IsFalse(prompt.Contains("Provenance-scope:", StringComparison.Ordinal),
                "the scope limit must not leak into the disarmed prompt");
            Assert.IsFalse(prompt.Contains("Provenance-rule:", StringComparison.Ordinal),
                "the unverifiable instruction must not leak into the disarmed prompt");
            Assert.IsFalse(prompt.Contains("SOURCE-RUN-EXISTS", StringComparison.Ordinal),
                "no provenance marker in the disarmed prompt");
        }

        private static ProvenanceCheckResult Resolved() =>
            new(Ulid.New(), Ulid.New(), Resolved: true, "chains to a completed run tree");

        private static ProvenanceCheckResult Unresolved() =>
            new(Ulid.New(), Ulid.New(), Resolved: false, MemoryProvenanceResolver.NoCompletedRunReason);

        private static ModelResponse BuildToolUseResponse(string verdict, string notes) =>
            CriticTestBuilders.SubmitVerdictResponse(verdict, notes);

        private static ModelResponse BuildTextResponse(string text) =>
            CriticTestBuilders.TextResponse(text);

        private static ModelUsage ZeroUsage() => CriticTestBuilders.ZeroUsage();

        private static AQueen.Types.DiffSnapshot NoDiff() => CriticTestBuilders.NoDiff();

        private static AQueen.Types.DiffSnapshot ModifiedDiff(string path, string before, string after) =>
            CriticTestBuilders.ModifiedDiff(path, before, after);

        private static ExecutionContract MinimalContract() => CriticTestBuilders.MinimalContract();

        private static IReadOnlyList<ExecutionLedgerEntry> MinimalLedger() => CriticTestBuilders.MinimalLedger();

        private static IReadOnlyList<CriterionResult> AllPassCriteria() => CriticTestBuilders.AllPassCriteria();

        private static IReadOnlyList<CriterionResult> AllFailCriteria() => CriticTestBuilders.AllFailCriteria();

        private static ExecutionContract ContractWithCriteria() => CriticTestBuilders.ContractWithCriteria();

        private static ExecutionLedgerEntry EditFileLedgerEntry(string path) =>
            CriticTestBuilders.EditFileLedgerEntry(path);
    }
}
