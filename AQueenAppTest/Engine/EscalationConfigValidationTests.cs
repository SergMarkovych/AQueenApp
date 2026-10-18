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
        public void AddConfigurations_ResourceCapInWalledConditions_Throws(string cap)
        {
            var configuration = Config(("EscalationSettings:WalledConditions:0", "Stuck"), ("EscalationSettings:WalledConditions:1", cap));

            var ex = Assert.ThrowsExactly<System.InvalidOperationException>(
                () => new ServiceCollection().AddConfigurations(configuration));

            StringAssert.Contains(ex.Message, cap);
            StringAssert.Contains(ex.Message, "resource cap");
        }

        [TestMethod]
        public void AddConfigurations_UnknownWalledCondition_Throws()
        {
            var configuration = Config(("EscalationSettings:WalledConditions:0", "stalled"));

            var ex = Assert.ThrowsExactly<System.InvalidOperationException>(
                () => new ServiceCollection().AddConfigurations(configuration));

            StringAssert.Contains(ex.Message, "'stalled'");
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
