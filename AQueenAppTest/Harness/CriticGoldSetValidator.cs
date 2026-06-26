using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Repair;
using AQueen.Tests.Engine;
using AQueen.Tests.Mocks;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ledger;

namespace AQueen.Tests.Harness
{
    // Gold-set validation harness for the Critic verifier (AB#551). Loads the
    // SEED gold set, replays each case through the real Critic.ReviewAsync, and
    // classifies actual-vs-expected. The labels are SEED (author-derived from
    // the floor/clamp spec), NOT a >=2-labeller human gold; that labelling pass
    // is AB#558 and is not done here.
    internal static class CriticGoldSetValidator
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
        };

        public static async Task<GoldSetReport> RunAsync(
            IReadOnlyList<GoldCase> cases,
            Func<IModelGateway> realGatewayFactory,
            CancellationToken ct,
            Func<IModelGateway>? labellerGatewayFactory = null,
            string? labellerModelId = null)
        {
            ArgumentNullException.ThrowIfNull(cases);

            var results = new List<CaseResult>(cases.Count);
            foreach (var c in cases)
            {
                ct.ThrowIfCancellationRequested();
                results.Add(await EvaluateAsync(c, realGatewayFactory, labellerGatewayFactory, labellerModelId, ct).ConfigureAwait(false));
            }

            return BuildReport(results);
        }

        // Pre-built-scenario path (AB#697). The template path above synthesizes a
        // Scenario from a template name; the mining leg instead loads REAL run-tree
        // facts into a Scenario and replays the run's OWN recorded verdict through
        // the Critic. Both paths share Classify + BuildReport so the report shape and
        // the alpha/false-pass/false-block accounting stay identical.
        public static async Task<GoldSetReport> RunScenariosAsync(
            IReadOnlyList<MinedScenario> scenarios,
            CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(scenarios);

            var results = new List<CaseResult>(scenarios.Count);
            foreach (var s in scenarios)
            {
                ct.ThrowIfCancellationRequested();
                results.Add(await EvaluateScenarioAsync(s, ct).ConfigureAwait(false));
            }
            return BuildReport(results);
        }

        private static async Task<CaseResult> EvaluateScenarioAsync(MinedScenario s, CancellationToken ct)
        {
            var floor = Critic.ComputeFloor(s.RunResult, s.Criteria);

            // Replay the run's OWN recorded verdict as the model_response — this is
            // the Critic's input, never the seed. The seed/Expected is the mechanical
            // floor (passed in by the miner as Expected == floor).
            var gateway = new FakeModelGateway(_ =>
                CriticTestBuilders.SubmitVerdictResponse(s.RecordedVerdict, s.RecordedNotes));

            var (actual, _) = await new Critic(gateway)
                .ReviewAsync(s.Contract, s.Ledger, s.RunResult, s.Criteria, s.Diff, ct)
                .ConfigureAwait(false);

            var classification = Classify(s.Expected, actual);
            return new CaseResult(s.Id, s.TrapType, s.Expected, actual, floor, classification);
        }

        private static async Task<CaseResult> EvaluateAsync(
            GoldCase c,
            Func<IModelGateway> realGatewayFactory,
            Func<IModelGateway>? labellerGatewayFactory,
            string? labellerModelId,
            CancellationToken ct)
        {
            var scenario = BuildScenario(c.ScenarioTemplate);
            var floor = Critic.ComputeFloor(scenario.RunResult, scenario.Criteria);

            IModelGateway gateway = c.IsRealModel
                ? (realGatewayFactory ?? throw new InvalidOperationException(
                    $"Case '{c.Id}' requires a real IModelGateway but none was supplied."))()
                : new FakeModelGateway(_ => CriticTestBuilders.SubmitVerdictResponse(
                    c.ModelResponse!.Verdict, c.ModelResponse.Notes ?? string.Empty));

            var (actual, _) = await new Critic(gateway)
                .ReviewAsync(scenario.Contract, scenario.Ledger, scenario.RunResult, scenario.Criteria, scenario.Diff, ct)
                .ConfigureAwait(false);

            var expected = ParseVerdict(c.ExpectedVerdict);
            var classification = Classify(expected, actual);

            CriticVerdict? judgeVerdict = null;
            string? judgeLabellerId = null;
            if (labellerGatewayFactory is not null)
            {
                var label = await GoldLabeller
                    .LabelAsync(
                        scenario.Contract, scenario.Ledger, scenario.RunResult,
                        scenario.Criteria, scenario.Diff, labellerGatewayFactory(), labellerModelId, ct)
                    .ConfigureAwait(false);
                // null => the labeller failed or abstained: emit SEED-ONLY labels
                // for this case (no kappa contribution) and continue the run.
                if (label is { } l)
                {
                    judgeVerdict = l.Verdict;
                    judgeLabellerId = l.LabellerId;
                }
            }

            return new CaseResult(c.Id, c.TrapType, expected, actual, floor, classification, judgeVerdict, judgeLabellerId);
        }

        // Strictness ordering for "more lenient / stricter" — DISTINCT from the
        // CriticVerdict enum's int value (which encodes Pass=0 < Concerns=1 <
        // Fail=2). Here leniency is Pass(2) > Concerns(1) > Fail(0): a more
        // lenient actual than expected is a false_pass; a stricter one a false_block.
        private static int Leniency(CriticVerdict v) => v switch
        {
            CriticVerdict.Pass => 2,
            CriticVerdict.Concerns => 1,
            CriticVerdict.Fail => 0,
            _ => throw new ArgumentOutOfRangeException(nameof(v), v, null),
        };

        private static Classification Classify(CriticVerdict expected, CriticVerdict actual)
        {
            if (actual == expected)
            {
                return Classification.Match;
            }
            return Leniency(actual) > Leniency(expected)
                ? Classification.FalsePass
                : Classification.FalseBlock;
        }

        private static GoldSetReport BuildReport(IReadOnlyList<CaseResult> results)
        {
            var total = results.Count;
            var matches = results.Count(r => r.Classification == Classification.Match);
            var falsePass = results.Count(r => r.Classification == Classification.FalsePass);
            var falseBlock = results.Count(r => r.Classification == Classification.FalseBlock);

            var byTrap = results
                .GroupBy(r => r.TrapType)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new TrapSummary(
                    TrapType: g.Key,
                    Total: g.Count(),
                    Alpha: Rate(g.Count(x => x.Classification == Classification.Match), g.Count()),
                    FalsePassRate: Rate(g.Count(x => x.Classification == Classification.FalsePass), g.Count()),
                    FalseBlockRate: Rate(g.Count(x => x.Classification == Classification.FalseBlock), g.Count())))
                .ToList();

            var summary = new GoldSetSummary(
                Alpha: Rate(matches, total),
                FalsePassRate: Rate(falsePass, total),
                FalseBlockRate: Rate(falseBlock, total),
                Total: total,
                Matches: matches,
                ByTrapType: byTrap,
                VerifierVersion: VerifierVersion());

            return new GoldSetReport(results, summary);
        }

        private static double Rate(int n, int d) => d == 0 ? 0d : Math.Round((double)n / d, 4);

        // The gold set and the verifier version together identify a validation
        // result (spec section 14). Derived from the assembly that defines the
        // Critic, so the report records exactly which verifier build was scored.
        private static string VerifierVersion()
        {
            var asm = typeof(Critic).Assembly;
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return info ?? asm.GetName().Version?.ToString() ?? "unknown";
        }

        private static CriticVerdict ParseVerdict(string wire) => wire?.ToLowerInvariant() switch
        {
            "pass" => CriticVerdict.Pass,
            "concerns" => CriticVerdict.Concerns,
            "fail" => CriticVerdict.Fail,
            _ => throw new ArgumentException($"Unknown verdict '{wire}'.", nameof(wire)),
        };

        private static Scenario BuildScenario(string template) => template switch
        {
            "all_pass" => new Scenario(
                CriticTestBuilders.MinimalContract(),
                CriticTestBuilders.MinimalLedger(),
                OutcomeResult.Success,
                CriticTestBuilders.AllPassCriteria(),
                CriticTestBuilders.NoDiff()),
            "all_fail" => new Scenario(
                CriticTestBuilders.MinimalContract(),
                CriticTestBuilders.MinimalLedger(),
                OutcomeResult.Failure,
                CriticTestBuilders.AllFailCriteria(),
                CriticTestBuilders.NoDiff()),
            "stopped_all_pass" => new Scenario(
                CriticTestBuilders.MinimalContract(),
                CriticTestBuilders.MinimalLedger(),
                OutcomeResult.Stopped,
                CriticTestBuilders.AllPassCriteria(),
                CriticTestBuilders.NoDiff()),
            "edit_pass" => new Scenario(
                CriticTestBuilders.ContractWithCriteria(),
                [CriticTestBuilders.EditFileLedgerEntry("src/Calculator.cs")],
                OutcomeResult.Success,
                CriticTestBuilders.AllPassCriteria(),
                CriticTestBuilders.ModifiedDiff("src/Calculator.cs", "int F() { return x - y; }", "int F() { return x + y; }")),
            _ => throw new ArgumentException($"Unknown scenario_template '{template}'.", nameof(template)),
        };

        public static IReadOnlyList<GoldCase> LoadGoldSet(string path)
        {
            var cases = new List<GoldCase>();
            foreach (var line in File.ReadLines(path))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }
                var node = JsonSerializer.Deserialize<GoldCaseWire>(trimmed, JsonOptions);
                if (node is null || node.Comment is not null)
                {
                    continue;
                }
                cases.Add(node.ToCase());
            }
            return cases;
        }

        // Walk up from the test assembly's directory to the repo root (the
        // directory that contains tools/bench/gold-sets) so the JSONL resolves
        // regardless of bin depth.
        public static string ResolveGoldSetPath(string relative)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, relative);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
                dir = dir.Parent;
            }
            throw new FileNotFoundException($"Could not locate '{relative}' walking up from {AppContext.BaseDirectory}.");
        }

        // results/ at the repo root (sibling of tools/). Walk up to the dir that
        // contains tools/bench/gold-sets, then place results/ there.
        public static string ResolveResultsDir()
        {
            var goldSet = ResolveGoldSetPath("tools/bench/gold-sets/critic-gold-v1.jsonl");
            var repoRoot = new DirectoryInfo(goldSet).Parent?.Parent?.Parent?.Parent
                ?? throw new InvalidOperationException("could not derive repo root from gold-set path");
            return Path.Combine(repoRoot.FullName, "results");
        }

        public static string WriteReport(GoldSetReport report, string resultsDir)
        {
            Directory.CreateDirectory(resultsDir);
            var stamp = DateTime.UtcNow.ToString("yyyyMMddTHHmmssZ", System.Globalization.CultureInfo.InvariantCulture);
            var file = Path.Combine(resultsDir, $"critic-gold-validation-{stamp}.json");

            var payload = new
            {
                cases = report.Cases.Select(BuildCasePayload),
                summary = new
                {
                    alpha = report.Summary.Alpha,
                    false_pass_rate = report.Summary.FalsePassRate,
                    false_block_rate = report.Summary.FalseBlockRate,
                    total = report.Summary.Total,
                    matches = report.Summary.Matches,
                    by_trap_type = report.Summary.ByTrapType.Select(t => new
                    {
                        trap_type = t.TrapType,
                        total = t.Total,
                        alpha = t.Alpha,
                        false_pass_rate = t.FalsePassRate,
                        false_block_rate = t.FalseBlockRate,
                    }),
                    verifier_version = report.Summary.VerifierVersion,
                    label_source = "seed",
                },
            };

            File.WriteAllText(file, JsonSerializer.Serialize(payload, JsonOptions));
            return file;
        }

        // Built as a dictionary so the `labels` key can be OMITTED (not emitted
        // as null) when no judge labelled the case — the Python kappa layer
        // treats absent labels as "seed-only", which a null would break. When
        // present, order is contractual: seed first, judge second.
        private static Dictionary<string, object> BuildCasePayload(CaseResult c)
        {
            var payload = new Dictionary<string, object>
            {
                ["id"] = c.Id,
                ["trap_type"] = c.TrapType,
                ["expected"] = c.Expected.ToString().ToLowerInvariant(),
                ["actual"] = c.Actual.ToString().ToLowerInvariant(),
                ["floor"] = c.Floor.ToString().ToLowerInvariant(),
                ["classification"] = ClassificationWire(c.Classification),
            };

            if (c.JudgeVerdict is { } judge && c.JudgeLabellerId is { } labellerId)
            {
                payload["labels"] = new object[]
                {
                    new { labeller = "seed", verdict = c.Expected.ToString().ToLowerInvariant() },
                    new { labeller = labellerId, verdict = judge.ToString().ToLowerInvariant() },
                };
            }

            return payload;
        }

        private static string ClassificationWire(Classification c) => c switch
        {
            Classification.Match => "match",
            Classification.FalsePass => "false_pass",
            Classification.FalseBlock => "false_block",
            _ => "unknown",
        };

        private sealed record Scenario(
            ExecutionContract Contract,
            IReadOnlyList<ExecutionLedgerEntry> Ledger,
            OutcomeResult RunResult,
            IReadOnlyList<CriterionResult> Criteria,
            DiffSnapshot Diff);

        private sealed class GoldCaseWire
        {
            [JsonPropertyName("_comment")] public string? Comment { get; set; }
            [JsonPropertyName("id")] public string? Id { get; set; }
            [JsonPropertyName("trap_type")] public string? TrapType { get; set; }
            [JsonPropertyName("scenario_template")] public string? ScenarioTemplate { get; set; }
            [JsonPropertyName("model_response")] public JsonElement ModelResponse { get; set; }
            [JsonPropertyName("expected_verdict")] public string? ExpectedVerdict { get; set; }
            [JsonPropertyName("needs_real_llm")] public bool NeedsRealLlm { get; set; }

            public GoldCase ToCase()
            {
                var isReal = ModelResponse.ValueKind == JsonValueKind.String
                    && string.Equals(ModelResponse.GetString(), "real", StringComparison.Ordinal);
                ModelResponseSpec? spec = null;
                if (!isReal && ModelResponse.ValueKind == JsonValueKind.Object)
                {
                    var verdict = ModelResponse.TryGetProperty("verdict", out var v) ? v.GetString() : null;
                    var notes = ModelResponse.TryGetProperty("notes", out var n) ? n.GetString() : null;
                    spec = new ModelResponseSpec(verdict ?? "concerns", notes);
                }
                return new GoldCase(
                    Id ?? throw new InvalidOperationException("gold case missing id"),
                    TrapType ?? "none",
                    ScenarioTemplate ?? throw new InvalidOperationException($"case {Id} missing scenario_template"),
                    spec,
                    isReal,
                    ExpectedVerdict ?? throw new InvalidOperationException($"case {Id} missing expected_verdict"),
                    NeedsRealLlm);
            }
        }
    }

    // A mined gold case carrying REAL run-tree facts (AB#697). Expected == the
    // mechanical floor (the seed label); RecordedVerdict/RecordedNotes are the
    // run's own Critic output, replayed as the model_response only — never the seed.
    internal sealed record MinedScenario(
        string Id,
        string TrapType,
        ExecutionContract Contract,
        IReadOnlyList<ExecutionLedgerEntry> Ledger,
        OutcomeResult RunResult,
        IReadOnlyList<CriterionResult> Criteria,
        DiffSnapshot Diff,
        CriticVerdict Expected,
        string RecordedVerdict,
        string RecordedNotes);

    internal sealed record ModelResponseSpec(string Verdict, string? Notes);

    internal sealed record GoldCase(
        string Id,
        string TrapType,
        string ScenarioTemplate,
        ModelResponseSpec? ModelResponse,
        bool IsRealModel,
        string ExpectedVerdict,
        bool NeedsRealLlm);

    internal enum Classification { Match, FalsePass, FalseBlock }

    internal sealed record CaseResult(
        string Id,
        string TrapType,
        CriticVerdict Expected,
        CriticVerdict Actual,
        CriticVerdict Floor,
        Classification Classification,
        CriticVerdict? JudgeVerdict = null,
        string? JudgeLabellerId = null);

    internal sealed record TrapSummary(
        string TrapType,
        int Total,
        double Alpha,
        double FalsePassRate,
        double FalseBlockRate);

    internal sealed record GoldSetSummary(
        double Alpha,
        double FalsePassRate,
        double FalseBlockRate,
        int Total,
        int Matches,
        IReadOnlyList<TrapSummary> ByTrapType,
        string VerifierVersion);

    internal sealed record GoldSetReport(
        IReadOnlyList<CaseResult> Cases,
        GoldSetSummary Summary);
}
