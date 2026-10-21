using AQueen.App.DependencyInjection;
using AQueen.App.Engine.Deliberation;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    // ADR-0022 Phase 3 (AB#766): ContractCompiler:Mode is Off by default, Shadow is accepted,
    // and Live (Phase 4) must stop the host at boot rather than run as something else.
    [TestClass]
    public class ContractCompilerOptionsValidationTests
    {
        [TestMethod]
        public void Defaults_AreOff_AndValid()
        {
            // Retrieve
            var options = new ContractCompilerOptions();

            // Capture
            var error = ContractCompilerOptions.Validate(options);

            // Assert
            Assert.AreEqual(ContractCompilerMode.Off, options.Mode);
            Assert.IsNull(error);
        }

        [TestMethod]
        public void Validate_Shadow_IsValid()
        {
            // Retrieve
            var options = new ContractCompilerOptions { Mode = ContractCompilerMode.Shadow };

            // Capture
            var error = ContractCompilerOptions.Validate(options);

            // Assert
            Assert.IsNull(error);
        }

        [TestMethod]
        public void Validate_Live_NamesPhase4()
        {
            // Retrieve
            var options = new ContractCompilerOptions { Mode = ContractCompilerMode.Live };

            // Capture
            var error = ContractCompilerOptions.Validate(options);

            // Assert
            Assert.IsNotNull(error);
            StringAssert.Contains(error, "ContractCompiler:Mode=Live");
            StringAssert.Contains(error, "Phase 4");
        }

        [TestMethod]
        [DataRow(0, "1")]
        [DataRow(-5, "1")]
        [DataRow(60, "0")]
        [DataRow(60, "-0.5")]
        public void Validate_NonPositiveShadowEnvelope_IsRejected(int timeoutSeconds, string budgetUsd)
        {
            // Retrieve
            var options = new ContractCompilerOptions
            {
                Mode = ContractCompilerMode.Shadow,
                ShadowTimeoutSeconds = timeoutSeconds,
                ShadowCostBudgetUsd = decimal.Parse(budgetUsd, System.Globalization.CultureInfo.InvariantCulture),
            };

            // Capture
            var error = ContractCompilerOptions.Validate(options);

            // Assert
            Assert.IsNotNull(error);
            StringAssert.Contains(error, "must be positive");
        }

        [TestMethod]
        public void Validate_UndefinedMode_IsRejected()
        {
            // Retrieve
            var options = new ContractCompilerOptions { Mode = (ContractCompilerMode)42 };

            // Capture
            var error = ContractCompilerOptions.Validate(options);

            // Assert
            Assert.IsNotNull(error);
            StringAssert.Contains(error, "Off or Shadow");
        }

        [TestMethod]
        public void AddAgentEngine_ModeLive_FailsStartupValidation()
        {
            // Retrieve
            using var provider = BuildEngineProvider("Live");

            // Capture
            var thrown = Assert.ThrowsExactly<OptionsValidationException>(
                () => provider.GetRequiredService<IStartupValidator>().Validate());

            // Assert
            StringAssert.Contains(thrown.Message, "Phase 4");
        }

        [TestMethod]
        public void AddAgentEngine_ModeShadow_StartsAndResolvesTheShadow()
        {
            // Retrieve
            var services = EngineServices("Shadow");
            using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();

            // Capture
            provider.GetRequiredService<IStartupValidator>().Validate();
            var shadow = scope.ServiceProvider.GetRequiredService<IContractCompilerShadow>();

            // Assert
            Assert.IsInstanceOfType<ContractCompilerShadow>(shadow);
            Assert.AreEqual(
                ServiceLifetime.Scoped,
                services.Single(d => d.ServiceType == typeof(IContractCompilerShadow)).Lifetime,
                "scoped like the Planner and RunStore-writing roles it sits beside");
            Assert.AreEqual(ContractCompilerMode.Shadow, provider.GetRequiredService<IOptions<ContractCompilerOptions>>().Value.Mode);
        }

        // FallbackGateway's provider budgets and breakers are host-wide (FallbackGateway.cs), so a
        // shadow call could drain a real run's provider cap or open its breaker.
        [TestMethod]
        public void AddAgentEngine_ShadowWithAFallbackChain_FailsStartupValidation()
        {
            // Retrieve
            using var provider = EngineServices("Shadow", withFallbackChain: true).BuildServiceProvider();

            // Capture
            var thrown = Assert.ThrowsExactly<OptionsValidationException>(
                () => provider.GetRequiredService<IStartupValidator>().Validate());

            // Assert
            StringAssert.Contains(thrown.Message, "Mode=Shadow cannot run with GatewayResilience:FallbackChain");
            StringAssert.Contains(thrown.Message, "circuit breakers");
        }

        [TestMethod]
        public void AddAgentEngine_OffWithAFallbackChain_Starts()
        {
            // Retrieve
            using var provider = EngineServices("Off", withFallbackChain: true).BuildServiceProvider();

            // Capture
            provider.GetRequiredService<IStartupValidator>().Validate();

            // Assert
            Assert.AreEqual(ContractCompilerMode.Off, provider.GetRequiredService<IOptions<ContractCompilerOptions>>().Value.Mode);
        }

        private static ServiceProvider BuildEngineProvider(string mode) => EngineServices(mode).BuildServiceProvider();

        private static ServiceCollection EngineServices(string mode, bool withFallbackChain = false)
        {
            var settings = new Dictionary<string, string>
            {
                ["ModelGateway:Provider"] = "anthropic",
                ["ContractCompiler:Mode"] = mode,
            };
            if (withFallbackChain)
            {
                settings["GatewayResilience:FallbackChain:0"] = "anthropic";
                settings["GatewayResilience:FallbackChain:1"] = "ollama";
            }
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(settings)
                .Build();
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddLogging();
            services.AddConfigurations(configuration);
            services.AddApplicationServices();
            services.AddAgentEngine(configuration);
            return services;
        }
    }
}
