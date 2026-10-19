using AQueen.App.DependencyInjection;
using AQueen.Types.Configurations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    // AB#809: RunWorkspace:AllowedWorkingRoots is a safety boundary. Empty = guard off
    // (valid); any relative or missing root fails options validation (ValidateOnStart).
    [TestClass]
    public class RunWorkspaceOptionsValidationTests
    {
        [TestMethod]
        public void Validate_NoRoots_IsValid()
        {
            // Retrieve
            var options = new RunWorkspaceOptions();

            // Capture
            var error = RunWorkspaceOptions.Validate(options);

            // Assert
            Assert.IsNull(error);
        }

        [TestMethod]
        public void Validate_ExistingAbsoluteRoot_IsValid()
        {
            // Retrieve
            var options = new RunWorkspaceOptions { AllowedWorkingRoots = [Path.GetTempPath()] };

            // Capture
            var error = RunWorkspaceOptions.Validate(options);

            // Assert
            Assert.IsNull(error);
        }

        [TestMethod]
        [DataRow("relative/dir")]
        [DataRow("   ")]
        public void Validate_NonAbsoluteRoot_NamesTheSetting(string root)
        {
            // Retrieve
            var options = new RunWorkspaceOptions { AllowedWorkingRoots = [Path.GetTempPath(), root] };

            // Capture
            var error = RunWorkspaceOptions.Validate(options);

            // Assert
            Assert.IsNotNull(error);
            StringAssert.Contains(error, "RunWorkspace:AllowedWorkingRoots");
            StringAssert.Contains(error, "not an absolute path");
        }

        [TestMethod]
        public void Validate_MissingRoot_NamesTheEntry()
        {
            // Retrieve
            var missing = Path.Combine(Path.GetTempPath(), $"aqueen-missing-{Guid.NewGuid():N}");
            var options = new RunWorkspaceOptions { AllowedWorkingRoots = [missing] };

            // Capture
            var error = RunWorkspaceOptions.Validate(options);

            // Assert
            Assert.IsNotNull(error);
            StringAssert.Contains(error, missing);
            StringAssert.Contains(error, "not an existing directory");
        }

        [TestMethod]
        public void AddConfigurations_RelativeRoot_FailsOptionsValidation()
        {
            // Retrieve
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["RunWorkspace:AllowedWorkingRoots:0"] = "relative/dir",
                })
                .Build();
            var services = new ServiceCollection();
            services.AddConfigurations(configuration);
            using var provider = services.BuildServiceProvider();

            // Capture
            var thrown = Assert.ThrowsExactly<OptionsValidationException>(
                () => provider.GetRequiredService<IOptions<RunWorkspaceOptions>>().Value);

            // Assert
            StringAssert.Contains(thrown.Message, "AllowedWorkingRoots");
        }

        // A scalar (RunWorkspace__AllowedWorkingRoots=D:\Git, or "a;b") would bind to an
        // empty list and silently turn the guard OFF; it must crash startup instead.
        [TestMethod]
        [DataRow(@"C:\")]
        [DataRow(@"C:\;D:\")]
        public void AddConfigurations_ScalarRoots_FailsStartup(string scalar)
        {
            // Retrieve
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["RunWorkspace:AllowedWorkingRoots"] = scalar,
                })
                .Build();
            var services = new ServiceCollection();

            // Capture
            var thrown = Assert.ThrowsExactly<InvalidOperationException>(() => services.AddConfigurations(configuration));

            // Assert
            StringAssert.Contains(thrown.Message, "RunWorkspace:AllowedWorkingRoots");
            StringAssert.Contains(thrown.Message, "must be a list");
        }

        // A misspelled key (AllowedWorkingRoot, no s) would also leave the guard OFF.
        [TestMethod]
        public void AddConfigurations_MisspelledRootsKey_FailsOptionsBinding()
        {
            // Retrieve
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["RunWorkspace:AllowedWorkingRoot:0"] = Path.GetTempPath(),
                })
                .Build();
            var services = new ServiceCollection();
            services.AddConfigurations(configuration);
            using var provider = services.BuildServiceProvider();

            // Capture
            var thrown = Assert.ThrowsExactly<InvalidOperationException>(
                () => provider.GetRequiredService<IOptions<RunWorkspaceOptions>>().Value);

            // Assert
            StringAssert.Contains(thrown.Message, "AllowedWorkingRoot");
        }
    }
}
