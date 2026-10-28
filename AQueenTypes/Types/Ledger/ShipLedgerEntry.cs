using System.Text.Json;
using AQueen.Types.Ids;

namespace AQueen.Types.Ledger;

// ADR-0025 Ship: an owner Keep or Discard of a finished run, recorded in runs/<runId>/ship.jsonl.
// Not in ledger.jsonl: the sealed acceptance decision is verified against the ledger's
// head (RunStore.ReadVerifiedAcceptanceAsync), so an entry appended after the run would
// make that decision unverifiable. The first entry chains onto the ledger head instead,
// and each later one onto the previous EntryHmac, with the same HMAC key. Event is one
// of the ShipLedger names; Payload is its event-specific object.
public sealed record ShipLedgerEntry(
    Ulid EntryId,
    Ulid RunId,
    string Event,
    JsonElement Payload,
    DateTimeOffset RecordedAt,
    string? PrevHash = null,
    string? EntryHmac = null);

public static class ShipLedger
{
    // Keep is about to create its branch: branch, base branch, base commit, files. One with no
    // kept / keep_abandoned after it is a Keep the host did not finish; the next Keep or
    // Discard adopts its commit (tip's parent is the base commit, trailer names the run) or
    // undoes its empty branch, going back to the base branch recorded here.
    public const string KeepStarted = "ship.keep_started";

    // An unfinished Keep was undone (its branch held no commit) or never got a branch.
    public const string KeepAbandoned = "ship.keep_abandoned";

    // Keep committed the run's files: branch, base branch, base commit, commit, files.
    public const string Kept = "ship.kept";

    // Discard is about to restore the run's files from the compensation log. A started
    // event with no discarded event after it is a Discard the host did not finish.
    public const string DiscardStarted = "ship.discard_started";

    // Discard of a kept task is about to switch back and delete the task branch: branch, base
    // branch. With no discarded after it, the next Discard finishes the step that is left.
    public const string DiscardKeptStarted = "ship.discard_kept_started";

    // Discard finished: what was restored and deleted, or the branch it switched back from.
    public const string Discarded = "ship.discarded";
}
