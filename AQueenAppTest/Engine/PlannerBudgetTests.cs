using AQueen.App.Engine.Deliberation;
using AQueen.Types.Configurations;
using AQueen.Types.Ids;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    [TestClass]
    public class PlannerBudgetTests
    {
        private string _tempDir = string.Empty;

        [TestInitialize]
        public void Setup()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "aqueen-budget-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (Directory.Exists(_tempDir))
            {
                try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
            }
        }

        [TestMethod]
        public void Plan_WithoutBudgetOptions_KeepsOriginalDefaults()
        {
            var contract = new Planner().Plan("make the failing tests pass", _tempDir, Ulid.New());

            Assert.AreEqual("USD", contract.CostBudget.Currency);
            Assert.AreEqual("1.00", contract.CostBudget.Amount);
            Assert.AreEqual(TimeSpan.FromMinutes(5), contract.Timeout.Value);
            Assert.AreEqual(contract.CreatedAt + TimeSpan.FromMinutes(5), contract.ExpiresAt);
        }

        [TestMethod]
        public void Plan_WithBudgetOptions_SealsConfiguredBudgets()
        {
            var planner = NewPlanner(new ContractBudgetOptions { CostBudgetUsd = 5m, TimeoutMinutes = 15 });

            var contract = planner.Plan("make the failing tests pass", _tempDir, Ulid.New());

            Assert.AreEqual("5.00", contract.CostBudget.Amount);
            Assert.AreEqual(TimeSpan.FromMinutes(15), contract.Timeout.Value);
            Assert.AreEqual(contract.CreatedAt + TimeSpan.FromMinutes(15), contract.ExpiresAt);
        }

        [TestMethod]
        [DataRow(0, 5)]
        [DataRow(-1, 5)]
        [DataRow(1, 0)]
        [DataRow(1, -3)]
        public void Ctor_NonPositiveBudget_Throws(int costUsd, int timeoutMinutes)
        {
            var options = new ContractBudgetOptions { CostBudgetUsd = costUsd, TimeoutMinutes = timeoutMinutes };

            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => NewPlanner(options));
        }

        private static Planner NewPlanner(ContractBudgetOptions options)
            => new(TimeProvider.System, [], null, Options.Create(options));
    }
}
