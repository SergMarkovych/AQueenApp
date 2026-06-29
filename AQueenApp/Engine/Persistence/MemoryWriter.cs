using System.Text.Json;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Memory;
using AQueen.Types.Serialization;

namespace AQueen.App.Engine.Persistence;

// AB#562: post-verify memory write path. Two events conflict iff they share Kind
// AND Subject but their Content differs (compared as a canonical re-serialization,
// so whitespace/formatting alone never reads as a conflict). On a conflict the new
// event is still appended — both the prior and the new event survive — and the
// prior EventIds are recorded on the new event and returned to the caller.
public sealed class MemoryWriter : IMemoryWriter
{
    private readonly IMemoryStore _store;
    private readonly TimeProvider _clock;

    // Serializes the whole detect-then-append so conflict detection cannot race:
    // without it two concurrent writes could each read prior state before the other
    // appended, both miss the conflict, and a contradiction would be lost — the exact
    // failure the layer exists to prevent. The store's own lock only guards line
    // integrity, not the read-check-append window.
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public MemoryWriter(IMemoryStore store, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(clock);
        _store = store;
        _clock = clock;
    }

    public async Task<MemoryWriteResult> RecordAsync(
        Ulid sourceRunId,
        MemoryEventKind kind,
        string subject,
        string reason,
        JsonElement content,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(subject);
        ArgumentNullException.ThrowIfNull(reason);

        var incoming = Canonical(content);

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var prior = await _store.ReadAllAsync(ct).ConfigureAwait(false);

            var conflicting = prior
                .Where(e => e.Kind == kind
                    && string.Equals(e.Subject, subject, StringComparison.Ordinal)
                    && !string.Equals(Canonical(e.Content), incoming, StringComparison.Ordinal))
                .Select(e => e.EventId)
                .ToList();

            var evt = new MemoryEvent(
                EventId: Ulid.New(),
                SourceRunId: sourceRunId,
                Kind: kind,
                Subject: subject,
                Reason: reason,
                Content: content,
                RecordedAt: _clock.GetUtcNow(),
                ConflictsWith: conflicting.Count > 0 ? conflicting : null);

            await _store.AppendAsync(evt, ct).ConfigureAwait(false);
            return new MemoryWriteResult(evt, conflicting);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static string Canonical(JsonElement content)
        => JsonSerializer.Serialize(content, AQueenJson.Options);
}
