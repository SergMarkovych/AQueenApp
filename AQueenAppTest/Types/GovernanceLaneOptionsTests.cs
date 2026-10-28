using AQueen.App.BackgroundTasks;
using AQueen.App.DependencyInjection;
using AQueen.App.Engine.Repair;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    // ADR-0023 Phase 2: GovernanceLanes:LightLaneEnabled is off unless set; a misspelled key
    // fails instead of silently leaving the lane off.
    [TestClass]
    public class GovernanceLaneOptionsTests
    {
        [TestMethod]
        public void AddConfigurations_NoSection_LightLaneIsOff()
        {
            // Retrieve
            using var provider = Build(new Dictionary<string, string>());

            // Capture
            var options = provider.GetRequiredService<IOptions<GovernanceLaneOptions>>().Value;

            // Assert
            Assert.IsFalse(options.LightLaneEnabled);
        }

        [TestMethod]
        public void AddConfigurations_BindsTheSwitch()
        {
            // Retrieve
            using var provider = Build(new Dictionary<string, string>
            {
                ["GovernanceLanes:LightLaneEnabled"] = "true",
                ["GovernanceLanes:RunCodeIsolationAttested"] = "true",
            });

            // Capture
            var options = provider.GetRequiredService<IOptions<GovernanceLaneOptions>>().Value;

            // Assert
            Assert.IsTrue(options.LightLaneEnabled);
            Assert.IsTrue(options.RunCodeIsolationAttested);
        }

        // ADR-0023 "Enablement prerequisite": same-user run code can read the ledger key, so the
        // Light lane cannot be switched on without the run-code isolation attestation.
        [TestMethod]
        public void Startup_LightLaneEnabled_WithoutIsolationAttestation_Fails()
        {
            // Retrieve
            using var provider = Build(new Dictionary<string, string> { ["GovernanceLanes:LightLaneEnabled"] = "true" });

            // Capture
            var thrown = Assert.Throws<Exception>(() => provider.GetRequiredService<IStartupValidator>().Validate());

            // Assert
            var message = thrown.ToString();
            StringAssert.Contains(message, "GovernanceLanes:LightLaneEnabled");
            StringAssert.Contains(message, "GovernanceLanes:RunCodeIsolationAttested");
            StringAssert.Contains(message, "0023-risk-tiered-governance-lanes.md");
        }

        [TestMethod]
        [DataRow("true", "true")]
        [DataRow("false", "false")]
        [DataRow("false", "true")]
        public void Startup_AttestedOrSwitchOff_Starts(string enabled, string attested)
        {
            // Retrieve
            using var provider = Build(new Dictionary<string, string>
            {
                ["GovernanceLanes:LightLaneEnabled"] = enabled,
                ["GovernanceLanes:RunCodeIsolationAttested"] = attested,
            });

            // Capture + Assert
            provider.GetRequiredService<IStartupValidator>().Validate();
        }

        [TestMethod]
        public void AddConfigurations_MisspelledKey_FailsOptionsBinding()
        {
            // Retrieve
            using var provider = Build(new Dictionary<string, string> { ["GovernanceLanes:LightLaneEnable"] = "true" });

            // Capture
            var thrown = Assert.ThrowsExactly<InvalidOperationException>(
                () => provider.GetRequiredService<IOptions<GovernanceLaneOptions>>().Value);

            // Assert
            StringAssert.Contains(thrown.Message, "LightLaneEnable");
        }

        // The hosted drain survives a failing audit: the failure is logged, never rethrown.
        [TestMethod]
        public async Task LightLaneAuditService_FailingAudit_DoesNotStopTheDrain()
        {
            // Retrieve
            var services = new ServiceCollection();
            services.AddScoped<ILightLaneAuditor, ThrowingAuditor>();
            using var provider = services.BuildServiceProvider();
            var queue = AQueen.Tests.TestBase.LightLanes.Queue(new AQueen.App.Engine.Persistence.RunStore(Path.Combine(Path.GetTempPath(), $"aqueen-runs-{Guid.NewGuid():N}")));
            using var service = new LightLaneAuditService(
                queue, provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<LightLaneAuditService>.Instance);

            // Capture + Assert
            await service.AuditOneAsync(
                new LightLaneAuditRequest(Ulid.New(), null, null, OutcomeResult.Success, null, null, null, null, null, null, null),
                CancellationToken.None).ConfigureAwait(false);
        }

        // AB#715 Phase 3: the bench-only override exists ONLY as the host's --bench-non-isolated
        // switch, and only on a Development host. Same-user run code can set env vars, so no
        // configuration key may turn it on: the old key fails startup.
        [TestMethod]
        [DataRow("Development")]
        [DataRow("development")]
        public void Startup_BenchSwitch_Development_LightLaneIsOn_AndRunsAreStampedNonIsolated(string environmentName)
        {
            // Retrieve
            using var provider = Build(LightOn(), environmentName, benchSwitch: true);

            // Capture
            provider.GetRequiredService<IStartupValidator>().Validate();
            var options = provider.GetRequiredService<IOptions<GovernanceLaneOptions>>().Value;

            // Assert
            Assert.IsTrue(options.LightLaneEnabled);
            Assert.IsFalse(options.RunCodeIsolationAttested);
            Assert.AreEqual(RunIsolation.NonIsolated, GovernanceLaneOptions.IsolationStamp(options, benchSwitch: true));
        }

        [TestMethod]
        [DataRow("Production")]
        [DataRow("Staging")]
        [DataRow("Test")]
        public void Startup_BenchSwitch_OutsideDevelopment_Fails(string environmentName)
        {
            // Retrieve
            using var provider = Build(LightOn(), environmentName, benchSwitch: true);

            // Capture
            var thrown = Assert.Throws<Exception>(() => provider.GetRequiredService<IStartupValidator>().Validate());

            // Assert
            var message = thrown.ToString();
            StringAssert.Contains(message, BenchNonIsolatedSwitch.Argument);
            StringAssert.Contains(message, "Development");
            StringAssert.Contains(message, $"'{environmentName}'");
            StringAssert.Contains(message, "AB#845");
        }

        // Program.Main reads the options before the migration, so the host stops there too.
        [TestMethod]
        public void BenchSwitch_Production_ReadingTheOptions_Fails()
        {
            // Retrieve
            using var provider = Build(LightOn(), "Production", benchSwitch: true);

            // Capture
            var thrown = Assert.ThrowsExactly<OptionsValidationException>(
                () => provider.GetRequiredService<IOptions<GovernanceLaneOptions>>().Value);

            // Assert
            StringAssert.Contains(thrown.Message, BenchNonIsolatedSwitch.Argument);
        }

        // A container with no host environment cannot prove it is Development: fail closed.
        [TestMethod]
        public void Startup_BenchSwitch_NoHostEnvironment_Fails()
        {
            // Retrieve
            using var provider = Build(LightOn(), environmentName: null, benchSwitch: true);

            // Capture
            var thrown = Assert.Throws<Exception>(() => provider.GetRequiredService<IStartupValidator>().Validate());

            // Assert
            StringAssert.Contains(thrown.ToString(), "'unknown'");
        }

        [TestMethod]
        public void Startup_BenchSwitch_WithIsolationAttested_Fails()
        {
            // Retrieve
            var values = LightOn();
            values["GovernanceLanes:RunCodeIsolationAttested"] = "true";
            using var provider = Build(values, "Development", benchSwitch: true);

            // Capture
            var thrown = Assert.Throws<Exception>(() => provider.GetRequiredService<IStartupValidator>().Validate());

            // Assert
            var message = thrown.ToString();
            StringAssert.Contains(message, $"{BenchNonIsolatedSwitch.Argument} contradicts");
            StringAssert.Contains(message, "GovernanceLanes:RunCodeIsolationAttested=true");
        }

        // The removed config key, from appsettings or an env var, never turns the override on: its
        // mere presence fails startup, in every environment, whatever its value.
        [TestMethod]
        [DataRow("true", "Development")]
        [DataRow("false", "Development")]
        [DataRow("true", "Production")]
        public void AddConfigurations_BenchOverrideConfigKey_FailsStartup(string value, string environmentName)
        {
            // Retrieve
            var values = LightOn();
            values["GovernanceLanes:BenchNonIsolatedOverride"] = value;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            var services = new ServiceCollection();
            services.AddSingleton<IHostEnvironment>(new TestHostEnvironment(environmentName));

            // Capture
            var thrown = Assert.ThrowsExactly<InvalidOperationException>(() => services.AddConfigurations(configuration));

            // Assert
            StringAssert.Contains(thrown.Message, "GovernanceLanes:BenchNonIsolatedOverride");
            StringAssert.Contains(thrown.Message, BenchNonIsolatedSwitch.Argument);
        }

        [TestMethod]
        public void AddConfigurations_BenchOverrideEnvVar_FailsStartup()
        {
            // Retrieve
            const string name = "GovernanceLanes__BenchNonIsolatedOverride";
            var previous = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, "true");
            try
            {
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(LightOn()).AddEnvironmentVariables().Build();

                // Capture
                var thrown = Assert.ThrowsExactly<InvalidOperationException>(() => new ServiceCollection().AddConfigurations(configuration));

                // Assert
                StringAssert.Contains(thrown.Message, BenchNonIsolatedSwitch.Argument);
            }
            finally
            {
                Environment.SetEnvironmentVariable(name, previous);
            }
        }

        // Without the switch the attestation requirement is unchanged, Development included.
        [TestMethod]
        [DataRow("none")]
        [DataRow("Development")]
        [DataRow("Production")]
        public void Startup_NoSwitch_LightLaneWithoutAttestation_StillFails(string environmentName)
        {
            // Retrieve
            using var provider = Build(LightOn(), environmentName == "none" ? null : environmentName);

            // Capture
            var thrown = Assert.Throws<Exception>(() => provider.GetRequiredService<IStartupValidator>().Validate());

            // Assert
            StringAssert.Contains(thrown.ToString(), "GovernanceLanes:LightLaneEnabled=true requires GovernanceLanes:RunCodeIsolationAttested=true");
        }

        // The stamp is always positive: attested hosts say so, every other host says non-isolated.
        [TestMethod]
        [DataRow(true, false, RunIsolation.IsolatedAttested)]
        [DataRow(false, false, RunIsolation.NonIsolated)]
        [DataRow(false, true, RunIsolation.NonIsolated)]
        public void IsolationStamp_IsAlwaysPositive(bool attested, bool benchSwitch, RunIsolation expected)
        {
            // Retrieve
            var options = new GovernanceLaneOptions { RunCodeIsolationAttested = attested };

            // Capture
            var stamp = GovernanceLaneOptions.IsolationStamp(options, benchSwitch);

            // Assert
            Assert.AreEqual(expected, stamp);
        }

        [TestMethod]
        public void BenchSwitch_FromArgs_StripsTheSwitchAndKeepsTheRest()
        {
            // Retrieve
            string[] args = ["--urls", "http://localhost:5101", BenchNonIsolatedSwitch.Argument, "--contentRoot", "x"];

            // Capture
            var parsed = BenchNonIsolatedSwitch.FromArgs(args, out var remaining);
            var absent = BenchNonIsolatedSwitch.FromArgs(["--urls", "http://localhost:5101"], out var untouched);

            // Assert
            Assert.IsTrue(parsed.Present);
            CollectionAssert.AreEqual(new[] { "--urls", "http://localhost:5101", "--contentRoot", "x" }, remaining);
            Assert.IsFalse(absent.Present);
            CollectionAssert.AreEqual(new[] { "--urls", "http://localhost:5101" }, untouched);
        }

        [TestMethod]
        [DataRow("--bench-non-isolated=true")]
        [DataRow("--bench-non-isolated=false")]
        public void BenchSwitch_FromArgs_WithAValue_Fails(string arg)
        {
            // Capture
            var thrown = Assert.ThrowsExactly<InvalidOperationException>(() => BenchNonIsolatedSwitch.FromArgs([arg], out _));

            // Assert
            StringAssert.Contains(thrown.Message, "takes no value");
        }

        // The real host builder registers the switch it read from its args, and the switch never
        // reaches the configuration providers.
        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void CreateHostBuilder_RegistersTheSwitchFromArgs(bool present)
        {
            // Retrieve
            string[] args = present ? ["--environment", "Development", BenchNonIsolatedSwitch.Argument] : ["--environment", "Development"];
            using var host = AQueenApp.Program.CreateHostBuilder(args).Build();

            // Capture
            var registered = host.Services.GetRequiredService<BenchNonIsolatedSwitch>();
            var configuration = host.Services.GetRequiredService<IConfiguration>();

            // Assert
            Assert.AreEqual(present, registered.Present);
            Assert.IsNull(configuration["bench-non-isolated"], "the switch is not configuration");
        }

        // AB#715: a host started with --bench-non-isolated can never reach the owner's live Comms,
        // whichever way it was started: the effective CommsClient base address must not be the
        // live Comms and the inbox consumer must be off, or startup fails.
        [TestMethod]
        [DataRow("http://localhost:5113")]
        [DataRow("http://127.0.0.1:5113/")]
        [DataRow("https://LOCALHOST:5113/api")]
        [DataRow("http://[::1]:5113")]
        public void Startup_BenchSwitch_LiveCommsBaseAddress_Fails(string baseAddress)
        {
            // Retrieve
            var values = LightOn();
            values["CommsClient:BaseAddress"] = baseAddress;
            using var provider = Build(values, "Development", benchSwitch: true);

            // Capture
            var thrown = Assert.Throws<Exception>(() => provider.GetRequiredService<IStartupValidator>().Validate());

            // Assert
            var message = thrown.ToString();
            StringAssert.Contains(message, "live Comms");
            StringAssert.Contains(message, BenchNonIsolatedSwitch.Argument);
        }

        [TestMethod]
        public void Startup_BenchSwitch_ConfiguredLiveCommsUrl_Fails()
        {
            // Retrieve
            var values = LightOn();
            values["CommsClient:BaseAddress"] = "https://comms.example.net:8443/";
            values["BenchHost:LiveCommsUrl"] = "https://comms.example.net:8443";
            using var provider = Build(values, "Development", benchSwitch: true);

            // Capture
            var thrown = Assert.Throws<Exception>(() => provider.GetRequiredService<IStartupValidator>().Validate());

            // Assert
            StringAssert.Contains(thrown.ToString(), "live Comms");
        }

        [TestMethod]
        [DataRow("")]
        [DataRow("not a url")]
        public void Startup_BenchSwitch_UnverifiableCommsBaseAddress_Fails(string baseAddress)
        {
            // Retrieve
            var values = LightOn();
            values["CommsClient:BaseAddress"] = baseAddress;
            using var provider = Build(values, "Development", benchSwitch: true);

            // Capture
            var thrown = Assert.Throws<Exception>(() => provider.GetRequiredService<IStartupValidator>().Validate());

            // Assert
            StringAssert.Contains(thrown.ToString(), "not an absolute URL");
        }

        [TestMethod]
        public void Startup_BenchSwitch_InboxConsumerEnabled_Fails()
        {
            // Retrieve
            var values = LightOn();
            values["InboxConsumer:Enabled"] = "true";
            using var provider = Build(values, "Development", benchSwitch: true);

            // Capture
            var thrown = Assert.Throws<Exception>(() => provider.GetRequiredService<IStartupValidator>().Validate());

            // Assert
            StringAssert.Contains(thrown.ToString(), "InboxConsumer:Enabled");
        }

        [TestMethod]
        public void Startup_BenchSwitch_DeadCommsAndInboxOff_Starts()
        {
            // Retrieve
            var values = LightOn();
            values["CommsClient:BaseAddress"] = "http://127.0.0.1:9";
            values["InboxConsumer:Enabled"] = "false";
            using var provider = Build(values, "Development", benchSwitch: true);

            // Capture + Assert
            provider.GetRequiredService<IStartupValidator>().Validate();
        }

        // The guard binds the bench host only: the owner's daily host keeps its live Comms and inbox.
        [TestMethod]
        public void Startup_NoSwitch_LiveCommsAndInbox_Starts()
        {
            // Retrieve
            using var provider = Build(new Dictionary<string, string>
            {
                ["CommsClient:BaseAddress"] = "http://localhost:5113",
                ["InboxConsumer:Enabled"] = "true",
            }, "Development");

            // Capture + Assert
            provider.GetRequiredService<IStartupValidator>().Validate();
        }

        // The real host: --bench-non-isolated on top of the shipped appsettings (live Comms on
        // localhost:5113) refuses when the options are read, before the migration.
        [TestMethod]
        public void CreateHostBuilder_BenchSwitch_WithShippedCommsSettings_Fails()
        {
            // Retrieve
            using var host = AQueenApp.Program.CreateHostBuilder(["--environment", "Development", BenchNonIsolatedSwitch.Argument]).Build();

            // Capture
            var thrown = Assert.ThrowsExactly<OptionsValidationException>(
                () => host.Services.GetRequiredService<IOptions<GovernanceLaneOptions>>().Value);

            // Assert
            StringAssert.Contains(thrown.Message, "Comms");
        }

        private static Dictionary<string, string> LightOn() => new() { ["GovernanceLanes:LightLaneEnabled"] = "true" };

        private static ServiceProvider Build(Dictionary<string, string> values, string environmentName = null, bool benchSwitch = false)
        {
            values.TryAdd("CommsClient:BaseAddress", "http://127.0.0.1:9");
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddExternalHelpers(configuration);
            if (environmentName is not null)
            {
                services.AddSingleton<IHostEnvironment>(new TestHostEnvironment(environmentName));
            }
            if (benchSwitch)
            {
                services.AddSingleton(new BenchNonIsolatedSwitch(true));
            }
            services.AddConfigurations(configuration);
            return services.BuildServiceProvider();
        }

        private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
        {
            public string EnvironmentName { get; set; } = environmentName;

            public string ApplicationName { get; set; } = "AQueenApp";

            public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

            public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        }

        private sealed class ThrowingAuditor : ILightLaneAuditor
        {
            public Task<AcceptanceAuditRecord> AuditAsync(LightLaneAuditRequest request, CancellationToken ct)
                => throw new InvalidOperationException("audit judge unavailable");
        }
    }
}
