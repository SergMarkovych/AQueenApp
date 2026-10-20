using AQueen.App.Engine.Deliberation;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    [TestClass]
    public class RuleOfTwoTests
    {
        [TestMethod]
        public void DefaultTable_DeclaresEveryActionKind()
        {
            var missing = Enum.GetValues<ActionKind>().Where(k => !ActionCapabilityTable.Default.ContainsKey(k)).ToList();

            Assert.AreEqual(0, missing.Count, "Undeclared action kinds fail closed: " + string.Join(", ", missing));
        }

        [TestMethod]
        public void TodaysPlannerContract_GrantsAtMostTwo()
        {
            var contract = PlannerContract();

            var violated = RuleOfTwo.IsViolated(contract, ActionCapabilityTable.Default, out _);

            Assert.IsFalse(violated);
        }

        [TestMethod]
        public void SyntheticTripleGrant_IsViolated_AndCitesM1()
        {
            var contract = PlannerContract();

            var violated = RuleOfTwo.IsViolated(contract, TripleGrantTable(), out var detail);

            Assert.IsTrue(violated);
            StringAssert.Contains(detail, "M1 §6.1");
        }

        [TestMethod]
        public void SyntheticTripleGrant_HumanGateOnEveryStateChangingKind_IsAllowed()
        {
            var table = TripleGrantTable();
            var stateChanging = PlannerContract().AllowedActions
                .Where(a => RuleOfTwo.IsStateChanging(a, table))
                .Select(a => a.Kind)
                .ToList();
            var contract = PlannerContract() with { HumanGatePolicy = new HumanGatePolicy(stateChanging) };

            var violated = RuleOfTwo.IsViolated(contract, table, out _);

            Assert.IsFalse(violated);
        }

        [TestMethod]
        public void SyntheticTripleGrant_HumanGateMissingOneStateChangingKind_IsViolated()
        {
            var table = TripleGrantTable();
            var contract = PlannerContract() with { HumanGatePolicy = new HumanGatePolicy([ActionKind.AskOwner]) };

            var violated = RuleOfTwo.IsViolated(contract, table, out _);

            Assert.IsTrue(violated);
        }

        [TestMethod]
        [DataRow(ActionCapability.Network)]
        [DataRow(ActionCapability.WritesOutsideWorkspace)]
        public void NetworkAndOutsideWrites_CountAsExternalState(ActionCapability capability)
        {
            var table = new Dictionary<ActionKind, ActionCapability>(ActionCapabilityTable.Default)
            {
                [ActionKind.AskOwner] = ActionCapability.None,
                [ActionKind.RunTests] = ActionCapability.AccessesSensitiveSystems,
                [ActionKind.EditFile] = capability,
            };

            var violated = RuleOfTwo.IsViolated(PlannerContract(), table, out _);

            Assert.IsTrue(violated);
        }

        [TestMethod]
        public void KindMissingFromTable_FailsClosed()
        {
            var table = new Dictionary<ActionKind, ActionCapability>(ActionCapabilityTable.Default);
            table.Remove(ActionKind.RunTests);

            var violated = RuleOfTwo.IsViolated(PlannerContract(), table, out _);

            Assert.IsTrue(violated);
        }

        [TestMethod]
        public void Validator_SyntheticTripleGrant_ReportsRuleOfTwo()
        {
            var violations = ContractValidator.Validate(PlannerContract(), TripleGrantTable());

            Assert.IsTrue(
                violations.Any(v => v.Contains("rule of two", StringComparison.OrdinalIgnoreCase) && v.Contains("M1 §6.1", StringComparison.Ordinal)),
                string.Join("; ", violations));
        }

        [TestMethod]
        public void Validator_DefaultOptionsTable_TodaysPlannerContract_HasNoRuleOfTwoViolation()
        {
            var violations = ContractValidator.Validate(PlannerContract(), new ContractCompilerOptions().RequireActionCapabilities());

            Assert.IsFalse(violations.Any(v => v.Contains("rule of two", StringComparison.OrdinalIgnoreCase)), string.Join("; ", violations));
        }

        internal static Dictionary<ActionKind, ActionCapability> TripleGrantTable()
            => new(ActionCapabilityTable.Default)
            {
                [ActionKind.RunTests] = ActionCapability.AccessesSensitiveSystems,
            };

        private static ExecutionContract PlannerContract()
            => new Planner().Plan("make the failing test pass", AppContext.BaseDirectory, Ulid.New());
    }
}
