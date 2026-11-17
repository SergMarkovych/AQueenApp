using System.Text.Json;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    [TestClass]
    public class CompileOutcomeTests
    {
        [TestMethod]
        [DataRow(CompileRefusalCode.NoObservableSignal, "\"no_observable_signal\"")]
        [DataRow(CompileRefusalCode.AmbiguityUnresolved, "\"ambiguity_unresolved\"")]
        [DataRow(CompileRefusalCode.ToolSurfaceForbidden, "\"tool_surface_forbidden\"")]
        [DataRow(CompileRefusalCode.RuleOfTwoViolation, "\"rule_of_two_violation\"")]
        [DataRow(CompileRefusalCode.GovernanceWeakening, "\"governance_weakening\"")]
        [DataRow(CompileRefusalCode.BudgetImpossible, "\"budget_impossible\"")]
        [DataRow(CompileRefusalCode.DraftInvalid, "\"draft_invalid\"")]
        [DataRow(CompileRefusalCode.NoNewTestCheck, "\"no_new_test_check\"")]
        [DataRow(CompileRefusalCode.TestsFailToday, "\"tests_fail_today\"")]
        public void RefusalCode_WireNameMatchesAdrCatalogue(CompileRefusalCode code, string expected)
        {
            var json = JsonSerializer.Serialize(code, AQueenJson.Options);

            Assert.AreEqual(expected, json);
        }

        [TestMethod]
        public void RefusalCatalogue_IsClosedAtNineCodes()
        {
            var codes = Enum.GetValues<CompileRefusalCode>();

            Assert.AreEqual(9, codes.Length, "ADR-0022 §1 defines a closed catalogue: its seven reason codes plus ADR-0025 D6's no_new_test_check (AB#904) and D2's tests_fail_today (AB#913).");
        }

        [TestMethod]
        public void Refused_CodeOutsideCatalogue_Throws()
        {
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(
                () => new CompileOutcome.Refused((CompileRefusalCode)99, "detail"));
        }

        [TestMethod]
        [DataRow("")]
        [DataRow("   ")]
        public void Refused_BlankDetail_Throws(string detail)
        {
            Assert.ThrowsExactly<ArgumentException>(
                () => new CompileOutcome.Refused(CompileRefusalCode.DraftInvalid, detail));
        }

        [TestMethod]
        public void Clarify_NoQuestions_Throws()
        {
            Assert.ThrowsExactly<ArgumentException>(() => new CompileOutcome.Clarify([]));
        }

        [TestMethod]
        public void Clarify_MoreThanThreeQuestions_Throws()
        {
            Assert.ThrowsExactly<ArgumentException>(() => new CompileOutcome.Clarify(["a", "b", "c", "d"]));
        }

        [TestMethod]
        public void Clarify_BlankQuestion_Throws()
        {
            Assert.ThrowsExactly<ArgumentException>(() => new CompileOutcome.Clarify(["a", " "]));
        }

        [TestMethod]
        public void Clarify_ThreeQuestions_KeepsThemInOrder()
        {
            var outcome = new CompileOutcome.Clarify(["a", "b", "c"]);

            CollectionAssert.AreEqual(new[] { "a", "b", "c" }, outcome.Questions.ToArray());
        }

        [TestMethod]
        public void Compiled_NullContract_Throws()
        {
            Assert.ThrowsExactly<ArgumentNullException>(() => new CompileOutcome.Compiled(null));
        }

        [TestMethod]
        public void Clarify_TriggerOutsideCatalogue_Throws()
        {
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new CompileOutcome.Clarify(["q"], [(AmbiguityTrigger)99]));
        }

        [TestMethod]
        public void Clarify_Triggers_AreDistinctInFirstSeenOrder()
        {
            var clarify = new CompileOutcome.Clarify(["q"], [AmbiguityTrigger.ScopeCollision, AmbiguityTrigger.BudgetConflict, AmbiguityTrigger.ScopeCollision]);

            CollectionAssert.AreEqual(new[] { AmbiguityTrigger.ScopeCollision, AmbiguityTrigger.BudgetConflict }, clarify.Triggers.ToArray());
        }

        [TestMethod]
        [DataRow(AmbiguityTrigger.UnverifiableCriterion, "unverifiable_criterion")]
        [DataRow(AmbiguityTrigger.DivergenceProbe, "divergence_probe")]
        [DataRow(AmbiguityTrigger.UnderspecifiedSurface, "underspecified_surface")]
        [DataRow(AmbiguityTrigger.BudgetConflict, "budget_conflict")]
        [DataRow(AmbiguityTrigger.ScopeCollision, "scope_collision")]
        public void AmbiguityTrigger_WireNameIsSnakeCase(AmbiguityTrigger trigger, string expected)
        {
            Assert.AreEqual($"\"{expected}\"", JsonSerializer.Serialize(trigger, AQueenJson.Options));
        }
    }
}
