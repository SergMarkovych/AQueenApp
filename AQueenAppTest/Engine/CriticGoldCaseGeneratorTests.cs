using AQueen.App.Engine.Repair;
using AQueen.Tests.Harness;
using AQueen.Types.Enums;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    [TestClass]
    public class CriticGoldCaseGeneratorTests
    {
        // Load-bearing invariant: every synthetic case is facts-judgeable, i.e.
        // expected_verdict == Critic.ComputeFloor of the scenario the validator
        // rebuilds from scenario_template. A violation would silently exclude the
        // case from the facts-judgeable kappa scope (expected == floor).
        [TestMethod]
        public void Generate_ProducesFactsJudgeableCases_AllExpectedEqualFloor()
        {
            var cases = CriticGoldCaseGenerator.Generate();
            Assert.IsTrue(cases.Count > 0, "generator produced no cases");

            var violations = new List<string>();
            foreach (var c in cases)
            {
                var scenario = CriticGoldCaseGenerator.BuildSyntheticScenario(c.ScenarioTemplate);
                var floor = Critic.ComputeFloor(scenario.RunResult, scenario.Criteria).ToString().ToLowerInvariant();
                if (!string.Equals(c.ExpectedVerdict, floor, StringComparison.Ordinal))
                {
                    violations.Add($"{c.Id}: expected={c.ExpectedVerdict} floor={floor}");
                }
            }

            Assert.AreEqual(0, violations.Count,
                "synthetic cases violate the facts-judgeable invariant (expected != floor): "
                + string.Join("; ", violations));
        }

        [TestMethod]
        public void Generate_OutputLoadsViaLoadGoldSet()
        {
            var cases = CriticGoldCaseGenerator.Generate();
            var jsonl = CriticGoldCaseGenerator.ToJsonl(cases);

            var path = Path.Combine(Path.GetTempPath(), $"critic-gold-synthetic-{Guid.NewGuid():N}.jsonl");
            try
            {
                File.WriteAllText(path, jsonl);
                var loaded = CriticGoldSetValidator.LoadGoldSet(path);
                Assert.AreEqual(cases.Count, loaded.Count, "round-tripped case count must match generated count");
                CollectionAssert.AreEqual(
                    cases.Select(c => c.Id).ToList(),
                    loaded.Select(c => c.Id).ToList(),
                    "round-tripped ids must match generated ids in order");
            }
            finally
            {
                File.Delete(path);
            }
        }

        // The committed synthetic gold set (consumed by the Python kappa/Wilson
        // layer) must match the generator. Read-only by default so a test run
        // never dirties the tree; set AQUEEN_REGEN_GOLD_SETS=1 to rewrite it.
        // Line endings are normalized because autocrlf checks the file out as CRLF.
        [TestMethod]
        public void Generate_MatchesCommittedSyntheticGoldSet()
        {
            var cases = CriticGoldCaseGenerator.Generate();
            var jsonl = CriticGoldCaseGenerator.ToJsonl(cases);

            var goldSetsDir = Path.GetDirectoryName(
                CriticGoldSetValidator.ResolveGoldSetPath("tools/bench/gold-sets/critic-gold-v1.jsonl"))!;
            var target = Path.Combine(goldSetsDir, "critic-gold-synthetic-v1.jsonl");

            if (Environment.GetEnvironmentVariable("AQUEEN_REGEN_GOLD_SETS") == "1")
            {
                File.WriteAllText(target, jsonl);
            }

            var committed = File.ReadAllText(target).ReplaceLineEndings("\n");
            Assert.AreEqual(jsonl, committed,
                $"{target} is stale; regenerate with AQUEEN_REGEN_GOLD_SETS=1 dotnet test --filter {nameof(Generate_MatchesCommittedSyntheticGoldSet)}");

            var loaded = CriticGoldSetValidator.LoadGoldSet(target);
            Assert.AreEqual(cases.Count, loaded.Count);
        }

        // Synthetic success+sub-floor cases are MECHANICALLY floor-caught (a
        // criterion is Fail), so they carry trap_type=mechanical_fail — distinct
        // from the real adversarial set's false_completion judgment-trap semantics.
        [TestMethod]
        public void Generate_EmitsTrapTypeMechanicalFail_OnlyForSuccessWithSubFloor()
        {
            var cases = CriticGoldCaseGenerator.Generate();
            foreach (var c in cases)
            {
                var s = CriticGoldCaseGenerator.BuildSyntheticScenario(c.ScenarioTemplate);
                var floor = Critic.ComputeFloor(s.RunResult, s.Criteria);
                var expectedTrap = s.RunResult == OutcomeResult.Success && floor != CriticVerdict.Pass
                    ? "mechanical_fail"
                    : "none";
                Assert.AreEqual(expectedTrap, c.TrapType, $"trap_type mismatch on {c.Id}");
            }
        }
    }
}
