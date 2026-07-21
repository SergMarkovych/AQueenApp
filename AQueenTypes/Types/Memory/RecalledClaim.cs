using System.Text.Json;
using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.Types.Memory;

// AB#746: a provenance HANDLE onto a prior run's memory event — suspect-by-default.
// Recall never returns authoritative truth: the consumer MUST verify a claim against
// the current environment before relying on it. Suspect is always true in v1; the
// field exists so a future verified-recall path can clear it once a claim has been
// checked. ConflictsWith is an empty list (never null) when the claim conflicts with
// nothing. SupersededCount is how many earlier events in the same (Kind, Subject)
// group this claim replaced — serving a superseded value is a MEMORY-class false
// completion, so only the latest per group is ever recalled.
public sealed record RecalledClaim(
    Ulid EventId,
    Ulid SourceRunId,
    MemoryEventKind Kind,
    string Subject,
    JsonElement Content,
    DateTimeOffset RecordedAt,
    IReadOnlyList<Ulid> ConflictsWith,
    int SupersededCount,
    bool Suspect);
