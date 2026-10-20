using System.Text;
using System.Text.Json;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Memory;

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
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        ArgumentNullException.ThrowIfNull(reason);

        // Normalize the conflict key: trailing/leading whitespace is never a
        // meaningful distinction, and an un-normalized subject would let a genuinely
        // conflicting write ("x" vs "x ") escape detection — the dangerous direction.
        subject = subject.Trim();
        var incoming = Canonical(content);

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var prior = await _store.ReadAllAsync(ct).ConfigureAwait(false);

            var conflicting = prior
                .Where(e => e.Kind == kind
                    && string.Equals(e.Subject.Trim(), subject, StringComparison.Ordinal)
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

    // Canonical form: object keys sorted recursively (ordinal), so two semantically
    // equal payloads that differ only in key order are NOT read as a conflict. Array
    // order is significant and preserved.
    internal static string Canonical(JsonElement content)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteCanonical(content, writer);
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteCanonical(JsonElement element, Utf8JsonWriter writer)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var prop in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(prop.Name);
                    WriteCanonical(prop.Value, writer);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonical(item, writer);
                }
                writer.WriteEndArray();
                break;
            case JsonValueKind.Number:
                // Normalize numeric form so 1, 1.0 and 1e2/100 canonicalize identically
                // and never read as a (safe-direction) false conflict. Integers stay
                // exact; everything else collapses through double.
                if (element.TryGetInt64(out var asLong))
                {
                    writer.WriteNumberValue(asLong);
                }
                else
                {
                    writer.WriteNumberValue(element.GetDouble());
                }
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}
