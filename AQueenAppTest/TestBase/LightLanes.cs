using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Types.Acceptance;
using AQueen.Types.Configurations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AQueen.Tests.TestBase
{
    // ADR-0023 Phase 2: the Light-lane switch and a real audit queue for direct Queen construction.
    internal static class LightLanes
    {
        public static IOptions<GovernanceLaneOptions> Off { get; } = Switch(false);

        public static IOptions<GovernanceLaneOptions> Switch(bool lightLaneEnabled)
            => Options.Create(new GovernanceLaneOptions { LightLaneEnabled = lightLaneEnabled });

        // AB#715 Phase 3: the Light lane on under the bench-only non-isolated override.
        public static IOptions<GovernanceLaneOptions> BenchOverride { get; } =
            Options.Create(new GovernanceLaneOptions { LightLaneEnabled = true, BenchNonIsolatedOverride = true });

        public static LightLaneAuditQueue Queue(RunStore runStore, double sampleRate = 0.2)
            => new(Options.Create(new AcceptancePolicy { SampleRate = sampleRate }), Signer(), runStore, NullLogger<LightLaneAuditQueue>.Instance);

        public static ILedgerChainSigner Signer(string key = "light-lane-test-key")
            => new HmacLedgerChainSigner(new FixedSecretProvider(HmacLedgerChainSigner.KeyName, key));
    }
}
