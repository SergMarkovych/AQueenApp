using AQueen.App.DependencyInjection;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    // ADR-0025 D8: FeatureTasks:Enabled is off by default, and on only with ContractCompiler:Mode=Live;
    // a misspelled key or the flag with any other mode stops the host at boot.
    [TestClass]
    public class FeatureTasksOptionsValidationTests
    {
        [TestMethod]
        public void AddConfigurations_NoSection_FeatureTasksAreOff()
        {
            // Retrieve
            using var provider = Build([]);

            // Capture
            var options = provider.GetRequiredService<IOptions<FeatureTasksOptions>>().Value;

            // Assert
            Assert.IsFalse(options.Enabled);
        }

        [TestMethod]
        [DataRow(ContractCompilerMode.Off)]
        [DataRow(ContractCompilerMode.Shadow)]
        public void Validate_EnabledWithoutLive_IsRefused(ContractCompilerMode mode)
        {
            // Retrieve
            var options = new FeatureTasksOptions { Enabled = true };

            // Capture
            var error = FeatureTasksOptions.Validate(options, mode);

            // Assert
            Assert.IsNotNull(error);
            StringAssert.Contains(error, "ContractCompiler:Mode=Live");
        }

        [TestMethod]
        [DataRow(true, ContractCompilerMode.Live)]
        [DataRow(false, ContractCompilerMode.Off)]
        [DataRow(false, ContractCompilerMode.Shadow)]
        public void Validate_LiveOrFlagOff_IsValid(bool enabled, ContractCompilerMode mode)
        {
            // Retrieve
            var options = new FeatureTasksOptions { Enabled = enabled };

            // Capture
            var error = FeatureTasksOptions.Validate(options, mode);

            // Assert
            Assert.IsNull(error);
        }

        [TestMethod]
        public void AddConfigurations_EnabledWithModeOff_FailsStartupValidation()
        {
            // Retrieve
            using var provider = Build(new Dictionary<string, string> { ["FeatureTasks:Enabled"] = "true" });

            // Capture
            var thrown = Assert.ThrowsExactly<OptionsValidationException>(
                () => provider.GetRequiredService<IOptions<FeatureTasksOptions>>().Value);

            // Assert
            StringAssert.Contains(thrown.Message, "FeatureTasks:Enabled=true requires ContractCompiler:Mode=Live");
        }

        [TestMethod]
        public void AddConfigurations_EnabledWithLive_Binds()
        {
            // Retrieve
            using var provider = Build(new Dictionary<string, string>
            {
                ["FeatureTasks:Enabled"] = "true",
                ["ContractCompiler:Mode"] = "Live",
            });

            // Capture
            var options = provider.GetRequiredService<IOptions<FeatureTasksOptions>>().Value;

            // Assert
            Assert.IsTrue(options.Enabled);
        }

        [TestMethod]
        public void AddConfigurations_MisspelledKey_FailsOptionsBinding()
        {
            // Retrieve
            using var provider = Build(new Dictionary<string, string> { ["FeatureTasks:Enable"] = "true" });

            // Capture
            var thrown = Assert.ThrowsExactly<InvalidOperationException>(
                () => provider.GetRequiredService<IOptions<FeatureTasksOptions>>().Value);

            // Assert
            StringAssert.Contains(thrown.Message, "Enable");
        }

        private static ServiceProvider Build(Dictionary<string, string> values)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddConfigurations(configuration);
            services.Configure<ContractCompilerOptions>(configuration.GetSection(ContractCompilerOptions.SectionName));
            return services.BuildServiceProvider();
        }
    }
}
