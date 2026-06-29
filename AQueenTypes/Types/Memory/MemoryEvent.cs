using System.Text.Json;
using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.Types.Memory;

// AB#562: one durable, append-only memory record. (Kind, Subject) is the conflict
// key: two events with the same key but different Content contradict each other.
// Append-only — a conflicting write never overwrites the prior event; it lands as a
// new event whose ConflictsWith points back at the events it contradicts.
public sealed record MemoryEvent(
    Ulid EventId,
    Ulid SourceRunId,
    MemoryEventKind Kind,
    string Subject,
    string Reason,
    JsonElement Content,
    DateTimeOffset RecordedAt,
    IReadOnlyList<Ulid>? ConflictsWith = null);
