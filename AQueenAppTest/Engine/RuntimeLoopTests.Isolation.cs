using System.Text.Json.Nodes;
using AQueen.App.Engine.Persistence;
using AQueen.Tests.Mocks;
using AQueen.Tests.TestBase;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#715 Phase 3: every governed run carries a positive isolation stamp on outcome.json and
    // outcome.md: isolated-attested on an attested host, non-isolated on every other host
    // (including the --bench-non-isolated bench). A missing stamp therefore means stripped.
    public partial class RuntimeLoopTests
    {
        [TestMethod]
        [DataRow("low", GovernanceLane.Light)]
        [DataRow("none", GovernanceLane.Full)]
        public async Task Queen_RunAsync_BenchSwitch_StampsTheOutcomeNonIsolated(string hintName, GovernanceLane expectedLane)
        {
            // Arrange
            RiskClass? hint = hintName == "none" ? null : Enum.Parse<RiskClass>(hintName, ignoreCase: true);
            var runStore = new RunStore(_runsRoot);
            var queen = BuildQueen(
                new FakeModelGateway(Respond), runStore, new ThrowingMemoryRecall(isArmed: false), new LaneRecordingAnt(PlainSuccess()),
                riskHints: new FixedRiskHint(hint), lightLaneEnabled: true, benchSwitch: new BenchNonIsolatedSwitch(true));
            var runId = Ulid.New();

            // Act
            var outcome = await queen.RunAsync(runId, LightGoal(), _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var (json, markdown) = await ReadOutcomeFilesAsync(runStore, runId).ConfigureAwait(false);
            Assert.AreEqual(expectedLane, outcome.Lane, hintName);
            Assert.AreEqual(RunIsolation.NonIsolated, outcome.Isolation, hintName);
            Assert.AreEqual("non-isolated", json["isolation"]?.GetValue<string>(), hintName);
            StringAssert.Contains(markdown, "- **Isolation:** non-isolated");
        }

        [TestMethod]
        public async Task Queen_RunAsync_AttestedHost_StampsTheOutcomeIsolatedAttested()
        {
            // Arrange
            var runStore = new RunStore(_runsRoot);
            var attested = Options.Create(new GovernanceLaneOptions { LightLaneEnabled = true, RunCodeIsolationAttested = true });
            var queen = BuildQueen(
                new FakeModelGateway(Respond), runStore, new ThrowingMemoryRecall(isArmed: false), new LaneRecordingAnt(PlainSuccess()),
                riskHints: new FixedRiskHint(RiskClass.Low), laneOptions: attested);
            var runId = Ulid.New();

            // Act
            var outcome = await queen.RunAsync(runId, LightGoal(), _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var (json, markdown) = await ReadOutcomeFilesAsync(runStore, runId).ConfigureAwait(false);
            Assert.AreEqual(GovernanceLane.Light, outcome.Lane);
            Assert.AreEqual(RunIsolation.IsolatedAttested, outcome.Isolation);
            Assert.AreEqual("isolated-attested", json["isolation"]?.GetValue<string>());
            StringAssert.Contains(markdown, "- **Isolation:** isolated-attested");
        }

        // No switch, no attestation (the default host, Light off): still stamped, non-isolated.
        [TestMethod]
        public async Task Queen_RunAsync_DefaultHost_StampsTheOutcomeNonIsolated()
        {
            // Arrange
            var runStore = new RunStore(_runsRoot);
            var queen = BuildQueen(
                new FakeModelGateway(Respond), runStore, new ThrowingMemoryRecall(isArmed: false), new LaneRecordingAnt(PlainSuccess()),
                riskHints: new FixedRiskHint(RiskClass.Low));
            var runId = Ulid.New();

            // Act
            var outcome = await queen.RunAsync(runId, LightGoal(), _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var (json, _) = await ReadOutcomeFilesAsync(runStore, runId).ConfigureAwait(false);
            Assert.AreEqual(GovernanceLane.Full, outcome.Lane);
            Assert.AreEqual(RunIsolation.NonIsolated, outcome.Isolation);
            Assert.AreEqual("non-isolated", json["isolation"]?.GetValue<string>());
        }

        private static async Task<(JsonObject Json, string Markdown)> ReadOutcomeFilesAsync(RunStore runStore, Ulid runId)
        {
            var dir = runStore.RunDirectory(runId);
            var json = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(dir, "outcome.json")).ConfigureAwait(false))!.AsObject();
            var markdown = await File.ReadAllTextAsync(Path.Combine(dir, "outcome.md")).ConfigureAwait(false);
            return (json, markdown);
        }
    }
}
