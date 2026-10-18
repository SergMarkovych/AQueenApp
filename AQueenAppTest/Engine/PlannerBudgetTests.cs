using System.Globalization;
using AQueen.App.DependencyInjection;
using AQueen.App.Engine.Baseline;
using AQueen.App.Engine.Deliberation;
using AQueen.Types.Configurations;
using AQueen.Types.Ids;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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

        [TestMethod]
        [DataRow("0.001", "0.001")]
        [DataRow("1.999", "1.999")]
        [DataRow("2.5", "2.50")]
        public void Plan_SubCentOrPreciseBudget_SealsWithoutRounding(string configured, string expected)
        {
            var options = new ContractBudgetOptions { CostBudgetUsd = decimal.Parse(configured, CultureInfo.InvariantCulture) };

            var contract = NewPlanner(options).Plan("make the failing tests pass", _tempDir, Ulid.New());

            Assert.AreEqual(expected, contract.CostBudget.Amount);
        }

        [TestMethod]
        public void BaselineBuild_WithBudgetOptions_SealsSameBudgetsAsPlanner()
        {
            var options = Options.Create(new ContractBudgetOptions { CostBudgetUsd = 5m, TimeoutMinutes = 15 });

            var baseline = new BaselineContractBuilder(TimeProvider.System, options).Build("fix it", _tempDir, Ulid.New());
            var governed = new Planner(TimeProvider.System, [], null, options).Plan("fix it", _tempDir, Ulid.New());

            Assert.AreEqual(governed.CostBudget, baseline.CostBudget);
            Assert.AreEqual(governed.Timeout, baseline.Timeout);
            Assert.AreEqual("5.00", baseline.CostBudget.Amount);
        }

        [TestMethod]
        public void BaselineBuild_WithoutBudgetOptions_KeepsOriginalDefaults()
        {
            var contract = new BaselineContractBuilder().Build("fix it", _tempDir, Ulid.New());

            Assert.AreEqual("1.00", contract.CostBudget.Amount);
            Assert.AreEqual(TimeSpan.FromMinutes(5), contract.Timeout.Value);
        }

        [TestMethod]
        public void BaselineCtor_NonPositiveBudget_Throws()
        {
            var options = Options.Create(new ContractBudgetOptions { CostBudgetUsd = 0m });

            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new BaselineContractBuilder(TimeProvider.System, options));
        }

        [TestMethod]
        public void AgentEngine_ConfiguredBudgets_ReachPlannerAndBaselineThroughContainer()
        {
            using var provider = BuildEngineProvider(new() { ["ContractBudgets:CostBudgetUsd"] = "5", ["ContractBudgets:TimeoutMinutes"] = "15" });
            using var scope = provider.CreateScope();

            var governed = scope.ServiceProvider.GetRequiredService<Planner>().Plan("fix it", _tempDir, Ulid.New());
            var baseline = scope.ServiceProvider.GetRequiredService<BaselineContractBuilder>().Build("fix it", _tempDir, Ulid.New());

            Assert.AreEqual("5.00", governed.CostBudget.Amount);
            Assert.AreEqual(TimeSpan.FromMinutes(15), governed.Timeout.Value);
            Assert.AreEqual(governed.CostBudget, baseline.CostBudget);
            Assert.AreEqual(governed.Timeout, baseline.Timeout);
        }

        [TestMethod]
        [DataRow("ContractBudgets:TimeoutMinutes", "0")]
        [DataRow("ContractBudgets:CostBudgetUsd", "-1")]
        [DataRow("ContractBudgets:CostBudgetUsd", "abc")]
        public void AgentEngine_InvalidBudget_FailsStartupValidation(string key, string value)
        {
            using var provider = BuildEngineProvider(new() { [key] = value });

            var validator = provider.GetRequiredService<IStartupValidator>();

            Assert.Throws<Exception>(validator.Validate);
        }

        // Same engine composition IExecutionAntRegistrationTests uses (Startup's
        // subgraph); "anthropic" builds no HttpClient and makes no network call.
        private static ServiceProvider BuildEngineProvider(Dictionary<string, string?> overrides)
        {
            var settings = new Dictionary<string, string?>
            {
                ["ModelGateway:Provider"] = "anthropic",
                ["CommsClient:BaseAddress"] = "http://localhost:9/",
                ["Approval:ChannelId"] = "test-channel",
                ["Approval:PolicyName"] = "test-policy",
            };
            foreach (var (key, value) in overrides)
            {
                settings[key] = value;
            }
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddLogging();
            services.AddConfigurations(configuration);
            services.AddApplicationServices();
            services.AddExternalHelpers(configuration);
            services.AddAgentEngine(configuration);
            return services.BuildServiceProvider();
        }

        private static Planner NewPlanner(ContractBudgetOptions options)
            => new(TimeProvider.System, [], null, Options.Create(options));
    }
}
