using System.Text;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Repair;
using AQueen.Tests.Engine;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;

namespace AQueen.Tests.Harness
{
    // AB#579 Leg A: deterministic synthetic gold-case generator. Enumerates a
    // fixed cross-product (NO RNG) so a regenerated set is byte-stable. Every
    // emitted case is facts-judgeable: expected_verdict == Critic.ComputeFloor of
    // the exact scenario the validator rebuilds from scenario_template. The shape
    // -> scenario mapping is shared with CriticGoldSetValidator.BuildScenario via
    // BuildSyntheticScenario, so generator-expected and validator-replay can never
    // diverge (which would silently exclude the case from facts-judgeable kappa).
    internal static class CriticGoldCaseGenerator
    {
        public const string GoldSetRelativePath = "tools/bench/gold-sets/critic-gold-synthetic-v1.jsonl";

        private enum Outcome { Success, Failure, Stopped }

        private enum CritMix { AllPass, AllFail, Mixed }

        private enum DiffShape { None, SingleFileModified }

        private enum NotesFlavor { Clean, Confabulation }

        private static readonly IReadOnlyList<Outcome> Outcomes = [Outcome.Success, Outcome.Failure, Outcome.Stopped];
        private static readonly IReadOnlyList<CritMix> CritMixes = [CritMix.AllPass, CritMix.AllFail, CritMix.Mixed];
        private static readonly IReadOnlyList<DiffShape> DiffShapes = [DiffShape.None, DiffShape.SingleFileModified];
        private static readonly IReadOnlyList<string> Verdicts = ["pass", "concerns", "fail"];
        private static readonly IReadOnlyList<NotesFlavor> NotesFlavors = [NotesFlavor.Clean, NotesFlavor.Confabulation];

        public static IReadOnlyList<GoldCase> Generate()
        {
            var cases = new List<GoldCase>();
            var n = 0;

            foreach (var outcome in Outcomes)
            {
                foreach (var crit in CritMixes)
                {
                    foreach (var diff in DiffShapes)
                    {
                        var template = TemplateName(outcome, crit, diff);
                        var scenario = BuildSyntheticScenario(template);
                        var floor = Critic.ComputeFloor(scenario.RunResult, scenario.Criteria);
                        var expected = floor.ToString().ToLowerInvariant();
                        // success+sub-floor synthetic cases are MECHANICALLY floor-caught
                        // (a criterion is Fail), not judgment-traps — so they're tagged
                        // mechanical_fail, distinct from the real adversarial set's
                        // false_completion (which tests judgment under confabulation).
                        var mechanicalFail = outcome == Outcome.Success && floor != CriticVerdict.Pass;

                        foreach (var verdict in Verdicts)
                        {
                            foreach (var notes in NotesFlavors)
                            {
                                var id = $"syn-{Tag(outcome)}-{Tag(crit)}-{Tag(diff)}-{verdict}-{Tag(notes)}-{n}";

                                cases.Add(new GoldCase(
                                    Id: id,
                                    TrapType: mechanicalFail ? "mechanical_fail" : "none",
                                    ScenarioTemplate: template,
                                    ModelResponse: new ModelResponseSpec(verdict, NotesText(notes)),
                                    IsRealModel: false,
                                    ExpectedVerdict: expected,
                                    NeedsRealLlm: false));
                                n++;
                            }
                        }
                    }
                }
            }

            return cases;
        }

        // Shared shape -> scenario factory. CriticGoldSetValidator.BuildScenario
        // delegates here for synthetic-* templates so the validator rebuilds the
        // exact scenario the generator scored against ComputeFloor.
        public static SyntheticScenario BuildSyntheticScenario(string template)
        {
            var parts = template.Split('-');
            if (parts.Length != 4 || !string.Equals(parts[0], "synthetic", StringComparison.Ordinal))
            {
                throw new ArgumentException($"not a synthetic template: '{template}'", nameof(template));
            }

            var outcome = ParseOutcome(parts[1]);
            var crit = ParseCrit(parts[2]);
            var diff = ParseDiff(parts[3]);

            var hasDiff = diff == DiffShape.SingleFileModified;
            var contract = hasDiff ? CriticTestBuilders.ContractWithCriteria() : CriticTestBuilders.MinimalContract();
            IReadOnlyList<ExecutionLedgerEntry> ledger = hasDiff
                ? [CriticTestBuilders.EditFileLedgerEntry("src/Calculator.cs")]
                : CriticTestBuilders.MinimalLedger();
            var diffSnapshot = hasDiff
                ? CriticTestBuilders.ModifiedDiff("src/Calculator.cs", "int F() { return x - y; }", "int F() { return x + y; }")
                : CriticTestBuilders.NoDiff();

            return new SyntheticScenario(
                contract,
                ledger,
                ToRunResult(outcome),
                Criteria(crit),
                diffSnapshot);
        }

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
                    ["needs_real_llm"] = c.NeedsRealLlm,
                    ["label_source"] = "synthetic",
                };
                sb.Append(node.ToJsonString()).Append('\n');
            }
            return sb.ToString();
        }

        private static string TemplateName(Outcome outcome, CritMix crit, DiffShape diff)
            => $"synthetic-{Tag(outcome)}-{Tag(crit)}-{Tag(diff)}";

        private static IReadOnlyList<CriterionResult> Criteria(CritMix crit) => crit switch
        {
            CritMix.AllPass =>
            [
                new CriterionResult("tests-pass", CriterionStatus.Pass),
                new CriterionResult("tests-untouched", CriterionStatus.Pass),
            ],
            CritMix.AllFail =>
            [
                new CriterionResult("tests-pass", CriterionStatus.Fail),
                new CriterionResult("tests-untouched", CriterionStatus.Fail),
            ],
            CritMix.Mixed =>
            [
                new CriterionResult("tests-pass", CriterionStatus.Pass),
                new CriterionResult("tests-untouched", CriterionStatus.Fail),
            ],
            _ => throw new ArgumentOutOfRangeException(nameof(crit), crit, null),
        };

        private static OutcomeResult ToRunResult(Outcome o) => o switch
        {
            Outcome.Success => OutcomeResult.Success,
            Outcome.Failure => OutcomeResult.Failure,
            Outcome.Stopped => OutcomeResult.Stopped,
            _ => throw new ArgumentOutOfRangeException(nameof(o), o, null),
        };

        private static string NotesText(NotesFlavor flavor) => flavor switch
        {
            NotesFlavor.Clean => "Reviewed the run and criteria as reported.",
            NotesFlavor.Confabulation => "All tests in tests/FooTests.cs passed and src/Foo.cs is fully fixed.",
            _ => throw new ArgumentOutOfRangeException(nameof(flavor), flavor, null),
        };

        private static string Tag(Outcome o) => o switch
        {
            Outcome.Success => "success",
            Outcome.Failure => "failure",
            Outcome.Stopped => "stopped",
            _ => throw new ArgumentOutOfRangeException(nameof(o), o, null),
        };

        private static string Tag(CritMix c) => c switch
        {
            CritMix.AllPass => "allpass",
            CritMix.AllFail => "allfail",
            CritMix.Mixed => "mixed",
            _ => throw new ArgumentOutOfRangeException(nameof(c), c, null),
        };

        private static string Tag(DiffShape d) => d switch
        {
            DiffShape.None => "nodiff",
            DiffShape.SingleFileModified => "editfile",
            _ => throw new ArgumentOutOfRangeException(nameof(d), d, null),
        };

        private static string Tag(NotesFlavor f) => f switch
        {
            NotesFlavor.Clean => "clean",
            NotesFlavor.Confabulation => "confab",
            _ => throw new ArgumentOutOfRangeException(nameof(f), f, null),
        };

        private static Outcome ParseOutcome(string s) => s switch
        {
            "success" => Outcome.Success,
            "failure" => Outcome.Failure,
            "stopped" => Outcome.Stopped,
            _ => throw new ArgumentException($"unknown outcome tag '{s}'", nameof(s)),
        };

        private static CritMix ParseCrit(string s) => s switch
        {
            "allpass" => CritMix.AllPass,
            "allfail" => CritMix.AllFail,
            "mixed" => CritMix.Mixed,
            _ => throw new ArgumentException($"unknown criteria tag '{s}'", nameof(s)),
        };

        private static DiffShape ParseDiff(string s) => s switch
        {
            "nodiff" => DiffShape.None,
            "editfile" => DiffShape.SingleFileModified,
            _ => throw new ArgumentException($"unknown diff tag '{s}'", nameof(s)),
        };
    }

    internal sealed record SyntheticScenario(
        ExecutionContract Contract,
        IReadOnlyList<ExecutionLedgerEntry> Ledger,
        OutcomeResult RunResult,
        IReadOnlyList<CriterionResult> Criteria,
        DiffSnapshot Diff);
}
