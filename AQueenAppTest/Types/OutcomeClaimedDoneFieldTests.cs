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
    public class OutcomeClaimedDoneFieldTests
    {
        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void ClaimedDoneBeforeStop_RoundTripsThroughOutcomeJson_IncludingFalse(bool claimed)
        {
            var json = JsonSerializer.Serialize(MinimalOutcome() with { ClaimedDoneBeforeStop = claimed }, AQueenJson.Indented);

            var node = JsonNode.Parse(json)!.AsObject();
            var roundTripped = JsonSerializer.Deserialize<Outcome>(json, AQueenJson.Options);

            Assert.AreEqual(claimed, node["claimedDoneBeforeStop"]!.GetValue<bool>());
            Assert.IsNotNull(roundTripped);
            Assert.AreEqual(claimed, roundTripped.ClaimedDoneBeforeStop);
        }

        [TestMethod]
        public void OutcomeWithoutTheSignal_OmitsTheField_SoItsJsonIsUnchanged()
        {
            var json = JsonSerializer.Serialize(MinimalOutcome(), AQueenJson.Indented);

            Assert.IsFalse(JsonNode.Parse(json)!.AsObject().ContainsKey("claimedDoneBeforeStop"));
        }

        [TestMethod]
        public void OlderOutcomeJson_WithoutTheField_HydratesToNull()
        {
            const string olderOutcomeJson = """
                {
                  "runId": "01J0000000000000000000000A",
                  "contractId": "01J0000000000000000000000B",
                  "taskId": "01J0000000000000000000000C",
                  "result": "stopped",
                  "totalSteps": 30,
                  "totalDurationMs": 1200,
                  "totalUsage": {
                    "inputTokens": 10,
                    "outputTokens": 5,
                    "cacheReadTokens": 0,
                    "cacheCreationTokens": 0,
                    "cost": { "currency": "USD", "amount": "0.000000" }
                  },
                  "successCriteria": [ { "criterionId": "tests-pass", "status": "fail" } ],
                  "criticVerdict": "fail",
                  "criticNotes": "stopped",
                  "escalated": false
                }
                """;

            var outcome = JsonSerializer.Deserialize<Outcome>(olderOutcomeJson, AQueenJson.Options);

            Assert.IsNotNull(outcome);
            Assert.AreEqual(OutcomeResult.Stopped, outcome.Result);
            Assert.IsNull(outcome.ClaimedDoneBeforeStop);
        }

        private static Outcome MinimalOutcome()
            => new(
                RunId: Ulid.New(),
                ContractId: Ulid.New(),
                TaskId: Ulid.New(),
                Result: OutcomeResult.Stopped,
                TotalSteps: 1,
                TotalDurationMs: 0,
                TotalUsage: new ModelUsage(InputTokens: 0, OutputTokens: 0, CacheReadTokens: 0, CacheCreationTokens: 0,
                    Cost: new Money("USD", "0.000000")),
                SuccessCriteria: [],
                CriticVerdict: CriticVerdict.Fail,
                CriticNotes: "stopped",
                FailureHandling: null);
    }
}
