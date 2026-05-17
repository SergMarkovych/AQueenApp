using System.Globalization;
using System.Text;
using System.Text.Json;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;

namespace AQueen.App.Engine.Persistence;

// Writes the on-disk run tree per docs/03-execution-truth.md §5:
//   runs/<runId>/contract.json   — sealed contract (immutable)
//   runs/<runId>/ledger.jsonl    — append-only, one entry per loop iteration
//   runs/<runId>/outcome.json    — machine-readable summary (canon)
//   runs/<runId>/outcome.md      — deterministic rendering of outcome.json
//   runs/<runId>/artifacts/      — captured failures, snapshots
//
// model-calls.jsonl is written separately by JsonlAuditor.
public sealed class RunStore
{
    // Encoding.UTF8 emits a BOM (EF BB BF) on the first write to a new file —
    // System.Text.Json tolerates it on read but third-party JSONL tooling
    // (python -m json.tool, jq -c on first line, etc.) chokes. Use a
    // BOM-suppressing UTF-8 encoding for every write.
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _runsRoot;

    public RunStore(string runsRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(runsRoot);
        _runsRoot = runsRoot;
    }

    public string RunDirectory(Ulid runId) => Path.Combine(_runsRoot, runId.Value);

    public async Task WriteContractAsync(ExecutionContract contract, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var dir = RunDirectory(contract.RunId);
        Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(contract, AQueenJson.Indented);
        await File.WriteAllTextAsync(Path.Combine(dir, "contract.json"), json, Utf8NoBom, ct)
            .ConfigureAwait(false);
    }

    public async Task AppendLedgerEntryAsync(ExecutionLedgerEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var dir = RunDirectory(entry.RunId);
        Directory.CreateDirectory(dir);
        var line = JsonSerializer.Serialize(entry, AQueenJson.Options) + "\n";
        await File.AppendAllTextAsync(Path.Combine(dir, "ledger.jsonl"), line, Utf8NoBom, ct)
            .ConfigureAwait(false);
    }

    public async Task WriteOutcomeAsync(Outcome outcome, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        var dir = RunDirectory(outcome.RunId);
        Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(outcome, AQueenJson.Indented);
        await File.WriteAllTextAsync(Path.Combine(dir, "outcome.json"), json, Utf8NoBom, ct)
            .ConfigureAwait(false);

        var markdown = RenderMarkdown(outcome);
        await File.WriteAllTextAsync(Path.Combine(dir, "outcome.md"), markdown, Utf8NoBom, ct)
            .ConfigureAwait(false);
    }

    public async Task WriteDiffSnapshotAsync(DiffSnapshot snapshot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var dir = RunDirectory(snapshot.RunId);
        Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(snapshot, AQueenJson.Indented);
        await File.WriteAllTextAsync(Path.Combine(dir, "diff.json"), json, Utf8NoBom, ct)
            .ConfigureAwait(false);
    }

    public async Task WriteFailureArtifactAsync(Ulid runId, FailureHandling failure, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(failure);
        var artifactsDir = Path.Combine(RunDirectory(runId), "artifacts");
        Directory.CreateDirectory(artifactsDir);
        var json = JsonSerializer.Serialize(failure, AQueenJson.Indented);
        await File.WriteAllTextAsync(Path.Combine(artifactsDir, "failure.json"), json, Utf8NoBom, ct)
            .ConfigureAwait(false);
    }

    // Deterministic — outcome.md must be regeneratable from outcome.json alone.
    private static string RenderMarkdown(Outcome outcome)
    {
        var sb = new StringBuilder();
        sb.Append("# Run ").Append(outcome.RunId.Value).Append('\n').Append('\n');
        sb.Append("- **Result:** ").Append(outcome.Result).Append('\n');
        sb.Append("- **Contract:** ").Append(outcome.ContractId.Value).Append('\n');
        sb.Append("- **Task:** ").Append(outcome.TaskId.Value).Append('\n');
        sb.Append("- **Steps:** ").Append(outcome.TotalSteps.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("- **Duration:** ").Append(outcome.TotalDurationMs.ToString(CultureInfo.InvariantCulture)).Append(" ms\n");
        sb.Append("- **Tokens:** ")
          .Append((outcome.TotalUsage.InputTokens + outcome.TotalUsage.OutputTokens).ToString(CultureInfo.InvariantCulture))
          .Append(" (in ").Append(outcome.TotalUsage.InputTokens.ToString(CultureInfo.InvariantCulture))
          .Append(" / out ").Append(outcome.TotalUsage.OutputTokens.ToString(CultureInfo.InvariantCulture))
          .Append(")\n");
        sb.Append("- **Cost:** ").Append(outcome.TotalUsage.Cost.Currency).Append(' ').Append(outcome.TotalUsage.Cost.Amount).Append('\n');
        sb.Append("- **Critic verdict:** ").Append(outcome.CriticVerdict).Append('\n');
        sb.Append('\n');

        sb.Append("## Success criteria\n\n");
        foreach (var criterion in outcome.SuccessCriteria)
        {
            sb.Append("- ").Append(criterion.CriterionId).Append(": ").Append(criterion.Status).Append('\n');
        }
        sb.Append('\n');

        sb.Append("## Critic notes\n\n");
        sb.Append(outcome.CriticNotes).Append('\n');

        if (outcome.FailureHandling is { } failure)
        {
            sb.Append('\n').Append("## Failure\n\n");
            sb.Append("- **Stop condition:** ").Append(failure.StopCondition).Append('\n');
            sb.Append("- **Escalation target:** ").Append(failure.EscalationTarget).Append('\n');
            sb.Append("- **Healer candidate:** ").Append(failure.HealerCandidate).Append('\n');
        }

        return sb.ToString();
    }
}
