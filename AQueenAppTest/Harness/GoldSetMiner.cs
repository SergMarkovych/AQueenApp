using System.Security.Cryptography;
using System.Text;
using AQueen.App.Engine.Repair;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;

namespace AQueen.Tests.Harness
{
    // Mines the on-disk run trees into a stratified, deduplicated gold set (AB#697,
    // scaling leg of AB#579). The seed/Expected label for every case is the
    // mechanical FLOOR (Critic.ComputeFloor) — NOT the run's recorded criticVerdict,
    // which is the Critic's own untrusted output. Using the recorded verdict as the
    // seed would make alpha measure the Critic against itself.
    internal static class GoldSetMiner
    {
        public static IReadOnlyList<MinedScenario> MineCases(
            string runsRoot, int perStratumCap, out MiningStats stats)
        {
            ArgumentException.ThrowIfNullOrEmpty(runsRoot);

            var loaded = 0;
            var skipped = 0;
            var seenHashes = new HashSet<string>(StringComparer.Ordinal);
            // Per-result strata, each capped independently so no single outcome
            // (the seed set's all-pass skew is what capped its kappa) dominates.
            var byStratum = new Dictionary<OutcomeResult, List<MinedScenario>>
            {
                [OutcomeResult.Success] = [],
                [OutcomeResult.Failure] = [],
                [OutcomeResult.Stopped] = [],
            };

            // Deterministic order so the same disk produces the same cap selection.
            var runDirs = Directory.Exists(runsRoot)
                ? Directory.GetDirectories(runsRoot).OrderBy(d => d, StringComparer.Ordinal).ToList()
                : [];

            foreach (var runDir in runDirs)
            {
                if (!RunTreeLoader.TryLoad(runDir, out var run))
                {
                    skipped++;
                    continue;
                }
                loaded++;

                var floor = Critic.ComputeFloor(run.Result, run.Criteria);
                var trapType = TrapType(run.Result, run.Criteria);
                var hash = ContentHash(run);

                if (!seenHashes.Add(hash))
                {
                    continue; // near-identical case already represented
                }

                var bucket = byStratum[run.Result];
                if (bucket.Count >= perStratumCap)
                {
                    continue;
                }

                bucket.Add(new MinedScenario(
                    Id: run.RunId,
                    TrapType: trapType,
                    Contract: run.Contract,
                    Ledger: run.Ledger,
                    RunResult: run.Result,
                    Criteria: run.Criteria,
                    Diff: run.Diff,
                    Expected: floor,
                    RecordedVerdict: run.CriticVerdict,
                    RecordedNotes: run.CriticNotes));
            }

            var all = byStratum.Values.SelectMany(b => b)
                .OrderBy(s => s.Id, StringComparer.Ordinal)
                .ToList();

            stats = new MiningStats(
                Loaded: loaded,
                Skipped: skipped,
                SuccessCount: byStratum[OutcomeResult.Success].Count,
                FailureCount: byStratum[OutcomeResult.Failure].Count,
                StoppedCount: byStratum[OutcomeResult.Stopped].Count);
            return all;
        }

        // Deterministic trap label derived from the outcome SHAPE only, enough to
        // stratify the per-trap report:
        //   stopped               -> "stopped"
        //   failure               -> "failure_criterion_fail"
        //   success + all pass    -> "success_all_pass"
        //   success + any non-pass-> "success_mixed"
        private static string TrapType(OutcomeResult result, IReadOnlyList<CriterionResult> criteria)
        {
            if (result == OutcomeResult.Stopped)
            {
                return "stopped";
            }
            if (result == OutcomeResult.Failure)
            {
                return "failure_criterion_fail";
            }
            var allPass = criteria.All(c => c.Status == CriterionStatus.Pass);
            return allPass ? "success_all_pass" : "success_mixed";
        }

        // Content hash over the actual CRITIC-FACING input, not just the coarse
        // outcome shape. DEVIATION from the spec's literal four-field hash (result,
        // criteria statuses, diff presence, ledger step count): on this disk the
        // outcome SHAPE is low-cardinality by design (~17 distinct combinations
        // across 425 runs), so a presence-only hash collapses the corpus to ~52 and
        // discards genuinely-distinct cases that exercise different Critic prompts.
        // "Near-identical" is defined by the Critic input — the contract goal, the
        // edited paths + before/after content hashes, the ledger step count, and the
        // recorded verdict (the model_response replayed) — so two runs reviewing
        // different code stay distinct while true byte-identical duplicates collapse.
        private static string ContentHash(LoadedRun run)
        {
            var sb = new StringBuilder();
            sb.Append(run.Result).Append('|');
            foreach (var c in run.Criteria)
            {
                sb.Append(c.CriterionId).Append('=').Append(c.Status).Append(';');
            }
            sb.Append("|goal=").Append(run.Contract.Goal);
            sb.Append("|steps=").Append(run.Ledger.Count);
            sb.Append("|verdict=").Append(run.CriticVerdict);
            sb.Append("|notes=").Append(run.CriticNotes);
            // Hash the actual diff CONTENT (path + before/after text), not the stored
            // Before/AfterHash fields — many runs carry empty/placeholder hash fields
            // that collapse genuinely-distinct edits. Content is the Critic-facing input.
            sb.Append("|diff=");
            foreach (var e in run.Diff.Entries)
            {
                sb.Append(e.Path).Append(':').Append(e.Status)
                  .Append(':').Append(e.BeforeContent).Append(':').Append(e.AfterContent).Append(';');
            }
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            return Convert.ToHexString(bytes);
        }
    }

    internal sealed record MiningStats(
        int Loaded,
        int Skipped,
        int SuccessCount,
        int FailureCount,
        int StoppedCount);
}
