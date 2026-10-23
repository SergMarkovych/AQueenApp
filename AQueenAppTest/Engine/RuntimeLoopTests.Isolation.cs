using System.Text.Json.Nodes;
using AQueen.App.Engine.Persistence;
using AQueen.Tests.Mocks;
using AQueen.Tests.TestBase;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#715 Phase 3: every governed run executed under the bench-only non-isolated override is
    // stamped isolation=non-isolated on outcome.json and outcome.md; without it nothing is stamped.
    public partial class RuntimeLoopTests
    {
        [TestMethod]
        [DataRow("low", GovernanceLane.Light)]
        [DataRow("none", GovernanceLane.Full)]
        public async Task Queen_RunAsync_BenchNonIsolatedOverride_StampsTheOutcomeNonIsolated(string hintName, GovernanceLane expectedLane)
        {
            // Arrange
            RiskClass? hint = hintName == "none" ? null : Enum.Parse<RiskClass>(hintName, ignoreCase: true);
            var runStore = new RunStore(_runsRoot);
            var queen = BuildQueen(
                new FakeModelGateway(Respond), runStore, new ThrowingMemoryRecall(isArmed: false), new LaneRecordingAnt(PlainSuccess()),
                riskHints: new FixedRiskHint(hint), laneOptions: LightLanes.BenchOverride);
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
        [DataRow(true)]
        [DataRow(false)]
        public async Task Queen_RunAsync_WithoutTheOverride_RecordsNoIsolation(bool lightLaneEnabled)
        {
            // Arrange
            var runStore = new RunStore(_runsRoot);
            var queen = BuildQueen(
                new FakeModelGateway(Respond), runStore, new ThrowingMemoryRecall(isArmed: false), new LaneRecordingAnt(PlainSuccess()),
                riskHints: new FixedRiskHint(RiskClass.Low), lightLaneEnabled: lightLaneEnabled);
            var runId = Ulid.New();

            // Act
            var outcome = await queen.RunAsync(runId, LightGoal(), _fixtureDir, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var (json, markdown) = await ReadOutcomeFilesAsync(runStore, runId).ConfigureAwait(false);
            Assert.AreEqual(lightLaneEnabled ? GovernanceLane.Light : GovernanceLane.Full, outcome.Lane);
            Assert.IsNull(outcome.Isolation);
            Assert.IsFalse(json.ContainsKey("isolation"), "no override, no isolation claim");
            Assert.IsFalse(markdown.Contains("Isolation", StringComparison.Ordinal));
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
