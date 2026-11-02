using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Memory;
using AQueen.Types.Serialization;

namespace AQueen.App.Engine.Persistence;

// Writes the on-disk run tree per docs/03-execution-truth.md §5:
//   runs/<runId>/contract.json   — sealed contract (immutable)
//   runs/<runId>/ledger.jsonl    — append-only, one entry per loop iteration
//   runs/<runId>/outcome.json    — machine-readable summary (canon)
//   runs/<runId>/outcome.json.sig — AB#832 HMAC over outcome.json's exact bytes (ledger key)
//   runs/<runId>/outcome.md      — deterministic rendering of outcome.json
//   runs/<runId>/artifacts/      — captured failures, snapshots
//   runs/<runId>/compile-shadow.json — ADR-0022 Phase 3 shadow compile (Shadow mode only)
//
// model-calls.jsonl is written separately by JsonlAuditor.
public sealed class RunStore
{
    // Encoding.UTF8 emits a BOM (EF BB BF) on the first write to a new file —
    // System.Text.Json tolerates it on read but third-party JSONL tooling
    // (python -m json.tool, jq -c on first line, etc.) chokes. Use a
    // BOM-suppressing UTF-8 encoding for every write.
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    // AB#812: progress.json is read on every UI poll; a document past this size is not
    // one WriteProgress produced (the full phase history is well under 2 KB), so it is
    // treated as unreadable rather than parsed.
    internal const int MaxProgressBytes = 64 * 1024;

    // AB#828: outcome.json is read back only by the startup scan; a real one is a few KB.
    internal const int MaxOutcomeBytes = 1024 * 1024;

    // AB#832: a signature is 64 hex characters; anything longer is not one.
    private const int MaxOutcomeSignatureBytes = 256;

    public const string OutcomeSignatureFileName = "outcome.json.sig";

    public const string JournalFileName = "journal.jsonl";

    private readonly string _runsRoot;

    // AB#754: when present, ledger appends are HMAC hash-chained and reads/resume
    // verify the chain. When null (directly-constructed test instances only), the
    // ledger is written and read as legacy/unchained — never reachable from the
    // production DI graph, which always injects the signer.
    private readonly ILedgerChainSigner? _chainSigner;

    // AB#832: signs outcome.json. Production always injects it; when null (test instances
    // only) outcomes are written unsigned and never read back as verified.
    private readonly IOutcomeSigner? _outcomeSigner;

    // AB#849: signs journal.jsonl and verifies it on every read. Production always injects it;
    // when null (directly-constructed test instances only) the journal is written and read
    // unsigned, as before AB#849.
    private readonly IJournalSigner? _journalSigner;

    // AB#849: re-verifying the whole journal on every append is quadratic over a run (2,000
    // appends took ~19 s). The head caches what this store itself wrote and is never a source
    // of trust for a read; it is bounded and dropped when the run's outcome is written.
    private const int MaxCachedJournalHeads = 128;

    private readonly ConcurrentDictionary<Ulid, JournalHead> _journalHeads = new();

    public RunStore(
        string runsRoot,
        ILedgerChainSigner? chainSigner = null,
        IOutcomeSigner? outcomeSigner = null,
        IJournalSigner? journalSigner = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(runsRoot);
        if (journalSigner is not null && chainSigner is null)
        {
            // AB#849: the signed journal is anchored to the chained ledger; one without the other
            // would verify a journal that any cut can roll back.
            throw new ArgumentException("A journal signer needs a ledger chain signer.", nameof(journalSigner));
        }

        _runsRoot = runsRoot;
        _chainSigner = chainSigner;
        _outcomeSigner = outcomeSigner;
        _journalSigner = journalSigner;
    }

    public string RunDirectory(Ulid runId) => Path.Combine(_runsRoot, runId.Value);

    public async Task WriteContractAsync(ExecutionContract contract, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var dir = RunDirectory(contract.RunId);
        Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(contract, AQueenJson.Indented);
        await WriteAtomicAsync(Path.Combine(dir, "contract.json"), json, ct)
            .ConfigureAwait(false);
    }

    // AB#746: the recall snapshot that fed this run's ant. Same write shape as
    // WriteContractAsync — recall.json is the join point for the AB#745 memory-FC
    // attribution instrument.
    public async Task WriteRecallAsync(Ulid runId, RecallContext recall, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recall);
        var dir = RunDirectory(runId);
        Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(recall, AQueenJson.Indented);
        await File.WriteAllTextAsync(Path.Combine(dir, "recall.json"), json, Utf8NoBom, ct)
            .ConfigureAwait(false);
    }

    // ADR-0022 Phase 3: the compiler shadow's counterfactual, kept off the ledger.
    public async Task WriteCompileShadowAsync(CompileShadowRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        var dir = RunDirectory(record.RunId);
        Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(record, AQueenJson.Indented);
        await WriteAtomicAsync(Path.Combine(dir, CompileShadowRecord.FileName), json, ct)
            .ConfigureAwait(false);
    }

    public async Task AppendLedgerEntryAsync(ExecutionLedgerEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var dir = RunDirectory(entry.RunId);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "ledger.jsonl");

        ExecutionLedgerEntry toWrite;
        if (_chainSigner is null)
        {
            // Legacy/unchained (test-only): stamp the AB#560 content hash, no chain.
            toWrite = LedgerEntryHash.Stamp(entry);
        }
        else
        {
            // AB#754: chain onto the previous entry's EntryHmac (AB#888: this run's genesis for
            // step 1). The single writer per run appends sequentially, so reading the tail here
            // is race-free within a run. SignAsync fails loud when no key is configured.
            var prevHash = LastEntryHmac(await ReadLedgerEntriesRawAsync(path, ct).ConfigureAwait(false))
                ?? await _chainSigner.RunGenesisAsync(entry.RunId, ct).ConfigureAwait(false);

            // AB#849: the journal head goes into the signed payload, so a resume can require the
            // journal to still hold it. The head comes from a verified journal (or the head this
            // store wrote); an untrusted journal throws here and the entry is not written.
            if (_journalSigner is not null)
            {
                var head = await GetJournalHeadAsync(entry.RunId, Path.Combine(dir, JournalFileName), ct).ConfigureAwait(false);
                entry = head.LastSeq > 0 ? entry with { JournalSeq = head.LastSeq, JournalMac = head.LastMac } : entry;
            }

            var stamped = LedgerEntryHash.Stamp(entry);
            var hmac = await _chainSigner.SignAsync(prevHash, CanonicalChainPayload(stamped), ct)
                .ConfigureAwait(false);
            toWrite = stamped with { PrevHash = prevHash, EntryHmac = hmac };
        }

        var line = JsonSerializer.Serialize(toWrite, AQueenJson.Options) + "\n";
        await File.AppendAllTextAsync(path, line, Utf8NoBom, ct).ConfigureAwait(false);
    }

    public const string ShipLedgerFileName = "ship.jsonl";

    // ADR-0025 Ship: appends an owner Keep / Discard event to ship.jsonl, never ledger.jsonl
    // (see ShipLedgerEntry). With a signer the first entry chains onto the ledger's head and
    // each later one onto the previous entry, as AppendLedgerEntryAsync does. One writer per
    // run at a time: the ship facade holds the folder's gate around every append.
    public async Task<ShipLedgerEntry> AppendShipEventAsync(Ulid runId, string eventName, JsonElement payload, DateTimeOffset recordedAt, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(eventName);
        var dir = RunDirectory(runId);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, ShipLedgerFileName);
        var entry = new ShipLedgerEntry(Ulid.New(), runId, eventName, payload, recordedAt);

        if (_chainSigner is not null)
        {
            var previous = await ReadShipEntriesRawAsync(path, ct).ConfigureAwait(false);
            var prevHash = previous.Count > 0
                ? previous[^1].EntryHmac
                : LastEntryHmac(await ReadLedgerEntriesRawAsync(Path.Combine(dir, "ledger.jsonl"), ct).ConfigureAwait(false));
            prevHash ??= await _chainSigner.RunGenesisAsync(runId, ct).ConfigureAwait(false);
            var hmac = await _chainSigner.SignAsync(prevHash, ShipChainPayload(entry), ct).ConfigureAwait(false);
            entry = entry with { PrevHash = prevHash, EntryHmac = hmac };
        }

        var line = JsonSerializer.Serialize(entry, AQueenJson.Options) + "\n";
        await File.AppendAllTextAsync(path, line, Utf8NoBom, ct).ConfigureAwait(false);
        return entry;
    }

    // The run's ship events in append order; empty when there are none. With a signer each
    // link is verified and a break throws LedgerChainVerificationException. AB#888: the first
    // entry is anchored to the head of the run's VERIFIED ledger (its run-bound genesis when the
    // ledger is empty), so another run's ship.jsonl, with or without its ledger, never verifies
    // here. A ledger in the legacy format throws too: it cannot vouch for whose ship events these are.
    public async Task<IReadOnlyList<ShipLedgerEntry>> ReadShipEventsAsync(Ulid runId, CancellationToken ct)
    {
        var dir = RunDirectory(runId);
        var entries = await ReadShipEntriesRawAsync(Path.Combine(dir, ShipLedgerFileName), ct).ConfigureAwait(false);
        if (_chainSigner is null || entries.Count == 0)
        {
            return entries;
        }

        var ledger = await ReadLedgerEntriesRawAsync(Path.Combine(dir, "ledger.jsonl"), ct).ConfigureAwait(false);
        var expectedPrev = await VerifyRunBoundChainAsync(runId, ledger, ct).ConfigureAwait(false);
        foreach (var entry in entries)
        {
            var recomputed = entry.PrevHash is null || !entry.RunId.Equals(runId) || !string.Equals(entry.PrevHash, expectedPrev, StringComparison.Ordinal)
                ? null
                : await _chainSigner.SignAsync(entry.PrevHash, ShipChainPayload(entry), ct).ConfigureAwait(false);
            if (recomputed is null || !string.Equals(recomputed, entry.EntryHmac, StringComparison.Ordinal))
            {
                throw new LedgerChainVerificationException(
                    $"Ship ledger of run {runId.Value} does not verify at entry {entry.EntryId.Value} ({entry.Event}).");
            }

            expectedPrev = entry.EntryHmac;
        }

        return entries;
    }

    private static byte[] ShipChainPayload(ShipLedgerEntry entry)
        => JsonSerializer.SerializeToUtf8Bytes(entry with { PrevHash = null, EntryHmac = null }, AQueenJson.Options);

    private static async Task<IReadOnlyList<ShipLedgerEntry>> ReadShipEntriesRawAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        var lines = await File.ReadAllLinesAsync(path, ct).ConfigureAwait(false);
        var entries = new List<ShipLedgerEntry>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i]))
            {
                continue;
            }

            ShipLedgerEntry? entry;
            try
            {
                entry = JsonSerializer.Deserialize<ShipLedgerEntry>(lines[i], AQueenJson.Options);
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

    // AB#828: true when ReadLedgerAsync verifies signed entries (a chain signer is set).
    public bool HasLedgerSigner => _chainSigner is not null;

    // AB#754: read the full ledger for a run and VERIFY its HMAC hash-chain. A recompute
    // mismatch or a broken PrevHash link throws LedgerChainVerificationException (tamper).
    // Legacy null-chain entries are read as unchained (skipped from verification, not
    // flagged); when no signer is configured the chain cannot be verified and entries are
    // returned as-is. Tolerates a torn final line the same way the journal reader does.
    // AB#888: the chain must start at this run's genesis; a chain in the legacy (pre-AB#888,
    // run-independent) format throws with LegacyUnbound set.
    public async Task<IReadOnlyList<ExecutionLedgerEntry>> ReadLedgerAsync(Ulid runId, CancellationToken ct)
    {
        var path = Path.Combine(RunDirectory(runId), "ledger.jsonl");
        var entries = await ReadLedgerEntriesRawAsync(path, ct).ConfigureAwait(false);
        if (_chainSigner is not null)
        {
            await VerifyRunBoundChainAsync(runId, entries, ct).ConfigureAwait(false);
        }
        return entries;
    }

    // AB#888: LedgerKeyMigration only. Verifies a chain in either format, because the question
    // there is whether the key signed it, not which run it belongs to; nothing read here is
    // trusted as a run's ledger. For the same reason it tolerates unsigned lines BEFORE the first
    // signed one (a run resumed across the AB#754 upgrade): they say nothing about the key. Every
    // signed line is still verified with it, and an unsigned line after one still fails.
    internal async Task<IReadOnlyList<ExecutionLedgerEntry>> ReadLedgerForKeyCheckAsync(Ulid runId, CancellationToken ct)
    {
        if (_chainSigner is null)
        {
            throw new InvalidOperationException("A key check needs a ledger chain signer.");
        }

        var entries = await ReadLedgerEntriesRawAsync(Path.Combine(RunDirectory(runId), "ledger.jsonl"), ct).ConfigureAwait(false);
        await VerifyChainAsync(runId, entries, IsLegacyChain(entries), allowUnsignedPrefix: true, ct).ConfigureAwait(false);
        return entries;
    }

    // AB#888: true when the run's ledger is chained in the legacy format. Names a failure
    // reason only; it is never a reason to trust anything.
    public async Task<bool> HasLegacyUnboundLedgerAsync(Ulid runId, CancellationToken ct)
        => _chainSigner is not null
            && IsLegacyChain(await ReadLedgerEntriesRawAsync(Path.Combine(RunDirectory(runId), "ledger.jsonl"), ct).ConfigureAwait(false));

    // AB#888: where the chain format is decided, and the only place. Format 1 (before AB#888)
    // linked a run's first signed entry to LegacyGenesisSeed, one public value for every run;
    // format 2 links it to RunGenesisAsync(runId), a keyed value no other run shares. A chain
    // whose first signed entry links to the legacy seed is format 1, any other chain is format 2
    // and verifies only against this run's genesis. A reader that accepts format 1 has to ask
    // for it (ReadLegacyUnboundAcceptanceAsync, whose result is row-gated, and
    // ReadLedgerForKeyCheckAsync); nothing falls back to it.
    private bool IsLegacyChain(IReadOnlyList<ExecutionLedgerEntry> entries)
        => entries.FirstOrDefault(e => e.EntryHmac is not null) is { } first
            && string.Equals(first.PrevHash, _chainSigner!.LegacyGenesisSeed, StringComparison.Ordinal);

    // Verifies a format-2 chain of this run and returns its head (the anchor of the acceptance
    // decision and of ship.jsonl). Throws LedgerChainVerificationException, with LegacyUnbound
    // set for a format-1 chain.
    private async Task<string> VerifyRunBoundChainAsync(Ulid runId, IReadOnlyList<ExecutionLedgerEntry> entries, CancellationToken ct)
    {
        if (IsLegacyChain(entries))
        {
            throw new LedgerChainVerificationException(
                $"Ledger of run {runId.Value} is signed in the legacy format (before AB#888), which does not bind it to a run: "
                + "it can be read, but it is not trusted as this run's execution truth.")
            {
                LegacyUnbound = true,
            };
        }

        return await VerifyChainAsync(runId, entries, legacy: false, allowUnsignedPrefix: false, ct).ConfigureAwait(false);
    }

    // Verifies every link from the format's genesis and returns the head: the last entry's
    // EntryHmac, or the genesis when there is none (the value the writers chain onto).
    // allowUnsignedPrefix is for the key check only; every trusted read keeps it false.
    private async Task<string> VerifyChainAsync(
        Ulid runId, IReadOnlyList<ExecutionLedgerEntry> entries, bool legacy, bool allowUnsignedPrefix, CancellationToken ct)
    {
        var genesis = legacy
            ? _chainSigner!.LegacyGenesisSeed
            : await _chainSigner!.RunGenesisAsync(runId, ct).ConfigureAwait(false);
        var expectedPrev = genesis;
        var signed = entries.Any(e => e.EntryHmac is not null);
        var seenSigned = false;
        foreach (var entry in entries)
        {
            if (entry.EntryHmac is null)
            {
                if (allowUnsignedPrefix && !seenSigned && entry.PrevHash is null)
                {
                    continue;
                }

                // A ledger written before chaining (AB#754) has no signed line at all and is read
                // as unchained. AB#888: in a signed ledger every line is signed, so an unsigned one,
                // before or after the signed entries, was put there and fails the ledger; so does
                // one that carries a PrevHash, which could restart the chain on another genesis.
                if (signed || entry.PrevHash is not null)
                {
                    throw new LedgerChainVerificationException(
                        $"Ledger entry at step {entry.StepNumber} (entry {entry.EntryId.Value}) is unsigned in a signed ledger.");
                }

                continue;
            }

            if (!string.Equals(entry.PrevHash, expectedPrev, StringComparison.Ordinal))
            {
                throw new LedgerChainVerificationException(
                    $"Ledger chain broken at step {entry.StepNumber} (entry {entry.EntryId.Value}): "
                    + "PrevHash does not link to the predecessor's EntryHmac.");
            }

            var recomputed = await _chainSigner.SignAsync(expectedPrev, CanonicalChainPayload(entry), ct)
                .ConfigureAwait(false);
            if (!string.Equals(recomputed, entry.EntryHmac, StringComparison.Ordinal))
            {
                throw new LedgerChainVerificationException(
                    $"Ledger entry tampered at step {entry.StepNumber} (entry {entry.EntryId.Value}): "
                    + "recomputed EntryHmac does not match the recorded value.");
            }

            expectedPrev = entry.EntryHmac;
            seenSigned = true;
        }

        return LastEntryHmac(entries) ?? genesis;
    }

    // The HMAC/verification payload is the canonical serialization of the entry with
    // the two chain fields excluded (ContentHash is retained, binding it into the mac).
    private static byte[] CanonicalChainPayload(ExecutionLedgerEntry entry)
        => JsonSerializer.SerializeToUtf8Bytes(
            entry with { PrevHash = null, EntryHmac = null }, AQueenJson.Options);

    // AB#888: the ledger head is the last SIGNED entry's hmac. An unsigned line (which anyone can
    // write) never moves the anchor the next entry, the acceptance seal or ship.jsonl chain onto.
    private static string? LastEntryHmac(IReadOnlyList<ExecutionLedgerEntry> entries)
        => entries.LastOrDefault(e => e.EntryHmac is not null)?.EntryHmac;

    private static async Task<IReadOnlyList<ExecutionLedgerEntry>> ReadLedgerEntriesRawAsync(
        string path, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        var lines = await File.ReadAllLinesAsync(path, ct).ConfigureAwait(false);
        var entries = new List<ExecutionLedgerEntry>();
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            ExecutionLedgerEntry? entry;
            try
            {
                entry = JsonSerializer.Deserialize<ExecutionLedgerEntry>(line, AQueenJson.Options);
            }
            catch (JsonException) when (IsLastContentLine(lines, i))
            {
                // Torn final line from a mid-append kill: skip it (same rule as journal).
                break;
            }

            if (entry is not null)
            {
                entries.Add(entry);
            }
        }
        return entries;
    }

    // AB#849: true when journal reads verify the signed hash chain (a journal signer is set).
    public bool HasJournalSigner => _journalSigner is not null;

    // AB#849: a step-0 capture of the run-start state (the test-suite baseline, the file baseline)
    // is taken only before the run's first step. Once the verified ledger records a step, a
    // journal without that capture was cut after the run started, and capturing again would
    // baseline the run against the tree it edited. Throws JournalVerificationException then.
    // Run code that cuts the ledger consistently as well is out of reach here (ADR-0024 P3).
    // The signal is the signed run.started marker (written before any step-1 activity, so before
    // any code the run edited can execute), or any execution step on the ledger.
    public async Task ThrowIfRunStartedAsync(Ulid runId, string captureKind, CancellationToken ct)
    {
        var ledger = await ReadLedgerAsync(runId, ct).ConfigureAwait(false);
        if (ledger.Any(IsRunStartedMarker) || ControlPlaneLedger.ExecutionSteps(ledger).Count > 0)
        {
            throw new JournalVerificationException(
                $"The journal of run {runId.Value} failed verification and is not replayed: it has no run-start '{captureKind}' "
                + "entry, but the ledger records that the run started. The run-start state is never captured again.");
        }
    }

    // AB#849: the signed ledger marker that the run's step-0 captures are journaled and step 1 may
    // begin. Idempotent: written once per run (a resume finds it). Only with a journal signer.
    public async Task MarkRunStartedAsync(ExecutionContract contract, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(contract);
        if (_journalSigner is null)
        {
            return;
        }

        var ledger = await ReadLedgerAsync(contract.RunId, ct).ConfigureAwait(false);
        if (ledger.Any(IsRunStartedMarker))
        {
            return;
        }

        var payload = JsonSerializer.SerializeToElement(new Dictionary<string, string>(StringComparer.Ordinal) { ["event"] = ControlPlaneLedger.RunStarted });
        var now = DateTimeOffset.UtcNow;
        await AppendLedgerEntryAsync(
            new ExecutionLedgerEntry(
                EntryId: Ulid.New(),
                RunId: contract.RunId,
                TaskId: contract.TaskId,
                ContractId: contract.ContractId,
                StepNumber: ControlPlaneLedger.StepNumber,
                ActorId: ControlPlaneLedger.RunActorId,
                ObservedState: new Observation(ControlPlaneLedger.RunStarted, payload),
                Interpretation: new Interpretation("run started", []),
                ChosenAction: new AgentAction(ActionKind.AskOwner, payload),
                RejectedActions: [],
                ExpectedResult: new Expectation(ControlPlaneLedger.RunStarted, payload),
                ActualResult: new ActionResult(ActionResultStatus.Ok, payload, null, 0),
                VerificationResult: new Verification(VerificationStatus.Pass, "run started", []),
                Confidence: 1m,
                Usage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0.000000")),
                StartedAt: now,
                FinishedAt: now),
            ct).ConfigureAwait(false);
    }

    // ADR-0025 D1 (AB#875): appends the proof of a feature run as one control-plane event
    // (ControlPlaneLedger.FeatureProof). Called from inside the journaled proof activity, so a
    // resume replays the journal instead of calling it; a proof already on the verified ledger
    // under the same (journal kind, step) is not appended again (a kill between this append and
    // the journal line). Returns false then.
    public async Task<bool> AppendFeatureProofAsync(ExecutionContract contract, FeatureProofRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(record);
        ArgumentException.ThrowIfNullOrEmpty(record.JournalKind);
        var ledger = await ReadLedgerAsync(contract.RunId, ct).ConfigureAwait(false);
        if (FeatureProofsOf(ledger).Any(p => p.Step == record.Step && string.Equals(p.JournalKind, record.JournalKind, StringComparison.Ordinal)))
        {
            return false;
        }

        var payload = JsonSerializer.SerializeToElement(record, AQueenJson.Options);
        var now = DateTimeOffset.UtcNow;
        await AppendLedgerEntryAsync(
            new ExecutionLedgerEntry(
                EntryId: Ulid.New(),
                RunId: contract.RunId,
                TaskId: contract.TaskId,
                ContractId: contract.ContractId,
                StepNumber: ControlPlaneLedger.StepNumber,
                ActorId: ControlPlaneLedger.RunActorId,
                ObservedState: new Observation(ControlPlaneLedger.FeatureProof, payload),
                Interpretation: new Interpretation(record.AllProven ? "feature proven" : "feature not proven", []),
                ChosenAction: new AgentAction(ActionKind.RunTests, payload),
                RejectedActions: [],
                ExpectedResult: new Expectation(ControlPlaneLedger.FeatureProof, payload),
                ActualResult: new ActionResult(ActionResultStatus.Ok, payload, null, 0),
                VerificationResult: new Verification(record.AllProven ? VerificationStatus.Pass : VerificationStatus.Fail, "feature proof", []),
                Confidence: 1m,
                Usage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0.000000")),
                StartedAt: now,
                FinishedAt: now),
            ct).ConfigureAwait(false);
        return true;
    }

    // AB#875: the run's latest feature proof, read only from the verified ledger (a ledger that
    // does not verify throws LedgerChainVerificationException); null when it has none.
    public async Task<FeatureProofRecord?> ReadFeatureProofAsync(Ulid runId, CancellationToken ct)
        => FeatureProofsOf(await ReadLedgerAsync(runId, ct).ConfigureAwait(false)).LastOrDefault();

    private static IEnumerable<FeatureProofRecord> FeatureProofsOf(IEnumerable<ExecutionLedgerEntry> ledger)
        => ledger
            .Where(e => ControlPlaneLedger.IsControlPlane(e)
                && string.Equals(e.ActorId, ControlPlaneLedger.RunActorId, StringComparison.Ordinal)
                && string.Equals(e.ObservedState?.SchemaRef, ControlPlaneLedger.FeatureProof, StringComparison.Ordinal))
            .Select(e => e.ObservedState.Payload.Deserialize<FeatureProofRecord>(AQueenJson.Options))
            .OfType<FeatureProofRecord>();

    private static bool IsRunStartedMarker(ExecutionLedgerEntry entry)
        => entry.EntryHmac is not null
            && string.Equals(entry.ActorId, ControlPlaneLedger.RunActorId, StringComparison.Ordinal)
            && string.Equals(entry.ObservedState?.SchemaRef, ControlPlaneLedger.RunStarted, StringComparison.Ordinal);

    // The key of an activity that is unique per step: its step number.
    public static string StepKey(int stepNumber) => stepNumber.ToString(CultureInfo.InvariantCulture);

    // Append-only activity journal (replay cursor) — distinct from ledger.jsonl.
    // Written AFTER an activity's side-effect completes; a present entry means
    // the side-effect already landed and must be replayed, not re-executed.
    // Keyed by the entry's step: (kind, step) is unique in a run's journal.
    public Task AppendActivityAsync(ActivityJournalEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return AppendActivityAsync(entry, StepKey(entry.StepNumber), ct);
    }

    // AB#849: an activity journaled more than once per step names its own key, unique per kind
    // (the run-start capture keys by capture point). With a journal signer the line is chained
    // onto the verified journal: seq = last seq + 1, prevMac = the last line's mac (genesis for
    // the first), mac over (runId, seq, prevMac, kind, key, payload). An untrusted journal is
    // never extended, and a (kind, key) already journaled is refused. A torn final write is cut
    // off before the append so it never ends up mid-file. The single writer per run appends
    // sequentially, as for the ledger, so reading the tail here is race-free within a run.
    public async Task AppendActivityAsync(ActivityJournalEntry entry, string key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentException.ThrowIfNullOrEmpty(entry.Kind);
        ArgumentNullException.ThrowIfNull(entry.ResultJson);
        var dir = RunDirectory(entry.RunId);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, JournalFileName);

        if (_journalSigner is null)
        {
            var legacy = JsonSerializer.Serialize(entry, AQueenJson.Options) + "\n";
            await File.AppendAllTextAsync(path, legacy, Utf8NoBom, ct).ConfigureAwait(false);
            return;
        }

        // The head this store last wrote is reused while the file is exactly as long as it left
        // it; anything else (another writer, a cut, an append by run code) re-verifies the whole
        // journal first. Reads always verify the whole journal.
        var head = await GetJournalHeadAsync(entry.RunId, path, ct).ConfigureAwait(false);
        _journalHeads.TryRemove(entry.RunId, out _);

        if (head.Keys.Contains((entry.Kind, key)))
        {
            _journalHeads[entry.RunId] = head;
            throw new InvalidOperationException(
                $"Run {entry.RunId.Value} already journaled kind '{entry.Kind}' with key '{key}'; an activity is journaled once.");
        }

        var seq = head.LastSeq + 1;
        var prevMac = head.LastMac ?? _journalSigner.GenesisMac;
        var mac = await _journalSigner
            .SignAsync(entry.RunId, seq, prevMac, entry.Kind, key, JournalPayload(entry.StepNumber, entry.RecordedAt, entry.ResultJson), ct)
            .ConfigureAwait(false);
        var line = new SignedJournalLine(entry.RunId, entry.StepNumber, entry.Kind, entry.ResultJson, entry.RecordedAt, seq, key, prevMac, mac);
        var bytes = Utf8NoBom.GetBytes((head.NeedsNewline ? "\n" : string.Empty) + JsonSerializer.Serialize(line, AQueenJson.Options) + "\n");

        var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, bufferSize: 4096, useAsync: true);
        await using (stream.ConfigureAwait(false))
        {
            if (stream.Length > head.Length)
            {
                stream.SetLength(head.Length);
            }

            stream.Seek(0, SeekOrigin.End);
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        // Only a completed write moves the head; a failed one leaves none, so the next append
        // re-verifies.
        head.Keys.Add((entry.Kind, key));
        CacheJournalHead(entry.RunId, new JournalHead(seq, mac, head.Keys, head.Length + bytes.Length, NeedsNewline: false));
    }

    private sealed record JournalHead(long LastSeq, string? LastMac, HashSet<(string Kind, string Key)> Keys, long Length, bool NeedsNewline);

    // The head this store last wrote while the file is exactly as long as it left it; otherwise
    // the head of the fully verified journal (ledger anchor included).
    private async Task<JournalHead> GetJournalHeadAsync(Ulid runId, string path, CancellationToken ct)
    {
        if (_journalHeads.TryGetValue(runId, out var cached) && cached.Length == FileLength(path))
        {
            return cached;
        }

        var journal = await ReadSignedJournalAsync(runId, path, ct).ConfigureAwait(false);
        var head = new JournalHead(journal.LastSeq, journal.LastMac, journal.Keys, journal.TrustedLength, journal.NeedsNewline);
        CacheJournalHead(runId, head);
        return head;
    }

    private void CacheJournalHead(Ulid runId, JournalHead head)
    {
        if (_journalHeads.Count >= MaxCachedJournalHeads)
        {
            _journalHeads.Clear();
        }

        _journalHeads[runId] = head;
    }

    private static long FileLength(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? info.Length : 0;
    }

    // The on-disk line of a signed journal: the ActivityJournalEntry fields (so the line reads
    // as one) plus the chain fields. A line written before AB#849 has no Seq, Key, PrevMac or Mac.
    private sealed record SignedJournalLine(
        Ulid RunId,
        int StepNumber,
        string Kind,
        string ResultJson,
        DateTimeOffset RecordedAt,
        long Seq,
        string Key,
        string PrevMac,
        string Mac);

    // TrustedLength: the bytes of the file the verified entries end at (a torn final write
    // after it is not). NeedsNewline: the last verified line has no terminating newline.
    private sealed record SignedJournalRead(
        IReadOnlyList<ActivityJournalEntry> Entries,
        HashSet<(string Kind, string Key)> Keys,
        long LastSeq,
        string? LastMac,
        long TrustedLength,
        bool NeedsNewline);

    // The signed payload: everything on the line the frame does not already carry.
    private static byte[] JournalPayload(int stepNumber, DateTimeOffset recordedAt, string resultJson)
        => Utf8NoBom.GetBytes(string.Create(
            CultureInfo.InvariantCulture, $"{stepNumber}\n{recordedAt:O}\n{resultJson}"));

    // AB#849: reads and verifies a signed journal, failing closed. Every line must be a signed
    // line of THIS run (the mac is recomputed with the directory's run id, so a line copied from
    // another run fails even with its runId field edited), seq must run 1, 2, 3, ... with no gap,
    // prevMac must be the previous line's mac (genesis first), the mac must verify, and no
    // (kind, key) may repeat. An unsigned line (a journal written before AB#849) is untrusted:
    // optional verification would let a forged line simply omit its mac.
    //
    // Torn writes: a crash mid-append leaves a final segment with no terminating newline (the
    // newline is the last byte written). That segment, and only that one, is dropped when it is
    // not JSON. Dropping it removes an entry, it cannot forge one, and the dropped activity
    // re-executes live on resume. The only entries whose live re-execution reads a different
    // tree than the original are the step-0 run-start captures, and those are the final line
    // only before the Ant's first action, when the tree is still the start tree. A newline-
    // terminated line that is not JSON, or an unterminated one that is JSON but does not
    // verify, was not torn by a crash and fails the journal.
    private async Task<SignedJournalRead> ReadSignedJournalAsync(Ulid runId, string path, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return new SignedJournalRead([], [], 0, null, 0, false);
        }

        var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        var entries = new List<ActivityJournalEntry>();
        var keys = new HashSet<(string Kind, string Key)>();
        var prevMac = _journalSigner!.GenesisMac;
        var seq = 0L;
        long trustedLength = bytes.Length;
        var needsNewline = false;
        var lineNumber = 0;
        var macs = new List<string>();

        for (var start = 0; start < bytes.Length;)
        {
            var newline = Array.IndexOf(bytes, (byte)'\n', start);
            var terminated = newline >= 0;
            var end = terminated ? newline : bytes.Length;
            var next = terminated ? newline + 1 : bytes.Length;
            var segment = new ReadOnlyMemory<byte>(bytes, start, end - start);
            lineNumber++;
            if (IsBlank(segment.Span))
            {
                start = next;
                continue;
            }

            SignedJournalLine line;
            try
            {
                line = JsonSerializer.Deserialize<SignedJournalLine>(segment.Span, AQueenJson.Options);
            }
            catch (JsonException) when (!terminated)
            {
                trustedLength = start;
                break;
            }
            catch (JsonException ex)
            {
                throw Untrusted(runId, $"line {lineNumber} is not a journal line", ex);
            }

            if (line is null || line.Seq <= 0 || string.IsNullOrEmpty(line.Mac) || string.IsNullOrEmpty(line.PrevMac)
                || string.IsNullOrEmpty(line.Key) || string.IsNullOrEmpty(line.Kind) || line.ResultJson is null)
            {
                throw Untrusted(runId, $"line {lineNumber} is unsigned (a journal written before signing, or a forged line)");
            }

            if (!line.RunId.Equals(runId))
            {
                throw Untrusted(runId, $"line {lineNumber} belongs to run {line.RunId.Value}");
            }

            if (line.Seq != seq + 1)
            {
                throw Untrusted(runId, $"line {lineNumber} has seq {line.Seq} where {seq + 1} was expected (a gap or a reorder)");
            }

            if (!string.Equals(line.PrevMac, prevMac, StringComparison.Ordinal))
            {
                throw Untrusted(runId, $"line {lineNumber} (seq {line.Seq}) does not chain onto the line before it");
            }

            var verified = await _journalSigner
                .VerifyAsync(runId, line.Seq, line.PrevMac, line.Kind, line.Key, JournalPayload(line.StepNumber, line.RecordedAt, line.ResultJson), line.Mac, ct)
                .ConfigureAwait(false);
            if (!verified)
            {
                throw Untrusted(runId, $"line {lineNumber} (seq {line.Seq}) does not match its mac");
            }

            if (!keys.Add((line.Kind, line.Key)))
            {
                throw Untrusted(runId, $"line {lineNumber} (seq {line.Seq}) journals kind '{line.Kind}' with key '{line.Key}' a second time");
            }

            entries.Add(new ActivityJournalEntry(line.RunId, line.StepNumber, line.Kind, line.ResultJson, line.RecordedAt));
            seq = line.Seq;
            prevMac = line.Mac;
            macs.Add(line.Mac);
            needsNewline = !terminated;
            start = next;
        }

        await VerifyLedgerAnchorAsync(runId, macs, ct).ConfigureAwait(false);

        return new SignedJournalRead(entries, keys, seq, seq == 0 ? null : prevMac, trustedLength, needsNewline);
    }

    // AB#849: every signed ledger entry records the journal head when it was written. The journal
    // must still hold the latest recorded head, line for line (same seq, same mac): lines after it
    // are fine (the journal runs ahead of the ledger between appends), a journal cut back below it
    // (which resets the replayed clock, model and step meters) is untrusted. The ledger's own
    // HMAC chain keeps its entries in order, so an older anchor cannot be replayed as the latest.
    // Only signed entries count; an unsigned one cannot vouch for anything.
    private async Task VerifyLedgerAnchorAsync(Ulid runId, List<string> macs, CancellationToken ct)
    {
        IReadOnlyList<ExecutionLedgerEntry> ledger;
        try
        {
            ledger = await ReadLedgerAsync(runId, ct).ConfigureAwait(false);
        }
        catch (LedgerChainVerificationException ex)
        {
            throw Untrusted(
                runId,
                ex.LegacyUnbound
                    ? "the ledger it is anchored to is in the legacy format (before AB#888), which is not bound to this run"
                    : "the ledger it is anchored to failed verification",
                ex);
        }

        var anchor = ledger.LastOrDefault(e => e.EntryHmac is not null && e.JournalSeq is not null);
        if (anchor is null)
        {
            return;
        }

        var anchorSeq = anchor.JournalSeq.Value;
        if (anchorSeq < 1 || anchorSeq > macs.Count
            || !string.Equals(macs[(int)(anchorSeq - 1)], anchor.JournalMac, StringComparison.Ordinal))
        {
            throw Untrusted(runId, string.Create(
                CultureInfo.InvariantCulture,
                $"the ledger (step {anchor.StepNumber}) records journal seq {anchorSeq}, which the journal ({macs.Count} lines) does not hold: it was cut back"));
        }
    }

    private static bool IsBlank(ReadOnlySpan<byte> segment)
    {
        foreach (var b in segment)
        {
            if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r'))
            {
                return false;
            }
        }
        return true;
    }

    private static JournalVerificationException Untrusted(Ulid runId, string detail, Exception? inner = null)
    {
        var message = $"The journal of run {runId.Value} failed verification and is not replayed: {detail}.";
        return inner is null ? new JournalVerificationException(message) : new JournalVerificationException(message, inner);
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
    // AB#849: with a journal signer every entry returned has verified, and a journal that does
    // not verify throws JournalVerificationException; nothing of it is returned.
    public async Task<IReadOnlyList<ActivityJournalEntry>> ReadJournalAsync(Ulid runId, CancellationToken ct)
    {
        var path = Path.Combine(RunDirectory(runId), JournalFileName);
        if (_journalSigner is not null)
        {
            return (await ReadSignedJournalAsync(runId, path, ct).ConfigureAwait(false)).Entries;
        }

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
        => File.Exists(Path.Combine(RunDirectory(runId), JournalFileName));

    // True when outcome.json exists. WriteOutcomeAsync only writes it at run END,
    // so its absence means the run is unfinished — the load-bearing signal the
    // resumption scan uses to distinguish a mid-flight run from a completed one.
    public bool HasOutcome(Ulid runId)
        => File.Exists(Path.Combine(RunDirectory(runId), "outcome.json"));

    // AB#770: the recorded outcome and sealed contract a memory claim is reconciled
    // against. Throws on a missing, unreadable or null document; callers fail closed.
    public async Task<Outcome> ReadOutcomeAsync(Ulid runId, CancellationToken ct)
    {
        var json = await File.ReadAllTextAsync(Path.Combine(RunDirectory(runId), "outcome.json"), ct)
            .ConfigureAwait(false);
        return JsonSerializer.Deserialize<Outcome>(json, AQueenJson.Options)
            ?? throw new InvalidDataException($"outcome.json for run {runId.Value} deserialized to null.");
    }

    public async Task<ExecutionContract> ReadContractAsync(Ulid runId, CancellationToken ct)
    {
        var json = await File.ReadAllTextAsync(Path.Combine(RunDirectory(runId), "contract.json"), ct)
            .ConfigureAwait(false);
        return JsonSerializer.Deserialize<ExecutionContract>(json, AQueenJson.Options)
            ?? throw new InvalidDataException($"contract.json for run {runId.Value} deserialized to null.");
    }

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
        _journalHeads.TryRemove(outcome.RunId, out _);
        var dir = RunDirectory(outcome.RunId);
        Directory.CreateDirectory(dir);

        // Atomic: the dispatcher rewrites an existing outcome.json to record a failed
        // post-verdict memory write, and a torn rewrite must never destroy the canon.
        // AB#832: signed over the exact bytes written, before anything is written, so a
        // missing key fails loud without leaving an unsigned outcome. The .sig lands after
        // outcome.json: a kill between the two swaps leaves an outcome that does not verify.
        var json = Utf8NoBom.GetBytes(JsonSerializer.Serialize(outcome, AQueenJson.Indented));
        var signature = _outcomeSigner is null
            ? null
            : await _outcomeSigner.SignAsync(outcome.RunId, json, ct).ConfigureAwait(false);
        await WriteAtomicAsync(Path.Combine(dir, "outcome.json"), json, ct).ConfigureAwait(false);
        if (signature is not null)
        {
            await WriteAtomicAsync(Path.Combine(dir, OutcomeSignatureFileName), signature, ct).ConfigureAwait(false);
        }

        var markdown = RenderMarkdown(outcome);
        await WriteAtomicAsync(Path.Combine(dir, "outcome.md"), markdown, ct).ConfigureAwait(false);
    }

    // AB#753: contract freeze by content-hash. Reads the persisted, frozen contract.json,
    // recomputes its canonical content-address (reusing AcceptanceRefs so the hash is
    // stable/reproducible), and fails closed (ContractFreezeException) when it no longer
    // matches the contract_ref the acceptance decision will be issued against. This is
    // the criteria-fixed-before-execution guarantee: the Critic never judges a rewritten
    // frozen contract as if it were the sealed one.
    public async Task VerifyContractFreezeAsync(Ulid runId, string expectedContractRef, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(expectedContractRef);
        var path = Path.Combine(RunDirectory(runId), "contract.json");
        if (!File.Exists(path))
        {
            throw new ContractFreezeException(
                $"Frozen contract.json is missing for run {runId.Value}; cannot verify the contract freeze.");
        }

        var json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        var frozen = JsonSerializer.Deserialize<ExecutionContract>(json, AQueenJson.Options)
            ?? throw new ContractFreezeException(
                $"Frozen contract.json for run {runId.Value} did not deserialize.");

        var actualRef = AcceptanceRefs.ContractRef(frozen);
        if (!string.Equals(actualRef, expectedContractRef, StringComparison.Ordinal))
        {
            throw new ContractFreezeException(
                $"Frozen contract for run {runId.Value} was altered: contract.json hashes to '{actualRef}' "
                + $"but the acceptance decision is bound to '{expectedContractRef}'. Refusing to judge a "
                + "different contract than the one sealed before execution.");
        }
    }

    // AB#751/754: the born-verified AcceptanceDecision — a verification record under the
    // run tree. runId is explicit (the decision carries no RunId field). When a chain
    // signer is configured, the decision is emitted as a chained verification record:
    // ledgerEventRef = HMAC(key, ledgerHeadHmac || canonicalJson(decision without
    // ledgerEventRef)), anchoring the acceptance to the ledger's tamper-evident head.
    // Legacy (no signer): ledgerEventRef stays null.
    public async Task<AcceptanceDecision> WriteAcceptanceAsync(AcceptanceDecision decision, Ulid runId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(decision);
        var dir = RunDirectory(runId);
        Directory.CreateDirectory(dir);

        var sealed_ = decision;
        if (_chainSigner is not null)
        {
            // AB#888: the head of this run's chain, or this run's genesis when it has none, so the
            // seal verifies in this run only.
            var ledgerHead = LastEntryHmac(await ReadLedgerEntriesRawAsync(Path.Combine(dir, "ledger.jsonl"), ct)
                .ConfigureAwait(false)) ?? await _chainSigner.RunGenesisAsync(runId, ct).ConfigureAwait(false);
            var eventRef = await _chainSigner.SignAsync(ledgerHead, AcceptancePayload(decision), ct).ConfigureAwait(false);
            sealed_ = decision with { LedgerEventRef = eventRef };
        }

        var json = JsonSerializer.Serialize(sealed_, AQueenJson.Indented);
        await WriteAtomicAsync(Path.Combine(dir, "acceptance.json"), json, ct)
            .ConfigureAwait(false);
        return sealed_;
    }

    public const string AcceptanceAuditFileName = "acceptance-audit.json";

    // ADR-0023 D5: the post-hoc Light-lane audit, beside the sealed acceptance.json and never
    // replacing it. A record that already exists is never overwritten unless the caller has
    // found it unverifiable (planted). With a chain signer, ledgerEventRef = HMAC(key,
    // auditedDecision.ledgerEventRef || canonicalJson(record without ledgerEventRef)).
    public async Task<AcceptanceAuditRecord> WriteAcceptanceAuditAsync(
        Ulid runId, AcceptanceAuditRecord record, CancellationToken ct, bool replaceUnverified = false)
    {
        ArgumentNullException.ThrowIfNull(record);
        var dir = RunDirectory(runId);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, AcceptanceAuditFileName);
        if (File.Exists(path) && !replaceUnverified)
        {
            throw new IOException($"Run {runId.Value} already has an acceptance audit record; it is never overwritten.");
        }

        var sealed_ = record;
        if (_chainSigner is not null)
        {
            var previous = record.AuditsLedgerEventRef
                ?? LastEntryHmac(await ReadLedgerEntriesRawAsync(Path.Combine(dir, "ledger.jsonl"), ct).ConfigureAwait(false))
                ?? await _chainSigner.RunGenesisAsync(runId, ct).ConfigureAwait(false);
            sealed_ = record with { LedgerEventRef = await _chainSigner.SignAsync(previous, AuditPayload(record), ct).ConfigureAwait(false) };
        }

        await WriteAtomicAsync(path, JsonSerializer.Serialize(sealed_, AQueenJson.Indented), ct).ConfigureAwait(false);
        return sealed_;
    }

    public bool HasAcceptanceAudit(Ulid runId) => File.Exists(Path.Combine(RunDirectory(runId), AcceptanceAuditFileName));

    // Exists is true whenever the file is there; Record is null when it does not parse as a
    // record (planted or torn), which callers treat as unverifiable.
    public async Task<(bool Exists, AcceptanceAuditRecord? Record)> ReadAcceptanceAuditAsync(Ulid runId, CancellationToken ct)
    {
        var path = Path.Combine(RunDirectory(runId), AcceptanceAuditFileName);
        if (!File.Exists(path))
        {
            return (false, null);
        }

        try
        {
            var json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            return (true, JsonSerializer.Deserialize<AcceptanceAuditRecord>(json, AQueenJson.Options));
        }
        catch (JsonException)
        {
            return (true, null);
        }
    }

    // ADR-0023 D5: an audit record is honoured only when it is chained to the sealed decision
    // it claims to audit. Without a signer, or for an unsigned decision, nothing verifies.
    // AB#888: the record is bound to a run through that decision, so callers pass only a
    // decision of this run that verified (ReadVerifiedAcceptanceAsync) or that this host sealed.
    public async Task<bool> VerifyAcceptanceAuditAsync(AcceptanceDecision sealedDecision, AcceptanceAuditRecord? record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sealedDecision);
        if (_chainSigner is null
            || record?.LedgerEventRef is not { } recorded
            || sealedDecision.LedgerEventRef is not { } anchor
            || !string.Equals(record.AuditsLedgerEventRef, anchor, StringComparison.Ordinal)
            || !string.Equals(record.AuditsDecisionId, sealedDecision.DecisionId, StringComparison.Ordinal))
        {
            return false;
        }

        var expected = await _chainSigner.SignAsync(anchor, AuditPayload(record), ct).ConfigureAwait(false);
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(recorded));
    }

    // ADR-0023 D5: the sealed acceptance.json of a run, verified against its chain seal
    // (HMAC over the ledger head). Null when absent, unparseable, unsigned or not verifying:
    // a decision that does not verify is never used to derive an audit. AB#888: the head is
    // that of this run's verified, run-bound ledger (its genesis when the ledger is empty), so
    // another run's acceptance.json, with or without its ledger.jsonl, is null here. So is a
    // decision in the legacy format; ReadLegacyUnboundAcceptanceAsync reads that one.
    public async Task<AcceptanceDecision?> ReadVerifiedAcceptanceAsync(Ulid runId, CancellationToken ct)
    {
        var decision = await ReadSealedAcceptanceAsync(runId, ct).ConfigureAwait(false);
        if (decision is null)
        {
            return null;
        }

        var ledger = await ReadLedgerEntriesRawAsync(Path.Combine(RunDirectory(runId), "ledger.jsonl"), ct).ConfigureAwait(false);
        string head;
        try
        {
            head = await VerifyRunBoundChainAsync(runId, ledger, ct).ConfigureAwait(false);
        }
        catch (LedgerChainVerificationException)
        {
            return null;
        }

        return await SealVerifiesAsync(head, decision, ct).ConfigureAwait(false) ? decision : null;
    }

    // AB#888: the sealed acceptance.json of a run signed before AB#888, verified against a
    // ledger in the legacy format (or none). A legacy chain does not bind the decision to this
    // run, so the result is never this run's verdict: ServedAcceptance serves the run row's
    // verdict for it (or review without a row, or for an unaudited lane skip), never the file's.
    // Null unless legacyGate allows the run (its row was created before the host-recorded
    // run-bound cutover): a run created since never takes the legacy path, and a legacy chain in
    // it was put there.
    public async Task<AcceptanceDecision?> ReadLegacyUnboundAcceptanceAsync(Ulid runId, ILegacyLedgerGate legacyGate, CancellationToken ct)
    {
        var decision = await ReadSealedAcceptanceAsync(runId, ct).ConfigureAwait(false);
        if (decision is null)
        {
            return null;
        }

        var ledger = await ReadLedgerEntriesRawAsync(Path.Combine(RunDirectory(runId), "ledger.jsonl"), ct).ConfigureAwait(false);
        if (ledger.Any(e => e.EntryHmac is not null) && !IsLegacyChain(ledger))
        {
            return null;
        }

        string head;
        try
        {
            head = await VerifyChainAsync(runId, ledger, legacy: true, allowUnsignedPrefix: false, ct).ConfigureAwait(false);
        }
        catch (LedgerChainVerificationException)
        {
            return null;
        }

        return await SealVerifiesAsync(head, decision, ct).ConfigureAwait(false) && legacyGate?.AllowsLegacy(runId) == true
            ? decision
            : null;
    }

    // acceptance.json with a seal, or null when there is no signer, no file, no seal or no parse.
    private async Task<AcceptanceDecision?> ReadSealedAcceptanceAsync(Ulid runId, CancellationToken ct)
    {
        var path = Path.Combine(RunDirectory(runId), "acceptance.json");
        if (_chainSigner is null || !File.Exists(path))
        {
            return null;
        }

        AcceptanceDecision? decision;
        try
        {
            decision = JsonSerializer.Deserialize<AcceptanceDecision>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), AQueenJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }

        return decision?.LedgerEventRef is null ? null : decision;
    }

    private async Task<bool> SealVerifiesAsync(string ledgerHead, AcceptanceDecision decision, CancellationToken ct)
    {
        var expected = await _chainSigner!.SignAsync(ledgerHead, AcceptancePayload(decision), ct).ConfigureAwait(false);
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(decision.LedgerEventRef!));
    }

    private static byte[] AcceptancePayload(AcceptanceDecision decision)
        => JsonSerializer.SerializeToUtf8Bytes(decision with { LedgerEventRef = null }, AQueenJson.Options);

    public async Task<DiffSnapshot> ReadDiffSnapshotAsync(Ulid runId, CancellationToken ct)
    {
        var json = await File.ReadAllTextAsync(Path.Combine(RunDirectory(runId), "diff.json"), ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<DiffSnapshot>(json, AQueenJson.Options)
            ?? throw new InvalidDataException($"diff.json for run {runId.Value} deserialized to null.");
    }

    // Every run directory under the runs root whose name is a run id.
    public IReadOnlyList<Ulid> RunIds()
    {
        if (!Directory.Exists(_runsRoot))
        {
            return [];
        }

        var ids = new List<Ulid>();
        foreach (var dir in Directory.EnumerateDirectories(_runsRoot))
        {
            if (Ulid.TryParse(Path.GetFileName(dir), out var runId))
            {
                ids.Add(runId);
            }
        }
        return ids;
    }

    private static byte[] AuditPayload(AcceptanceAuditRecord record)
        => JsonSerializer.SerializeToUtf8Bytes(record with { LedgerEventRef = null }, AQueenJson.Options);

    public async Task WriteDiffSnapshotAsync(DiffSnapshot snapshot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var dir = RunDirectory(snapshot.RunId);
        Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(snapshot, AQueenJson.Indented);
        await WriteAtomicAsync(Path.Combine(dir, "diff.json"), json, ct)
            .ConfigureAwait(false);
    }

    // AB#812: the run's current pipeline stage. Rewritten on every stage entry while
    // the run is live and read concurrently by the HTTP layer, so it goes through the
    // same .tmp-then-swap as the AB#813 artifacts (see SwapIntoPlace). A swap that
    // throws removes the stray .tmp and the exception reaches the caller
    // (RunPhaseRecorder), which retries terminal phases briefly and otherwise logs.
    public void WriteProgress(RunProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentException.ThrowIfNullOrEmpty(progress.RunId);
        var dir = Path.Combine(_runsRoot, progress.RunId);
        Directory.CreateDirectory(dir);
        WriteAtomic(Path.Combine(dir, "progress.json"), JsonSerializer.Serialize(progress, AQueenJson.Options));
    }

    // AB#813: contract.json / acceptance.json / diff.json are read by the run API while
    // the run is live. These artifacts are execution truth: a failed write or swap
    // removes the stray .tmp and rethrows — never best-effort.
    private static Task WriteAtomicAsync(string path, string contents, CancellationToken ct)
        => WriteAtomicAsync(path, Utf8NoBom.GetBytes(contents), ct);

    private static async Task WriteAtomicAsync(string path, byte[] contents, CancellationToken ct)
    {
        var tmp = path + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(tmp, contents, ct).ConfigureAwait(false);
            SwapIntoPlace(tmp, path);
        }
        catch
        {
            DeleteBestEffort(tmp);
            throw;
        }
    }

    // Synchronous twin of WriteAtomicAsync for WriteProgress (AB#812): same swap,
    // same .tmp cleanup, rethrown for the caller to decide.
    private static void WriteAtomic(string path, string contents)
    {
        var tmp = path + ".tmp";
        try
        {
            File.WriteAllText(tmp, contents, Utf8NoBom);
            SwapIntoPlace(tmp, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DeleteBestEffort(tmp);
            throw;
        }
    }

    // Writing a live-read document in place (truncate, then chunked writes) lets a
    // concurrent reader parse a torn document, so it is written to a .tmp sibling and
    // swapped in whole. An existing file is swapped with File.Replace, not
    // File.Move(overwrite): on Windows, Move fails while any reader holds the file open,
    // whereas Replace succeeds against a reader that opened with FileShare.Delete (as
    // TryReadProgress and RunArtifactReader do). A reader that opened WITHOUT
    // FileShare.Delete still makes the swap throw.
    private static void SwapIntoPlace(string tmp, string path)
    {
        if (File.Exists(path))
        {
            File.Replace(tmp, path, destinationBackupFileName: null);
        }
        else
        {
            File.Move(tmp, path);
        }
    }

    // Null when the run has recorded no stage yet, never existed, or the document
    // cannot be read right now (locked, unparseable, or larger than MaxProgressBytes —
    // a real document holds at most a dozen marks) — progress is illumination,
    // so a reader degrades to "no progress" rather than failing. Opened with
    // FileShare.ReadWrite | FileShare.Delete so a concurrent WriteProgress swap
    // is never blocked by this reader.
    public RunProgress? TryReadProgress(Ulid runId)
    {
        var path = Path.Combine(RunDirectory(runId), "progress.json");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var stream = OpenProgressForRead(path);
            if (stream.Length > MaxProgressBytes)
            {
                return null;
            }
            return JsonSerializer.Deserialize<RunProgress>(stream, AQueenJson.Options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    // AB#828: the run's recorded Outcome, or null when outcome.json is missing, empty,
    // larger than MaxOutcomeBytes, unreadable, or not this run's outcome. AB#832: Verified
    // says whether outcome.json.sig verifies over the exact bytes that were parsed.
    public async Task<OutcomeReadResult?> TryReadOutcomeAsync(Ulid runId, CancellationToken ct)
    {
        var json = await TryReadSharedAsync(Path.Combine(RunDirectory(runId), "outcome.json"), MaxOutcomeBytes, ct)
            .ConfigureAwait(false);
        if (json is null)
        {
            return null;
        }

        Outcome? outcome;
        try
        {
            outcome = JsonSerializer.Deserialize<Outcome>(json, AQueenJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }

        if (outcome is null || outcome.RunId != runId || !Enum.IsDefined(outcome.Result))
        {
            return null;
        }

        return new OutcomeReadResult(outcome, await OutcomeSignatureVerifiesAsync(runId, json, ct).ConfigureAwait(false));
    }

    // AB#832: true only when outcome.json and outcome.json.sig are both there and the
    // signature verifies. An unreadable file or an unconfigured key reads as false.
    public async Task<bool> VerifyOutcomeAsync(Ulid runId, CancellationToken ct)
    {
        var json = await TryReadSharedAsync(Path.Combine(RunDirectory(runId), "outcome.json"), MaxOutcomeBytes, ct)
            .ConfigureAwait(false);
        return json is not null && await OutcomeSignatureVerifiesAsync(runId, json, ct).ConfigureAwait(false);
    }

    // AB#832: ReadOutcomeAsync plus the signature check over the same bytes. Throws on a
    // missing, unreadable or null document, as ReadOutcomeAsync does.
    public async Task<OutcomeReadResult> ReadOutcomeWithVerificationAsync(Ulid runId, CancellationToken ct)
    {
        var json = await File.ReadAllBytesAsync(Path.Combine(RunDirectory(runId), "outcome.json"), ct).ConfigureAwait(false);
        var outcome = JsonSerializer.Deserialize<Outcome>(json, AQueenJson.Options)
            ?? throw new InvalidDataException($"outcome.json for run {runId.Value} deserialized to null.");
        return new OutcomeReadResult(outcome, await OutcomeSignatureVerifiesAsync(runId, json, ct).ConfigureAwait(false));
    }

    private async Task<bool> OutcomeSignatureVerifiesAsync(Ulid runId, byte[] outcomeJson, CancellationToken ct)
    {
        if (_outcomeSigner is null)
        {
            return false;
        }

        var signature = await TryReadSharedAsync(
            Path.Combine(RunDirectory(runId), OutcomeSignatureFileName), MaxOutcomeSignatureBytes, ct).ConfigureAwait(false);
        if (signature is null)
        {
            return false;
        }

        try
        {
            return await _outcomeSigner.VerifyAsync(runId, outcomeJson, Encoding.ASCII.GetString(signature), ct)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // The ledger key is not configured, so nothing verifies (fail closed).
            return false;
        }
    }

    // The file's bytes, or null when it is missing, empty, larger than maxBytes or
    // unreadable. Opened like the progress reader, so a concurrent swap is never blocked.
    private static async Task<byte[]?> TryReadSharedAsync(string path, int maxBytes, CancellationToken ct)
    {
        try
        {
            var stream = OpenProgressForRead(path);
            await using (stream.ConfigureAwait(false))
            {
                if (stream.Length == 0 || stream.Length > maxBytes)
                {
                    return null;
                }

                var bytes = new byte[stream.Length];
                await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
                return bytes;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The one place the progress reader opens the file; shared with tests that hold it
    // open across a WriteProgress swap.
    internal static FileStream OpenProgressForRead(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    // True once anything has been written into the run's tree. A run rejected at the
    // validate_before_execute gate (or one that threw while planning) has none, which
    // RunPhaseRecorder.EnterIfRunStarted relies on to keep that promise.
    public bool RunDirectoryExists(Ulid runId) => Directory.Exists(RunDirectory(runId));

    private static void DeleteBestEffort(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort: the original failure is the one worth surfacing, and a leftover
            // .tmp is overwritten by the next write.
        }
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
        if (outcome.MemoryUnavailableReason is { } memoryUnavailable)
        {
            sb.Append("- **Memory unavailable:** ").Append(memoryUnavailable).Append('\n');
        }
        if (outcome.MemoryWriteFailure is { } memoryWriteFailure)
        {
            sb.Append("- **Memory write failed:** ").Append(memoryWriteFailure).Append('\n');
        }
        if (outcome.FloorCauseClasses is { } causeClasses)
        {
            sb.Append("- **Floor causes:** ")
              .AppendJoin(", ", causeClasses.Select(c => JsonNamingPolicy.SnakeCaseLower.ConvertName(c.ToString())))
              .Append('\n');
        }
        if (outcome.PromotedFrom is { } promotedFrom)
        {
            sb.Append("- **Promoted from:** ").Append(promotedFrom).Append('\n');
        }
        if (outcome.ClaimedDoneBeforeStop is { } claimedDone)
        {
            sb.Append("- **Claimed done before stop:** ").Append(claimedDone ? "yes" : "no").Append('\n');
        }
        if (outcome.Lane is { } lane)
        {
            sb.Append("- **Lane:** ").Append(lane).Append('\n');
        }
        if (outcome.ResolvedLane is { } resolvedLane)
        {
            sb.Append("- **Resolved lane:** ").Append(resolvedLane)
              .Append(" (effective risk ").Append(outcome.EffectiveRiskClass?.ToString() ?? "unknown")
              .Append(", floor rules ").Append(outcome.RiskFloorRules is { Count: > 0 } rules ? string.Join(", ", rules) : "none")
              .Append(")\n");
        }
        if (outcome.Isolation is { } isolation)
        {
            sb.Append("- **Isolation:** ").Append(isolation == RunIsolation.IsolatedAttested
                ? "isolated-attested (run-code isolation attested by the operator)"
                : "non-isolated (run code runs as the host OS user, AB#845)").Append('\n');
        }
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
