using AQueen.App.Engine.Deliberation;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    [TestClass]
    public class RiskFloorTests
    {
        private const ActionCapability DefaultForbidden =
            ActionCapability.Network | ActionCapability.WritesOutsideWorkspace;

        [TestMethod]
        public void ForSurface_TodaysPlannerSurface_IsMedium()
        {
            var contract = new Planner().Plan("make the failing test pass", AppContext.BaseDirectory, Ulid.New());

            var floor = RiskFloor.ForSurface(contract.AllowedActions, ActionCapabilityTable.Default, DefaultForbidden);

            Assert.AreEqual(RiskClass.Medium, floor);
        }

        [TestMethod]
        [DataRow(ActionCapability.Network)]
        [DataRow(ActionCapability.WritesOutsideWorkspace)]
        [DataRow(ActionCapability.Destructive)]
        public void ForSurface_HighRiskCapabilityAllowedByPolicy_IsHigh(ActionCapability capability)
        {
            var table = TableWith(ActionKind.RunTests, capability);

            var floor = RiskFloor.ForSurface(Surface(), table, ActionCapability.None);

            Assert.AreEqual(RiskClass.High, floor);
        }

        [TestMethod]
        [DataRow(ActionCapability.Network)]
        [DataRow(ActionCapability.WritesOutsideWorkspace)]
        public void ForSurface_CapabilityForbiddenByPolicy_IsBlocked(ActionCapability capability)
        {
            var table = TableWith(ActionKind.RunTests, capability);

            var floor = RiskFloor.ForSurface(Surface(), table, DefaultForbidden);

            Assert.AreEqual(RiskClass.Blocked, floor);
        }

        [TestMethod]
        public void ForSurface_KindMissingFromTable_FailsClosedToBlocked()
        {
            var table = ActionCapabilityTable.Default
                .Where(kv => kv.Key != ActionKind.RunTests)
                .ToDictionary(kv => kv.Key, kv => kv.Value);

            var floor = RiskFloor.ForSurface(Surface(), table, DefaultForbidden);

            Assert.AreEqual(RiskClass.Blocked, floor);
        }

        [TestMethod]
        public void Effective_NeverBelowAnyFloor_ForEveryCombination()
        {
            var classes = Enum.GetValues<RiskClass>();

            foreach (var policy in classes)
            {
                foreach (var caller in classes)
                {
                    foreach (var proposed in classes)
                    {
                        var effective = RiskFloor.Effective(policy, caller, proposed);

                        Assert.IsTrue(RiskFloor.Rank(effective) >= RiskFloor.Rank(policy), $"{policy}/{caller}/{proposed} lowered the policy floor");
                        Assert.IsTrue(RiskFloor.Rank(effective) >= RiskFloor.Rank(caller), $"{policy}/{caller}/{proposed} lowered the caller floor");
                        Assert.IsTrue(RiskFloor.Rank(effective) >= RiskFloor.Rank(proposed), $"{policy}/{caller}/{proposed} ignored a raising proposal");
                        Assert.IsTrue(effective == policy || effective == caller || effective == proposed, "effective must be one of its inputs");
                    }
                }
            }
        }

        [TestMethod]
        [DataRow(RiskClass.Medium, RiskClass.Medium, RiskClass.Low, RiskClass.Medium)]
        [DataRow(RiskClass.Medium, RiskClass.Medium, RiskClass.High, RiskClass.High)]
        [DataRow(RiskClass.High, RiskClass.Medium, RiskClass.Medium, RiskClass.High)]
        [DataRow(RiskClass.Medium, RiskClass.High, RiskClass.Low, RiskClass.High)]
        public void Effective_IsMaxOfInputs(RiskClass policy, RiskClass caller, RiskClass proposed, RiskClass expected)
        {
            Assert.AreEqual(expected, RiskFloor.Effective(policy, caller, proposed));
        }

        [TestMethod]
        public void Effective_NoProposal_IsMaxOfFloors()
        {
            Assert.AreEqual(RiskClass.High, RiskFloor.Effective(RiskClass.Medium, RiskClass.High, proposed: null));
        }

        [TestMethod]
        public void Rank_OrdersLowMediumHighBlocked()
        {
            Assert.IsTrue(RiskFloor.Rank(RiskClass.Low) < RiskFloor.Rank(RiskClass.Medium));
            Assert.IsTrue(RiskFloor.Rank(RiskClass.Medium) < RiskFloor.Rank(RiskClass.High));
            Assert.IsTrue(RiskFloor.Rank(RiskClass.High) < RiskFloor.Rank(RiskClass.Blocked));
        }

        private static IReadOnlyList<ActionDescriptor> Surface()
            => new Planner().Plan("make the failing test pass", AppContext.BaseDirectory, Ulid.New()).AllowedActions;

        private static Dictionary<ActionKind, ActionCapability> TableWith(ActionKind kind, ActionCapability capability)
        {
            var table = new Dictionary<ActionKind, ActionCapability>(ActionCapabilityTable.Default);
            table[kind] |= capability;
            return table;
        }
    }
}
