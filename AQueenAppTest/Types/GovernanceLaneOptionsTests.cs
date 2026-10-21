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

        private static ServiceProvider Build(Dictionary<string, string> values)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            var services = new ServiceCollection();
            services.AddConfigurations(configuration);
            return services.BuildServiceProvider();
        }

        private sealed class ThrowingAuditor : ILightLaneAuditor
        {
            public Task<AcceptanceAuditRecord> AuditAsync(LightLaneAuditRequest request, CancellationToken ct)
                => throw new InvalidOperationException("audit judge unavailable");
        }
    }
}
