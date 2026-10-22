using AQueen.App.BackgroundTasks;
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
    // ADR-0022 (AB#766): ContractCompiler:Mode is Off by default; Shadow (Phase 3) and Live
    // (Phase 4) are accepted. The default stays Off until the Phase 5 gate.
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
        public void Validate_Live_IsValid()
        {
            // Retrieve
            var options = new ContractCompilerOptions { Mode = ContractCompilerMode.Live };

            // Capture
            var error = ContractCompilerOptions.Validate(options);

            // Assert
            Assert.IsNull(error);
        }

        [TestMethod]
        [DataRow(0, 900, "CompileTimeoutSeconds")]
        [DataRow(-1, 900, "CompileTimeoutSeconds")]
        [DataRow(120, 0, "ClarifyTimeoutSeconds")]
        [DataRow(120, -30, "ClarifyTimeoutSeconds")]
        public void Validate_NonPositiveLiveTimeouts_AreRejected(int compileSeconds, int clarifySeconds, string field)
        {
            // Retrieve
            var options = new ContractCompilerOptions
            {
                Mode = ContractCompilerMode.Live,
                CompileTimeoutSeconds = compileSeconds,
                ClarifyTimeoutSeconds = clarifySeconds,
            };

            // Capture
            var error = ContractCompilerOptions.Validate(options);

            // Assert
            Assert.IsNotNull(error);
            StringAssert.Contains(error, field);
            StringAssert.Contains(error, "must be positive");
        }

        [TestMethod]
        public void LiveClarifyTimeout_DefaultsShorterThanTheAskTimeout()
        {
            // Retrieve
            var compiler = new ContractCompilerOptions();
            var inbox = new InboxConsumerOptions();

            // Capture
            var clarify = compiler.ClarifyTimeoutSeconds;

            // Assert
            Assert.IsTrue(clarify > 0 && clarify < inbox.AnswerTimeoutSeconds, "a clarify wait holds the serial executor, so it is bounded below the ask timeout");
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
            StringAssert.Contains(error, "Off, Shadow or Live");
        }

        [TestMethod]
        public void AddAgentEngine_ModeLive_StartsAndResolvesTheLiveCompiler()
        {
            // Retrieve
            var services = EngineServices("Live");
            services.AddRunInfrastructure();
            using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();

            // Capture
            provider.GetRequiredService<IStartupValidator>().Validate();
            var live = scope.ServiceProvider.GetRequiredService<IContractCompilerLive>();

            // Assert
            Assert.IsInstanceOfType<ContractCompilerLive>(live);
            Assert.IsInstanceOfType<CommsCompilerRefusalNotifier>(provider.GetRequiredService<ICompilerRefusalNotifier>());
            Assert.AreEqual(
                ServiceLifetime.Scoped,
                services.Single(d => d.ServiceType == typeof(IContractCompilerLive)).Lifetime,
                "scoped like the Queen and the Planner it reads");
            Assert.AreEqual(ContractCompilerMode.Live, provider.GetRequiredService<IOptions<ContractCompilerOptions>>().Value.Mode);
        }

        [TestMethod]
        public void AddAgentEngine_ModeLiveWithAFallbackChain_Starts()
        {
            // Retrieve: Live spend IS the run's spend, so the Shadow-only fallback-chain guard does not apply.
            using var provider = EngineServices("Live", withFallbackChain: true).BuildServiceProvider();

            // Capture
            provider.GetRequiredService<IStartupValidator>().Validate();

            // Assert
            Assert.AreEqual(ContractCompilerMode.Live, provider.GetRequiredService<IOptions<ContractCompilerOptions>>().Value.Mode);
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
