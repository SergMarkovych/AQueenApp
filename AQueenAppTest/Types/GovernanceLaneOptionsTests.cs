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

        // AB#715 Phase 3: the bench-only override turns the Light lane on without the isolation
        // attestation, on a Development host only.
        [TestMethod]
        [DataRow("Development")]
        [DataRow("development")]
        public void Startup_BenchOverride_Development_LightLaneIsOn_AndRunsAreStampedNonIsolated(string environmentName)
        {
            // Retrieve
            using var provider = Build(BenchOverride(), environmentName);

            // Capture
            provider.GetRequiredService<IStartupValidator>().Validate();
            var options = provider.GetRequiredService<IOptions<GovernanceLaneOptions>>().Value;

            // Assert
            Assert.IsTrue(options.LightLaneEnabled);
            Assert.IsFalse(options.RunCodeIsolationAttested);
            Assert.AreEqual(RunIsolation.NonIsolated, GovernanceLaneOptions.IsolationStamp(options));
        }

        [TestMethod]
        [DataRow("Production")]
        [DataRow("Staging")]
        [DataRow("Test")]
        public void Startup_BenchOverride_OutsideDevelopment_Fails(string environmentName)
        {
            // Retrieve
            using var provider = Build(BenchOverride(), environmentName);

            // Capture
            var thrown = Assert.Throws<Exception>(() => provider.GetRequiredService<IStartupValidator>().Validate());

            // Assert
            var message = thrown.ToString();
            StringAssert.Contains(message, "GovernanceLanes:BenchNonIsolatedOverride");
            StringAssert.Contains(message, "Development");
            StringAssert.Contains(message, $"'{environmentName}'");
            StringAssert.Contains(message, "AB#845");
        }

        // Program.Main reads the options before the migration, so the host stops there too.
        [TestMethod]
        public void BenchOverride_Production_ReadingTheOptions_Fails()
        {
            // Retrieve
            using var provider = Build(BenchOverride(), "Production");

            // Capture
            var thrown = Assert.ThrowsExactly<OptionsValidationException>(
                () => provider.GetRequiredService<IOptions<GovernanceLaneOptions>>().Value);

            // Assert
            StringAssert.Contains(thrown.Message, "GovernanceLanes:BenchNonIsolatedOverride");
        }

        // A container with no host environment cannot prove it is Development: fail closed.
        [TestMethod]
        public void Startup_BenchOverride_NoHostEnvironment_Fails()
        {
            // Retrieve
            using var provider = Build(BenchOverride());

            // Capture
            var thrown = Assert.Throws<Exception>(() => provider.GetRequiredService<IStartupValidator>().Validate());

            // Assert
            StringAssert.Contains(thrown.ToString(), "'unknown'");
        }

        // Override on but Light lane off: allowed in Development, still stamps (the host runs
        // under the override), still refused anywhere else.
        [TestMethod]
        public void Startup_BenchOverride_LightLaneOff_Development_Starts()
        {
            // Retrieve
            using var provider = Build(new Dictionary<string, string> { ["GovernanceLanes:BenchNonIsolatedOverride"] = "true" }, "Development");

            // Capture
            provider.GetRequiredService<IStartupValidator>().Validate();
            var options = provider.GetRequiredService<IOptions<GovernanceLaneOptions>>().Value;

            // Assert
            Assert.IsFalse(options.LightLaneEnabled);
            Assert.AreEqual(RunIsolation.NonIsolated, GovernanceLaneOptions.IsolationStamp(options));
        }

        [TestMethod]
        public void Startup_BenchOverride_WithIsolationAttested_Fails()
        {
            // Retrieve
            var values = BenchOverride();
            values["GovernanceLanes:RunCodeIsolationAttested"] = "true";
            using var provider = Build(values, "Development");

            // Capture
            var thrown = Assert.Throws<Exception>(() => provider.GetRequiredService<IStartupValidator>().Validate());

            // Assert
            var message = thrown.ToString();
            StringAssert.Contains(message, "GovernanceLanes:BenchNonIsolatedOverride=true contradicts");
            StringAssert.Contains(message, "GovernanceLanes:RunCodeIsolationAttested=true");
        }

        // Without the override the attestation requirement is unchanged, Development included.
        [TestMethod]
        [DataRow("none")]
        [DataRow("Development")]
        [DataRow("Production")]
        public void Startup_NoOverride_LightLaneWithoutAttestation_StillFails(string environmentName)
        {
            // Retrieve
            using var provider = Build(new Dictionary<string, string> { ["GovernanceLanes:LightLaneEnabled"] = "true" }, environmentName == "none" ? null : environmentName);

            // Capture
            var thrown = Assert.Throws<Exception>(() => provider.GetRequiredService<IStartupValidator>().Validate());

            // Assert
            var message = thrown.ToString();
            StringAssert.Contains(message, "GovernanceLanes:LightLaneEnabled=true requires GovernanceLanes:RunCodeIsolationAttested=true");
        }

        [TestMethod]
        [DataRow("Development")]
        [DataRow("Production")]
        public void Startup_NoOverride_Attested_Starts_AndRecordsNoIsolation(string environmentName)
        {
            // Retrieve
            using var provider = Build(new Dictionary<string, string>
            {
                ["GovernanceLanes:LightLaneEnabled"] = "true",
                ["GovernanceLanes:RunCodeIsolationAttested"] = "true",
            }, environmentName);

            // Capture
            provider.GetRequiredService<IStartupValidator>().Validate();
            var options = provider.GetRequiredService<IOptions<GovernanceLaneOptions>>().Value;

            // Assert
            Assert.IsNull(GovernanceLaneOptions.IsolationStamp(options));
        }

        private static Dictionary<string, string> BenchOverride() => new()
        {
            ["GovernanceLanes:LightLaneEnabled"] = "true",
            ["GovernanceLanes:BenchNonIsolatedOverride"] = "true",
        };

        private static ServiceProvider Build(Dictionary<string, string> values, string environmentName = null)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            var services = new ServiceCollection();
            if (environmentName is not null)
            {
                services.AddSingleton<IHostEnvironment>(new TestHostEnvironment(environmentName));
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
