using AQueen.App.Engine.Repair;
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

        public static LightLaneAuditQueue Queue(double sampleRate = 0.2)
            => new(Options.Create(new AcceptancePolicy { SampleRate = sampleRate }), NullLogger<LightLaneAuditQueue>.Instance);
    }
}
