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
    // Keep committed the run's files: branch, base branch, base commit, commit, files.
    public const string Kept = "ship.kept";

    // Discard is about to restore the run's files from the compensation log. A started
    // event with no discarded event after it is a Discard the host did not finish.
    public const string DiscardStarted = "ship.discard_started";

    // Discard finished: what was restored and deleted, or the branch it switched back from.
    public const string Discarded = "ship.discarded";
}
