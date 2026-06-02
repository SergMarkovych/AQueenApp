using System.Text.Json;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    // Loads the on-disk fixtures (which mirror the docs/03-execution-truth.md §8
    // examples) and proves a full deserialize -> serialize -> deserialize -> serialize
    // chain produces byte-identical output between the two serializations.
    // This is how the spec doc is kept honest: changing either side breaks this test.
    [TestClass]
    public class FixtureRoundTripTests
    {
        private static string LoadFixture(string name)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
            return File.ReadAllText(path);
        }

        [TestMethod]
        public void Contract_DeserializesIntoExpectedShape()
        {
            var json = LoadFixture("contract.json");
            var contract = JsonSerializer.Deserialize<ExecutionContract>(json, AQueenJson.Options);

            Assert.IsNotNull(contract);
            Assert.AreEqual("01HV0M5W2K7Z3PXY7ZB9C0NTR1", contract.ContractId.Value);
            Assert.AreEqual(EnvironmentKind.Ide, contract.Environment.Kind);
            Assert.AreEqual(12, contract.MaxSteps);
            Assert.AreEqual(TimeSpan.FromMinutes(5), contract.Timeout.Value);
            Assert.AreEqual(3, contract.AllowedActions.Count);
            Assert.AreEqual(ActionKind.ReadFile, contract.AllowedActions[0].Kind);
            Assert.AreEqual(ActionKind.EditFile, contract.AllowedActions[1].Kind);
            Assert.AreEqual(ActionKind.RunTests, contract.AllowedActions[2].Kind);
            Assert.IsInstanceOfType<ExitCodeCheck>(contract.SuccessCriteria[0].Check);
            Assert.IsInstanceOfType<FileUnchangedCheck>(contract.SuccessCriteria[1].Check);
            Assert.IsInstanceOfType<PathGlobBound>(contract.AllowedActions[0].Bounded[0]);
            Assert.IsInstanceOfType<CommandBound>(contract.AllowedActions[2].Bounded[0]);
        }

        [TestMethod]
        public void Contract_RoundTripsToStableJson()
        {
            var json = LoadFixture("contract.json");
            var first = JsonSerializer.Deserialize<ExecutionContract>(json, AQueenJson.Options);
            var firstJson = JsonSerializer.Serialize(first, AQueenJson.Options);
            var second = JsonSerializer.Deserialize<ExecutionContract>(firstJson, AQueenJson.Options);
            var secondJson = JsonSerializer.Serialize(second, AQueenJson.Options);

            Assert.AreEqual(firstJson, secondJson);
        }

        [TestMethod]
        public void Contract_WithoutDomainKey_DeserializesWithNullDomain()
        {
            var json = LoadFixture("contract.json");
            var contract = JsonSerializer.Deserialize<ExecutionContract>(json, AQueenJson.Options);

            Assert.IsNotNull(contract);
            Assert.IsNull(contract.Domain);
        }

        [TestMethod]
        public void Contract_WithDomain_RoundTripsToStableJson()
        {
            var baseJson = LoadFixture("contract.json");
            var baseContract = JsonSerializer.Deserialize<ExecutionContract>(baseJson, AQueenJson.Options);

            var payload = JsonSerializer.Deserialize<JsonElement>(
                "{\"hsCode\":\"8471.30\"}", AQueenJson.Options);
            var checkParams = JsonSerializer.Deserialize<JsonElement>(
                "{\"corpus\":\"rulings-2026\"}", AQueenJson.Options);

            var domainRule = new VerificationRule(
                "domain-tariff",
                ActionKind.RunTests,
                new DomainCheck("tariff-hawk", "hs-defensible", checkParams));

            var contract = baseContract with
            {
                Domain = new DomainContext("tariff-hawk", payload),
                VerificationRules =
                [
                    .. baseContract.VerificationRules,
                    domainRule,
                ],
            };

            var firstJson = JsonSerializer.Serialize(contract, AQueenJson.Options);
            var first = JsonSerializer.Deserialize<ExecutionContract>(firstJson, AQueenJson.Options);
            var secondJson = JsonSerializer.Serialize(first, AQueenJson.Options);
            var second = JsonSerializer.Deserialize<ExecutionContract>(secondJson, AQueenJson.Options);

            Assert.AreEqual(firstJson, secondJson);
            Assert.IsTrue(firstJson.Contains("\"kind\":\"domainCheck\""));

            Assert.IsNotNull(second.Domain);
            Assert.AreEqual("tariff-hawk", second.Domain.DomainId);

            var roundTrippedRule = second.VerificationRules[^1];
            Assert.IsInstanceOfType<DomainCheck>(roundTrippedRule.Check);
            var domainCheck = (DomainCheck)roundTrippedRule.Check;
            Assert.AreEqual("tariff-hawk", domainCheck.DomainId);
            Assert.AreEqual("hs-defensible", domainCheck.RuleId);
            Assert.AreEqual("rulings-2026", domainCheck.Params.GetProperty("corpus").GetString());
        }

        [TestMethod]
        public void LedgerEntry_DeserializesIntoExpectedShape()
        {
            var json = LoadFixture("ledger-entry.json");
            var entry = JsonSerializer.Deserialize<ExecutionLedgerEntry>(json, AQueenJson.Options);

            Assert.IsNotNull(entry);
            Assert.AreEqual(2, entry.StepNumber);
            Assert.AreEqual("ide-ant", entry.ActorId);
            Assert.AreEqual(ActionKind.EditFile, entry.ChosenAction.Kind);
            Assert.AreEqual(ActionResultStatus.Ok, entry.ActualResult.Status);
            Assert.AreEqual(VerificationStatus.Pass, entry.VerificationResult.Status);
            Assert.AreEqual(2, entry.VerificationResult.CriteriaResults.Count);
            Assert.AreEqual(0.92m, entry.Confidence);
            Assert.AreEqual(2310, entry.Usage.InputTokens);
            Assert.AreEqual(1500, entry.Usage.CacheReadTokens);
            Assert.AreEqual("USD", entry.Usage.Cost.Currency);
        }

        [TestMethod]
        public void LedgerEntry_RoundTripsToStableJson()
        {
            var json = LoadFixture("ledger-entry.json");
            var first = JsonSerializer.Deserialize<ExecutionLedgerEntry>(json, AQueenJson.Options);
            var firstJson = JsonSerializer.Serialize(first, AQueenJson.Options);
            var second = JsonSerializer.Deserialize<ExecutionLedgerEntry>(firstJson, AQueenJson.Options);
            var secondJson = JsonSerializer.Serialize(second, AQueenJson.Options);

            Assert.AreEqual(firstJson, secondJson);
        }
    }
}
