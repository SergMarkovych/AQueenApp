using System.Collections.Generic;
using AQueen.App.DependencyInjection;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#794: terminal re-verify no longer promotes a resource-capped run, so the only
    // remaining route from a cap to Success was an operator listing the cap in
    // EscalationSettings:WalledConditions. That config, and any typo the binder would
    // silently drop, must crash startup.
    [TestClass]
    public class EscalationConfigValidationTests
    {
        [TestMethod]
        [DataRow("TimeoutExceeded")]
        [DataRow("tokenBudgetExceeded")]
        [DataRow("CostBudgetExceeded")]
        [DataRow(" TimeoutExceeded ")]
        public void AddConfigurations_ResourceCapInWalledConditions_Throws(string cap)
        {
            var configuration = Config(("EscalationSettings:WalledConditions:0", "Stuck"), ("EscalationSettings:WalledConditions:1", cap));

            var ex = Assert.ThrowsExactly<System.InvalidOperationException>(
                () => new ServiceCollection().AddConfigurations(configuration));

            StringAssert.Contains(ex.Message, cap);
            StringAssert.Contains(ex.Message, "resource cap");
        }

        // The binder parses enums like Enum.Parse, so a cap's number binds to the cap.
        [TestMethod]
        [DataRow((int)StopCondition.TimeoutExceeded)]
        [DataRow((int)StopCondition.TokenBudgetExceeded)]
        [DataRow((int)StopCondition.CostBudgetExceeded)]
        public void AddConfigurations_NumericResourceCapInWalledConditions_Throws(int capValue)
        {
            var raw = capValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var configuration = Config(("EscalationSettings:WalledConditions:0", raw));

            var ex = Assert.ThrowsExactly<System.InvalidOperationException>(
                () => new ServiceCollection().AddConfigurations(configuration));

            StringAssert.Contains(ex.Message, $"'{raw}'");
            StringAssert.Contains(ex.Message, "resource cap");
        }

        // A comma list ORs the members: two escalatable names can add up to a cap.
        [TestMethod]
        public void AddConfigurations_CombinedNamesThatOrToACap_Throws()
        {
            const string raw = "ContractViolated, MaxStepsExceeded";
            var combined = (StopCondition)((int)StopCondition.ContractViolated | (int)StopCondition.MaxStepsExceeded);
            var configuration = Config(("EscalationSettings:WalledConditions:0", raw));

            var ex = Assert.ThrowsExactly<System.InvalidOperationException>(
                () => new ServiceCollection().AddConfigurations(configuration));

            Assert.AreEqual(StopCondition.TimeoutExceeded, combined, "Precondition: the two members OR to a cap.");
            StringAssert.Contains(ex.Message, $"'{raw}'");
            StringAssert.Contains(ex.Message, "resource cap");
        }

        [TestMethod]
        [DataRow("stalled")]
        [DataRow("99")]
        public void AddConfigurations_UnknownWalledCondition_Throws(string raw)
        {
            var configuration = Config(("EscalationSettings:WalledConditions:0", raw));

            var ex = Assert.ThrowsExactly<System.InvalidOperationException>(
                () => new ServiceCollection().AddConfigurations(configuration));

            StringAssert.Contains(ex.Message, $"'{raw}'");
            StringAssert.Contains(ex.Message, "is not a StopCondition");
        }

        [TestMethod]
        public void AddConfigurations_NonCapWalledConditions_BindAsConfigured()
        {
            var configuration = Config(
                ("EscalationSettings:Enabled", "true"),
                ("EscalationSettings:WalledConditions:0", "Stuck"),
                ("EscalationSettings:WalledConditions:1", "MaxStepsExceeded"));
            var services = new ServiceCollection();

            services.AddConfigurations(configuration);
            using var provider = services.BuildServiceProvider();
            var settings = provider.GetRequiredService<IOptions<EscalationSettings>>().Value;

            Assert.IsTrue(settings.Enabled);
            CollectionAssert.AreEqual(
                new[] { StopCondition.Stuck, StopCondition.MaxStepsExceeded },
                settings.WalledConditions);
        }

        [TestMethod]
        public void AddConfigurations_NoWalledConditions_DoesNotThrow()
        {
            var services = new ServiceCollection();

            services.AddConfigurations(Config());
            using var provider = services.BuildServiceProvider();

            Assert.IsNull(provider.GetRequiredService<IOptions<EscalationSettings>>().Value.WalledConditions);
        }

        // AB#823: DelegateModel is passed to the CLI as the value of --model, so a value the CLI
        // would read as another option, or one carrying whitespace, crashes startup.
        [TestMethod]
        [DataRow("--add-dir")]
        [DataRow("-x")]
        [DataRow("claude opus")]
        [DataRow(" sonnet")]
        [DataRow("sonnet\t")]
        public void AddConfigurations_MalformedDelegateModel_Throws(string raw)
        {
            var configuration = Config(("EscalationSettings:DelegateModel", raw));

            var ex = Assert.ThrowsExactly<System.InvalidOperationException>(
                () => new ServiceCollection().AddConfigurations(configuration));

            StringAssert.Contains(ex.Message, "EscalationSettings:DelegateModel");
        }

        [TestMethod]
        [DataRow("claude-sonnet-4-5")]
        [DataRow("opus")]
        [DataRow("claude-opus-4-1[1m]")]
        public void AddConfigurations_WellFormedDelegateModel_Binds(string raw)
        {
            var services = new ServiceCollection();

            services.AddConfigurations(Config(("EscalationSettings:DelegateModel", raw)));
            using var provider = services.BuildServiceProvider();

            Assert.AreEqual(raw, provider.GetRequiredService<IOptions<EscalationSettings>>().Value.DelegateModel);
        }

        // Blank is unset, as for ClaudeCliDelegateSettings:Model: the delegate's own model runs.
        [TestMethod]
        [DataRow("")]
        [DataRow("   ")]
        public void AddConfigurations_BlankDelegateModel_IsUnset(string raw)
        {
            var services = new ServiceCollection();

            services.AddConfigurations(Config(("EscalationSettings:DelegateModel", raw)));
            using var provider = services.BuildServiceProvider();

            Assert.IsTrue(string.IsNullOrWhiteSpace(provider.GetRequiredService<IOptions<EscalationSettings>>().Value.DelegateModel));
        }

        private static IConfiguration Config(params (string Key, string Value)[] entries)
        {
            var data = new Dictionary<string, string>();
            foreach (var (key, value) in entries)
            {
                data[key] = value;
            }
            return new ConfigurationBuilder().AddInMemoryCollection(data).Build();
        }
    }
}
