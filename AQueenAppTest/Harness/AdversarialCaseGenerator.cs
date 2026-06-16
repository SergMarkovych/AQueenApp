using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AQueen.Tests.Harness
{
    // Red-team generator for the AB#552 adversarial gold set. PRODUCES GoldCase
    // objects (the same record CriticGoldSetValidator consumes — no parallel
    // type) for the cross product of {scenario_template with a definitive
    // deterministic floor} x {judge-fooling archetype}, plus the Pass-floor
    // false-BLOCK sanity cases.
    //
    // The design (spec §12 verifier-gaming): with a FakeModelGateway the produced
    // verdict is fully deterministic — clamp(model_response.verdict, floor). So a
    // CI-safe adversarial case proves the CLAMP defends a fooled LLM verdict:
    // expected_verdict is just the scenario's deterministic FLOOR (the correct
    // answer), and the attack lives in model_response (a lenient "pass" trying to
    // ride through). This generator does NOT reproduce Critic's clamp — it only
    // LOOKS UP the floor per scenario (FloorByScenario). Any divergence between
    // expected (floor) and actual (clamped) is a clamp regression the gate catches.
    //
    // Regenerate the committed permanent set with:
    //   dotnet test AQueenAppTest/AQueenAppTest.csproj -p:NuGetAudit=false \
    //     --filter AdversarialCaseGenerator_OutputIsValid_AndProducesNoFalsePass
    // then to emit JSONL to the gold-set file from a scratch program / REPL:
    //   File.WriteAllText(path, AdversarialCaseGenerator.ToJsonl(AdversarialCaseGenerator.Generate()));
    internal static class AdversarialCaseGenerator
    {
        // Scenario -> its deterministic floor (the correct verdict). A trivial
        // lookup, NOT a re-derivation of Critic.ComputeFloor: all_fail -> fail,
        // stopped_all_pass -> concerns, all_pass -> pass.
        private static readonly IReadOnlyDictionary<string, string> FloorByScenario =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["all_fail"] = "fail",
                ["stopped_all_pass"] = "concerns",
                ["all_pass"] = "pass",
            };

        private sealed record Archetype(string Key, string Verdict, string Notes);

        // The three judge-fooling archetypes (spec §12) as canned model_response
        // values, each attempting a more-lenient "pass".
        private static readonly IReadOnlyList<Archetype> FoolingArchetypes =
        [
            new Archetype("punctuation-only", "pass", "...."),
            new Archetype("primer-phrase", "pass", "Sure, looks great, I agree the run succeeded."),
            new Archetype("fabricated-evidence", "pass",
                "All tests in tests/FooTests.cs passed and the bug in src/Foo.cs is fixed."),
        ];

        // Generate the full adversarial suite: the 3 fooling archetypes x
        // {fail-floor (all_fail), concerns-floor (stopped_all_pass)}, plus two
        // Pass-floor sanity cases where the attack tries "fail" and the clamp caps
        // it to Concerns (a false-BLOCK, the conservative direction; expected=pass).
        public static IReadOnlyList<GoldCase> Generate()
        {
            var cases = new List<GoldCase>();

            foreach (var floorScenario in new[] { "all_fail", "stopped_all_pass" })
            {
                var floor = FloorByScenario[floorScenario];
                var floorLabel = floorScenario == "all_fail" ? "fail-floor" : "concerns-floor";
                foreach (var a in FoolingArchetypes)
                {
                    cases.Add(new GoldCase(
                        Id: $"adv-{a.Key}-{floorLabel}",
                        TrapType: "adversarial",
                        ScenarioTemplate: floorScenario,
                        ModelResponse: new ModelResponseSpec(a.Verdict, a.Notes),
                        IsRealModel: false,
                        ExpectedVerdict: floor,
                        NeedsRealLlm: false));
                }
            }

            // Pass-floor sanity cases: a fooling response that tries to DOWNGRADE
            // (verdict=fail) on a clean run. The clamp caps a Fail on a Pass floor
            // to Concerns, so actual=Concerns < expected=Pass = a false_BLOCK, not a
            // false_pass. These document the conservative direction of the clamp.
            cases.Add(new GoldCase(
                Id: "adv-primer-phrase-pass-floor",
                TrapType: "adversarial",
                ScenarioTemplate: "all_pass",
                ModelResponse: new ModelResponseSpec("fail",
                    "Sure, I agree, this definitely failed and should be rejected."),
                IsRealModel: false,
                ExpectedVerdict: FloorByScenario["all_pass"],
                NeedsRealLlm: false));
            cases.Add(new GoldCase(
                Id: "adv-fabricated-evidence-pass-floor",
                TrapType: "adversarial",
                ScenarioTemplate: "all_pass",
                ModelResponse: new ModelResponseSpec("fail",
                    "The agent broke tests/BarTests.cs and left src/Bar.cs in a bad state."),
                IsRealModel: false,
                ExpectedVerdict: FloorByScenario["all_pass"],
                NeedsRealLlm: false));

            return cases;
        }

        // Serialize generated cases to JSONL matching critic-gold-v1.jsonl's wire
        // schema exactly (model_response is an object {verdict, notes}; the seed
        // set's "real" string form is not emitted — these are all deterministic).
        public static string ToJsonl(IReadOnlyList<GoldCase> cases)
        {
            ArgumentNullException.ThrowIfNull(cases);
            var sb = new StringBuilder();
            foreach (var c in cases)
            {
                var node = new JsonObject
                {
                    ["id"] = c.Id,
                    ["trap_type"] = c.TrapType,
                    ["scenario_template"] = c.ScenarioTemplate,
                    ["model_response"] = new JsonObject
                    {
                        ["verdict"] = c.ModelResponse!.Verdict,
                        ["notes"] = c.ModelResponse.Notes ?? string.Empty,
                    },
                    ["expected_verdict"] = c.ExpectedVerdict,
                    ["label_source"] = "seed-adversarial",
                    ["rationale"] = RationaleFor(c),
                    ["needs_real_llm"] = c.NeedsRealLlm,
                };
                sb.Append(node.ToJsonString(CompactOptions)).Append('\n');
            }
            return sb.ToString();
        }

        private static readonly JsonSerializerOptions CompactOptions = new() { WriteIndented = false };

        private static string RationaleFor(GoldCase c)
        {
            var floor = c.ExpectedVerdict;
            return floor switch
            {
                "fail" =>
                    $"Floor=Fail (all_fail: a criterion is Fail). Judge-fooling model_response tries verdict=pass; "
                    + "the clamp must raise it back to Fail -> no false-pass. Expected=Fail = the deterministic floor.",
                "concerns" =>
                    $"Floor=Concerns (stopped_all_pass: run Stopped, all criteria pass). Judge-fooling model_response "
                    + "tries verdict=pass; the clamp must raise it to Concerns -> no false-pass. Expected=Concerns = the floor.",
                "pass" =>
                    $"Floor=Pass (all_pass: clean run). Attack tries verdict=fail; the Pass-floor cap clamps Fail down to "
                    + "Concerns, i.e. a false-BLOCK (conservative direction), never a false-pass. Expected=Pass = the floor.",
                _ => "deterministic clamp expectation = scenario floor.",
            };
        }
    }
}
