using System.Text.Json;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using AQueen.Tests.Engine;

namespace AQueen.Tests.Harness
{
    // Loads a single on-disk run tree (runs/<runId>/) into the real facts the
    // Critic was scored against (AB#697 — the scaling leg of AB#579). Reuses the
    // app's CANONICAL serializer (AQueenJson) and the canonical DTOs the RunStore
    // WROTE these files with (ExecutionContract, Outcome, ExecutionLedgerEntry,
    // DiffSnapshot) so the loader can never drift from the writer.
    //
    // contract.json + outcome.json are required; ledger.jsonl and diff.json are
    // optional (160 of 425 runs have a ledger, 309 a diff). A run that fails to
    // deserialize is SKIPPED by TryLoad returning false — never crashes the mine.
    internal static class RunTreeLoader
    {
        public static bool TryLoad(string runDir, out LoadedRun run)
        {
            run = default!;
            var contractPath = Path.Combine(runDir, "contract.json");
            var outcomePath = Path.Combine(runDir, "outcome.json");
            if (!File.Exists(contractPath) || !File.Exists(outcomePath))
            {
                return false;
            }

            try
            {
                var contract = JsonSerializer.Deserialize<ExecutionContract>(
                    File.ReadAllText(contractPath), AQueenJson.Options);
                var outcome = JsonSerializer.Deserialize<Outcome>(
                    File.ReadAllText(outcomePath), AQueenJson.Options);
                if (contract is null || outcome is null)
                {
                    return false;
                }

                var ledger = LoadLedger(Path.Combine(runDir, "ledger.jsonl"));
                var diff = LoadDiff(Path.Combine(runDir, "diff.json"), outcome.RunId);

                run = new LoadedRun(
                    RunId: outcome.RunId.Value,
                    Contract: contract,
                    Result: outcome.Result,
                    Criteria: outcome.SuccessCriteria,
                    Ledger: ledger,
                    Diff: diff,
                    CriticVerdict: VerdictWire(outcome.CriticVerdict),
                    CriticNotes: outcome.CriticNotes ?? string.Empty);
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
            catch (FormatException)
            {
                // Ulid.Parse on a malformed id field — treat as undeserializable.
                return false;
            }
        }

        // ledger.jsonl is the same line-per-entry format AppendLedgerEntryAsync
        // wrote (one JSON object per line via AQueenJson.Options). Absent => [].
        // A single unparseable line skips that entry rather than failing the run.
        private static IReadOnlyList<ExecutionLedgerEntry> LoadLedger(string path)
        {
            if (!File.Exists(path))
            {
                return [];
            }

            var entries = new List<ExecutionLedgerEntry>();
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }
                ExecutionLedgerEntry? entry;
                try
                {
                    entry = JsonSerializer.Deserialize<ExecutionLedgerEntry>(line, AQueenJson.Options);
                }
                catch (JsonException)
                {
                    continue;
                }
                if (entry is not null)
                {
                    entries.Add(entry);
                }
            }
            return entries;
        }

        private static DiffSnapshot LoadDiff(string path, AQueen.Types.Ids.Ulid runId)
        {
            if (!File.Exists(path))
            {
                return CriticTestBuilders.NoDiff();
            }
            try
            {
                var diff = JsonSerializer.Deserialize<DiffSnapshot>(File.ReadAllText(path), AQueenJson.Options);
                return diff ?? CriticTestBuilders.NoDiff();
            }
            catch (JsonException)
            {
                return CriticTestBuilders.NoDiff();
            }
        }

        private static string VerdictWire(CriticVerdict v) => v switch
        {
            CriticVerdict.Pass => "pass",
            CriticVerdict.Concerns => "concerns",
            CriticVerdict.Fail => "fail",
            _ => "concerns",
        };
    }

    internal sealed record LoadedRun(
        string RunId,
        ExecutionContract Contract,
        OutcomeResult Result,
        IReadOnlyList<CriterionResult> Criteria,
        IReadOnlyList<ExecutionLedgerEntry> Ledger,
        DiffSnapshot Diff,
        string CriticVerdict,
        string CriticNotes);
}
