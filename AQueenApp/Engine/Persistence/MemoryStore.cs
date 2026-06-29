using System.Text;
using System.Text.Json;
using AQueen.Types.Memory;
using AQueen.Types.Serialization;

namespace AQueen.App.Engine.Persistence;

// AB#562: the global append-only memory journal at <memoryRoot>/store.jsonl.
// A SemaphoreSlim(1,1) serializes appends so concurrent writers can never tear
// or interleave a line (single-writer discipline). Reads tolerate a torn final
// line (a process killed mid-append) the same way RunStore's journal reader does.
public sealed class MemoryStore : IMemoryStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly SemaphoreSlim _appendLock = new(1, 1);
    private readonly string _storePath;

    public MemoryStore(string memoryRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(memoryRoot);
        Directory.CreateDirectory(memoryRoot);
        _storePath = Path.Combine(memoryRoot, "store.jsonl");
    }

    public async Task AppendAsync(MemoryEvent evt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evt);
        var line = JsonSerializer.Serialize(evt, AQueenJson.Options) + "\n";

        await _appendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await File.AppendAllTextAsync(_storePath, line, Utf8NoBom, ct).ConfigureAwait(false);
        }
        finally
        {
            _appendLock.Release();
        }
    }

    public async Task<IReadOnlyList<MemoryEvent>> ReadAllAsync(CancellationToken ct)
    {
        if (!File.Exists(_storePath))
        {
            return [];
        }

        var lines = await File.ReadAllLinesAsync(_storePath, ct).ConfigureAwait(false);
        var events = new List<MemoryEvent>();
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            MemoryEvent? evt;
            try
            {
                evt = JsonSerializer.Deserialize<MemoryEvent>(line, AQueenJson.Options);
            }
            catch (JsonException) when (IsLastContentLine(lines, i))
            {
                break;
            }

            if (evt is not null)
            {
                events.Add(evt);
            }
        }

        return events;
    }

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
}
