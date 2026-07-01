using System.Globalization;
using System.Text;
using System.Text.Json;
using AQueen.Types;
using AQueen.Types.Acceptance;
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
        var line = JsonSerializer.Serialize(LedgerEntryHash.Stamp(entry), AQueenJson.Options) + "\n";
        await File.AppendAllTextAsync(Path.Combine(dir, "ledger.jsonl"), line, Utf8NoBom, ct)
            .ConfigureAwait(false);
    }

    // Append-only activity journal (replay cursor) — distinct from ledger.jsonl.
    // Written AFTER an activity's side-effect completes; a present entry means
    // the side-effect already landed and must be replayed, not re-executed.
    public async Task AppendActivityAsync(ActivityJournalEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var dir = RunDirectory(entry.RunId);
        Directory.CreateDirectory(dir);
        var line = JsonSerializer.Serialize(entry, AQueenJson.Options) + "\n";
        await File.AppendAllTextAsync(Path.Combine(dir, "journal.jsonl"), line, Utf8NoBom, ct)
            .ConfigureAwait(false);
    }

    // AB#529 saga compensation: append a before-image snapshot. Same atomic-append
    // + BOM-suppressing serialization as the activity journal; distinct file
    // (compensation.jsonl) so the replay cursor and the rollback log never mix.
    public async Task AppendCompensationAsync(CompensationEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var dir = RunDirectory(entry.RunId);
        Directory.CreateDirectory(dir);
        var line = JsonSerializer.Serialize(entry, AQueenJson.Options) + "\n";
        await File.AppendAllTextAsync(Path.Combine(dir, "compensation.jsonl"), line, Utf8NoBom, ct)
            .ConfigureAwait(false);
    }

    // AB#529: the ordered compensation log for a run. Empty when none exists
    // (no side-effecting action ran). File order is chronological — the rollback
    // iterates it in reverse. Tolerates a torn final line the same way the journal
    // reader does: a process killed mid-append leaves a truncated tail that must
    // be skipped, while a parse failure on any earlier line is real corruption.
    public async Task<IReadOnlyList<CompensationEntry>> ReadCompensationLogAsync(Ulid runId, CancellationToken ct)
    {
        var path = Path.Combine(RunDirectory(runId), "compensation.jsonl");
        if (!File.Exists(path))
        {
            return [];
        }

        var lines = await File.ReadAllLinesAsync(path, ct).ConfigureAwait(false);
        var entries = new List<CompensationEntry>();
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            CompensationEntry? entry;
            try
            {
                entry = JsonSerializer.Deserialize<CompensationEntry>(line, AQueenJson.Options);
            }
            catch (JsonException) when (IsLastContentLine(lines, i))
            {
                break;
            }

            if (entry is not null)
            {
                entries.Add(entry);
            }
        }
        return entries;
    }

    // Reads the ordered journal for a run. Returns empty when no journal exists
    // (a fresh run). The order is append order, which is also activity order.
    public async Task<IReadOnlyList<ActivityJournalEntry>> ReadJournalAsync(Ulid runId, CancellationToken ct)
    {
        var path = Path.Combine(RunDirectory(runId), "journal.jsonl");
        if (!File.Exists(path))
        {
            return [];
        }

        var lines = await File.ReadAllLinesAsync(path, ct).ConfigureAwait(false);
        var entries = new List<ActivityJournalEntry>();
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            ActivityJournalEntry? entry;
            try
            {
                entry = JsonSerializer.Deserialize<ActivityJournalEntry>(line, AQueenJson.Options);
            }
            catch (JsonException) when (IsLastContentLine(lines, i))
            {
                // A process killed mid-append leaves a torn final line. Tolerate it:
                // skip the partial trailing record so the run can still resume (the
                // unfinished activity simply re-executes live). A parse failure on any
                // EARLIER line is genuine mid-file corruption and must still throw.
                break;
            }

            if (entry is not null)
            {
                entries.Add(entry);
            }
        }
        return entries;
    }

    // A torn write only ever affects the FINAL record. A line is the last
    // content line when every later line is blank, so a parse failure there is
    // a truncated tail (skip-safe), not mid-file corruption (must fail loud).
    private static bool IsLastContentLine(string[] lines, int index)
    {
        for (var j = index + 1; j < lines.Length; j++)
        {
            if (!string.IsNullOrWhiteSpace(lines[j]))
            {
                return false;
            }
        }
        return true;
    }

    // True when the run has a journal.jsonl on disk — i.e. it has begun executing
    // (at least one activity was attempted). A resumable run must have one; a run
    // that never started has nothing to replay.
    public bool HasJournal(Ulid runId)
        => File.Exists(Path.Combine(RunDirectory(runId), "journal.jsonl"));

    // True when outcome.json exists. WriteOutcomeAsync only writes it at run END,
    // so its absence means the run is unfinished — the load-bearing signal the
    // resumption scan uses to distinguish a mid-flight run from a completed one.
    public bool HasOutcome(Ulid runId)
        => File.Exists(Path.Combine(RunDirectory(runId), "outcome.json"));

    // AB#575 sub-item 1: durable compensation-recovery markers. The Compensator
    // restores in REVERSE, so a process killed partway through rollback restores the
    // failure-trigger file FIRST — leaving the live (non-journaled) trigger looking
    // un-fired, so a plain resume never re-runs rollback and the other edited files
    // stay edited (all-or-nothing violated). These run-dir marker files give the
    // resume hook a signal that survives the kill, independent of the live trigger:
    // "started" is written before rollback, "complete" after. Same BOM-suppressing
    // write + File.Exists probe pattern as the other run-dir artifacts.
    public async Task MarkCompensationStartedAsync(Ulid runId, CancellationToken ct)
    {
        var dir = RunDirectory(runId);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "compensation.started"), runId.Value, Utf8NoBom, ct)
            .ConfigureAwait(false);
    }

    public async Task MarkCompensationCompleteAsync(Ulid runId, CancellationToken ct)
    {
        var dir = RunDirectory(runId);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "compensation.complete"), runId.Value, Utf8NoBom, ct)
            .ConfigureAwait(false);
    }

    // True when a run ever BEGAN compensation. started-exists is the recovery signal;
    // "complete" is diagnostic-only. The only resumable state with "started" present is
    // a run killed before outcome.json — which always already committed to terminal
    // Failure — so the resume hook must finish rollback regardless of "complete".
    // Rollback is idempotent, so re-running a finished rollback is a harmless no-op.
    // This also covers the after-rollback-before-outcome kill window (both markers
    // present, no outcome) that a started-without-complete check would miss (AB#575).
    public bool CompensationStarted(Ulid runId)
        => File.Exists(Path.Combine(RunDirectory(runId), "compensation.started"));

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

    // AB#751: the born-verified AcceptanceDecision — a verification record under the
    // run tree. runId is explicit (the decision carries no RunId field). The
    // Evidence Bundle it references is content-addressed (evidenceRef); a full
    // content-addressed blob store for artifact bodies is deferred to AB#753.
    public async Task WriteAcceptanceAsync(AcceptanceDecision decision, Ulid runId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(decision);
        var dir = RunDirectory(runId);
        Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(decision, AQueenJson.Indented);
        await File.WriteAllTextAsync(Path.Combine(dir, "acceptance.json"), json, Utf8NoBom, ct)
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
        // AB#570: surface the escalation audit (cost/turns/diff) in the human-readable
        // outcome too, not just outcome.json. Read from outcome.json fields, so the .md
        // stays regeneratable. Only present when escalation was attempted.
        if (outcome.Escalation is { } esc)
        {
            sb.Append("- **Escalation:** ")
              .Append(outcome.Escalated ? "rescued by claude-cli delegate" : "attempted, not rescued")
              .Append(" (turns ").Append(esc.NumTurns.ToString(CultureInfo.InvariantCulture))
              .Append(", cost ").Append(esc.CostUsd.ToString(CultureInfo.InvariantCulture))
              .Append(", files ").Append(esc.FilesChanged.ToString(CultureInfo.InvariantCulture))
              .Append(esc.EscapeDetected ? ", ESCAPE-DETECTED" : string.Empty)
              .Append(")\n");
        }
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
