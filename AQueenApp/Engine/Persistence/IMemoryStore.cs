using AQueen.Types.Memory;

namespace AQueen.App.Engine.Persistence;

// AB#562: the durable, append-only, single-writer sink for memory events.
// Workers never call this directly — every write goes through IMemoryWriter,
// which owns conflict detection. The store is the only serialization point.
public interface IMemoryStore
{
    Task AppendAsync(MemoryEvent evt, CancellationToken ct);

    Task<IReadOnlyList<MemoryEvent>> ReadAllAsync(CancellationToken ct);
}
