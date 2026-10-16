using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.Types;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;
using AQueen.Types.Ids;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    [TestClass]
    public class OutcomeProgressFieldTests
    {
        [TestMethod]
        public void MaxNonAdvancingStreak_RoundTripsThroughOutcomeJson()
        {
            var json = JsonSerializer.Serialize(MinimalOutcome() with { MaxNonAdvancingStreak = 5 }, AQueenJson.Indented);

            var node = JsonNode.Parse(json)!.AsObject();
            var roundTripped = JsonSerializer.Deserialize<Outcome>(json, AQueenJson.Options);

            Assert.AreEqual(5, node["maxNonAdvancingStreak"]!.GetValue<int>());
            Assert.IsNotNull(roundTripped);
            Assert.AreEqual(5, roundTripped.MaxNonAdvancingStreak);
        }

        [TestMethod]
        public void UntrackedOutcome_OmitsTheField_SoItsJsonIsUnchanged()
        {
            var json = JsonSerializer.Serialize(MinimalOutcome(), AQueenJson.Indented);

            Assert.IsFalse(JsonNode.Parse(json)!.AsObject().ContainsKey("maxNonAdvancingStreak"));
        }

        [TestMethod]
        public void OlderOutcomeJson_WithoutTheField_HydratesToNull()
        {
            var node = JsonNode.Parse(
                JsonSerializer.Serialize(MinimalOutcome() with { MaxNonAdvancingStreak = 5 }, AQueenJson.Options))!.AsObject();
            Assert.IsTrue(node.Remove("maxNonAdvancingStreak"));

            var outcome = JsonSerializer.Deserialize<Outcome>(node.ToJsonString(), AQueenJson.Options);

            Assert.IsNotNull(outcome);
            Assert.AreEqual(OutcomeResult.Success, outcome.Result);
            Assert.IsNull(outcome.MaxNonAdvancingStreak);
        }

        private static Outcome MinimalOutcome()
            => new(
                RunId: Ulid.New(),
                ContractId: Ulid.New(),
                TaskId: Ulid.New(),
                Result: OutcomeResult.Success,
                TotalSteps: 1,
                TotalDurationMs: 0,
                TotalUsage: new ModelUsage(InputTokens: 0, OutputTokens: 0, CacheReadTokens: 0, CacheCreationTokens: 0,
                    Cost: new Money("USD", "0.000000")),
                SuccessCriteria: [],
                CriticVerdict: CriticVerdict.Pass,
                CriticNotes: "ok",
                FailureHandling: null);
    }
}
