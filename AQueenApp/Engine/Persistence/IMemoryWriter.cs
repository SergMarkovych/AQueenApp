using System.Text.Json;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Memory;

namespace AQueen.App.Engine.Persistence;

// AB#562: the result of a single RecordAsync. ConflictsWith is empty when the
// write was clean; non-empty (prior EventIds the new event contradicts) when the
// incoming content disagreed with an existing (Kind, Subject) — surfaced to the
// caller instead of silently overwriting. The prior events still exist on disk.
public sealed record MemoryWriteResult(MemoryEvent Written, IReadOnlyList<Ulid> ConflictsWith);

// AB#562: the ONLY write path into memory — the single serialization point.
// Detects conflicts against prior events, then appends (never overwrites).
public interface IMemoryWriter
{
    Task<MemoryWriteResult> RecordAsync(
        Ulid sourceRunId,
        MemoryEventKind kind,
        string subject,
        string reason,
        JsonElement content,
        CancellationToken ct);
}
