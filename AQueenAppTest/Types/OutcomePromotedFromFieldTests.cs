using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.Types;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    [TestClass]
    public class OutcomePromotedFromFieldTests
    {
        [TestMethod]
        public void PromotedFrom_RoundTripsThroughOutcomeJson_AsCamelCase()
        {
            var json = JsonSerializer.Serialize(MinimalOutcome() with { PromotedFrom = StopCondition.MaxStepsExceeded }, AQueenJson.Indented);

            var node = JsonNode.Parse(json)!.AsObject();
            var roundTripped = JsonSerializer.Deserialize<Outcome>(json, AQueenJson.Options);

            Assert.AreEqual("maxStepsExceeded", node["promotedFrom"]!.GetValue<string>());
            Assert.IsNotNull(roundTripped);
            Assert.AreEqual(StopCondition.MaxStepsExceeded, roundTripped.PromotedFrom);
        }

        [TestMethod]
        public void UnpromotedOutcome_OmitsTheField_SoItsJsonIsUnchanged()
        {
            var json = JsonSerializer.Serialize(MinimalOutcome(), AQueenJson.Indented);

            Assert.IsFalse(JsonNode.Parse(json)!.AsObject().ContainsKey("promotedFrom"));
        }

        [TestMethod]
        public void OlderOutcomeJson_WithoutTheField_HydratesToNull()
        {
            const string olderOutcomeJson = """
                {
                  "runId": "01J0000000000000000000000A",
                  "contractId": "01J0000000000000000000000B",
                  "taskId": "01J0000000000000000000000C",
                  "result": "success",
                  "totalSteps": 4,
                  "totalDurationMs": 1200,
                  "totalUsage": {
                    "inputTokens": 10,
                    "outputTokens": 5,
                    "cacheReadTokens": 0,
                    "cacheCreationTokens": 0,
                    "cost": { "currency": "USD", "amount": "0.000000" }
                  },
                  "successCriteria": [ { "criterionId": "tests-pass", "status": "pass" } ],
                  "criticVerdict": "pass",
                  "criticNotes": "ok",
                  "escalated": false
                }
                """;

            var outcome = JsonSerializer.Deserialize<Outcome>(olderOutcomeJson, AQueenJson.Options);

            Assert.IsNotNull(outcome);
            Assert.AreEqual(OutcomeResult.Success, outcome.Result);
            Assert.AreEqual(4, outcome.TotalSteps);
            Assert.IsNull(outcome.FailureHandling);
            Assert.IsNull(outcome.PromotedFrom);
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
