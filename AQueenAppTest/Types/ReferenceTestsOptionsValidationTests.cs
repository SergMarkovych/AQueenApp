using AQueen.App.DependencyInjection;
using AQueen.Types.Configurations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    // AB#818: ReferenceTests:HoldoutRoots / AllowedCommands are a safety boundary.
    // Empty roots = fixture reference tests refused (valid config); a relative or
    // network root, a malformed command, a scalar list or a misspelled key fails
    // startup the way RunWorkspace:AllowedWorkingRoots does.
    [TestClass]
    public class ReferenceTestsOptionsValidationTests
    {
        [TestMethod]
        public void Validate_Empty_IsValid()
        {
            // Retrieve
            var options = new ReferenceTestsOptions();

            // Capture
            var error = ReferenceTestsOptions.Validate(options);

            // Assert
            Assert.IsNull(error);
        }

        [TestMethod]
        public void Validate_ExistingAbsoluteRootAndDefaultCommand_IsValid()
        {
            // Retrieve
            var options = new ReferenceTestsOptions { HoldoutRoots = [Path.GetTempPath()], AllowedCommands = ["dotnet test"] };

            // Capture
            var error = ReferenceTestsOptions.Validate(options);

            // Assert
            Assert.IsNull(error);
        }

        // A root that does not exist yet admits nothing, so it is not a boot failure
        // (the Development default names a machine-specific repo path).
        [TestMethod]
        public void Validate_MissingAbsoluteRoot_IsValid()
        {
            // Retrieve
            var missing = Path.Combine(Path.GetTempPath(), $"aqueen-missing-{Guid.NewGuid():N}");
            var options = new ReferenceTestsOptions { HoldoutRoots = [missing] };

            // Capture
            var error = ReferenceTestsOptions.Validate(options);

            // Assert
            Assert.IsNull(error);
        }

        [TestMethod]
        [DataRow("relative/dir")]
        [DataRow("   ")]
        [DataRow(@"C:relative")]
        public void Validate_NonAbsoluteRoot_NamesTheSetting(string root)
        {
            // Retrieve
            var options = new ReferenceTestsOptions { HoldoutRoots = [Path.GetTempPath(), root] };

            // Capture
            var error = ReferenceTestsOptions.Validate(options);

            // Assert
            Assert.IsNotNull(error);
            StringAssert.Contains(error, "ReferenceTests:HoldoutRoots");
            StringAssert.Contains(error, "not an absolute path");
        }

        [TestMethod]
        [DataRow(@"\\server\share\fixtures")]
        [DataRow(@"\\?\C:\fixtures")]
        public void Validate_NetworkOrDeviceRoot_NamesTheSetting(string root)
        {
            // Retrieve
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("UNC and device paths are Windows path forms.");
            }

            var options = new ReferenceTestsOptions { HoldoutRoots = [root] };

            // Capture
            var error = ReferenceTestsOptions.Validate(options);

            // Assert
            Assert.IsNotNull(error);
            StringAssert.Contains(error, "network or device path");
        }

        [TestMethod]
        [DataRow("dotnet")]
        [DataRow("dotnet test --no-build")]
        [DataRow(@"C:\x\dotnet.exe test")]
        [DataRow("./dotnet test")]
        [DataRow("dotnet te;st")]
        [DataRow("")]
        public void Validate_MalformedAllowedCommand_NamesTheSetting(string command)
        {
            // Retrieve
            var options = new ReferenceTestsOptions { AllowedCommands = [command] };

            // Capture
            var error = ReferenceTestsOptions.Validate(options);

            // Assert
            Assert.IsNotNull(error);
            StringAssert.Contains(error, "ReferenceTests:AllowedCommands");
        }

        [TestMethod]
        public void AddConfigurations_RelativeHoldoutRoot_FailsOptionsValidation()
        {
            // Retrieve
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["ReferenceTests:HoldoutRoots:0"] = "relative/dir",
                })
                .Build();
            var services = new ServiceCollection();
            services.AddConfigurations(configuration);
            using var provider = services.BuildServiceProvider();

            // Capture
            var thrown = Assert.ThrowsExactly<OptionsValidationException>(
                () => provider.GetRequiredService<IOptions<ReferenceTestsOptions>>().Value);

            // Assert
            StringAssert.Contains(thrown.Message, "ReferenceTests:HoldoutRoots entry 'relative/dir' is not an absolute path");
        }

        // The startup message names the bad entry, escaped: a newline in configuration
        // text cannot forge a log line.
        [TestMethod]
        public void AddConfigurations_BadEntryWithNewline_MessageIsEscaped()
        {
            // Retrieve
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["ReferenceTests:HoldoutRoots:0"] = "rel\nFORGED",
                })
                .Build();
            var services = new ServiceCollection();
            services.AddConfigurations(configuration);
            using var provider = services.BuildServiceProvider();

            // Capture
            var thrown = Assert.ThrowsExactly<OptionsValidationException>(
                () => provider.GetRequiredService<IOptions<ReferenceTestsOptions>>().Value);

            // Assert
            StringAssert.Contains(thrown.Message, @"'rel\nFORGED'");
            Assert.IsFalse(thrown.Message.Contains('\n', StringComparison.Ordinal));
        }

        [TestMethod]
        public void AddConfigurations_MalformedAllowedCommand_FailsOptionsValidation()
        {
            // Retrieve
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["ReferenceTests:AllowedCommands:0"] = "curl",
                })
                .Build();
            var services = new ServiceCollection();
            services.AddConfigurations(configuration);
            using var provider = services.BuildServiceProvider();

            // Capture
            var thrown = Assert.ThrowsExactly<OptionsValidationException>(
                () => provider.GetRequiredService<IOptions<ReferenceTestsOptions>>().Value);

            // Assert
            StringAssert.Contains(thrown.Message, "ReferenceTests:AllowedCommands entry 'curl'");
        }

        [TestMethod]
        public void AddConfigurations_ListedRootsAndCommands_Bind()
        {
            // Retrieve
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["ReferenceTests:HoldoutRoots:0"] = Path.GetTempPath(),
                    ["ReferenceTests:AllowedCommands:0"] = "dotnet test",
                })
                .Build();
            var services = new ServiceCollection();
            services.AddConfigurations(configuration);
            using var provider = services.BuildServiceProvider();

            // Capture
            var options = provider.GetRequiredService<IOptions<ReferenceTestsOptions>>().Value;

            // Assert
            CollectionAssert.AreEqual(new[] { Path.GetTempPath() }, options.HoldoutRoots);
            CollectionAssert.AreEqual(new[] { "dotnet test" }, options.AllowedCommands);
        }

        // A scalar (ReferenceTests__HoldoutRoots=D:\x) would bind to an empty list;
        // it must crash startup instead.
        [TestMethod]
        [DataRow("HoldoutRoots", @"C:\")]
        [DataRow("HoldoutRoots", @"C:\;D:\")]
        [DataRow("AllowedCommands", "dotnet test")]
        public void AddConfigurations_ScalarList_FailsStartup(string key, string scalar)
        {
            // Retrieve
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    [$"ReferenceTests:{key}"] = scalar,
                })
                .Build();
            var services = new ServiceCollection();

            // Capture
            var thrown = Assert.ThrowsExactly<InvalidOperationException>(() => services.AddConfigurations(configuration));

            // Assert
            StringAssert.Contains(thrown.Message, $"ReferenceTests:{key}");
            StringAssert.Contains(thrown.Message, "must be a list");
        }

        // A misspelled key (HoldoutRoot, no s) would leave the roots empty.
        [TestMethod]
        public void AddConfigurations_MisspelledRootsKey_FailsOptionsBinding()
        {
            // Retrieve
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["ReferenceTests:HoldoutRoot:0"] = Path.GetTempPath(),
                })
                .Build();
            var services = new ServiceCollection();
            services.AddConfigurations(configuration);
            using var provider = services.BuildServiceProvider();

            // Capture
            var thrown = Assert.ThrowsExactly<InvalidOperationException>(
                () => provider.GetRequiredService<IOptions<ReferenceTestsOptions>>().Value);

            // Assert
            StringAssert.Contains(thrown.Message, "HoldoutRoot");
        }
    }
}
