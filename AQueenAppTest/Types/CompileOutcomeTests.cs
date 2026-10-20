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
        public void RefusalCode_WireNameMatchesAdrCatalogue(CompileRefusalCode code, string expected)
        {
            var json = JsonSerializer.Serialize(code, AQueenJson.Options);

            Assert.AreEqual(expected, json);
        }

        [TestMethod]
        public void RefusalCatalogue_IsClosedAtSevenCodes()
        {
            var codes = Enum.GetValues<CompileRefusalCode>();

            Assert.AreEqual(7, codes.Length, "ADR-0022 §1 defines a closed catalogue of seven reason codes.");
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
    }
}
