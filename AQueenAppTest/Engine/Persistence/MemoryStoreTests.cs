using System.Text.Json;
using AQueen.App.Engine.Persistence;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Memory;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine.Persistence;

// AB#562: the single-writer guarantee. Concurrent appends must each land as one
// whole line — no tear, no interleave — so ReadAll recovers every event.
[TestClass]
public class MemoryStoreTests
{
    private string _root;

    [TestInitialize]
    public void Setup()
        => _root = Path.Combine(Path.GetTempPath(), $"aqueen-memory-{Guid.NewGuid():N}");

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static MemoryEvent Event(int n) => new(
        EventId: Ulid.New(),
        SourceRunId: Ulid.New(),
        Kind: MemoryEventKind.Fact,
        Subject: $"subject:{n}",
        Reason: $"reason {n}",
        Content: JsonSerializer.Deserialize<JsonElement>($"{{\"n\":{n}}}", AQueenJson.Options),
        RecordedAt: DateTimeOffset.UtcNow);

    [TestMethod]
    public async Task ConcurrentAppends_AllPersist_NoTornLines()
    {
        // Arrange
        var store = new MemoryStore(_root);
        const int count = 50;

        // Act
        await Task.WhenAll(Enumerable.Range(0, count)
            .Select(n => store.AppendAsync(Event(n), CancellationToken.None)));

        // Assert
        var all = await store.ReadAllAsync(CancellationToken.None);
        Assert.AreEqual(count, all.Count);

        var rawLines = await File.ReadAllLinesAsync(Path.Combine(_root, "store.jsonl"));
        var nonBlank = rawLines.Count(l => !string.IsNullOrWhiteSpace(l));
        Assert.AreEqual(count, nonBlank);
    }

    [TestMethod]
    public async Task ReadAll_OnMissingStore_ReturnsEmpty()
    {
        var store = new MemoryStore(_root);

        var all = await store.ReadAllAsync(CancellationToken.None);

        Assert.AreEqual(0, all.Count);
    }

    [TestMethod]
    public async Task ReadAll_TolerantOfTornFinalLine()
    {
        // Arrange — a valid event, then a torn (partial) final line as a crash mid-append
        // would leave it. The reader must recover the valid event and skip the torn tail.
        var store = new MemoryStore(_root);
        await store.AppendAsync(Event(1), CancellationToken.None);
        var path = Path.Combine(_root, "store.jsonl");
        // A realistic torn tail: the leading bytes of a serialized event, truncated
        // mid-write (incomplete JSON), exactly as a crash mid-append would leave it.
        var torn = JsonSerializer.Serialize(Event(9), AQueenJson.Options);
        await File.AppendAllTextAsync(path, torn[..(torn.Length / 2)]);

        // Act
        var all = await store.ReadAllAsync(CancellationToken.None);

        // Assert — the one complete event survives; the torn tail is dropped, not thrown.
        Assert.AreEqual(1, all.Count);
    }

    [TestMethod]
    public async Task ReadAll_FailsLoud_OnCorruptMiddleLine()
    {
        // Arrange — a corrupt line followed by a valid one. A non-final bad line is NOT a
        // torn tail; the reader must fail loud rather than silently drop later events.
        var store = new MemoryStore(_root);
        var path = Path.Combine(_root, "store.jsonl");
        Directory.CreateDirectory(_root);
        var good = JsonSerializer.Serialize(Event(2), AQueenJson.Options);
        await File.WriteAllTextAsync(path, "{ this is not json\n" + good + "\n");

        // Act + Assert
        await Assert.ThrowsExactlyAsync<JsonException>(
            async () => await store.ReadAllAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task ReadAll_TolerantOfTornFinalLine_CarryingMalformedUlid()
    {
        // Arrange — a valid event, then a final line that is well-formed JSON but whose
        // ULID field is truncated garbage: the shape a kill mid-append can leave when the
        // tear lands inside an id. The tolerance must apply here too.
        var store = new MemoryStore(_root);
        await store.AppendAsync(Event(1), CancellationToken.None);
        var path = Path.Combine(_root, "store.jsonl");
        await File.AppendAllTextAsync(path, MalformedUlidLine(Event(9)) + "\n");

        // Act
        var all = await store.ReadAllAsync(CancellationToken.None);

        // Assert
        Assert.AreEqual(1, all.Count);
    }

    [TestMethod]
    public async Task ReadAll_FailsLoud_OnMalformedUlidInMiddleLine()
    {
        // Arrange — the same malformed-ULID line in a NON-final position. The distinction
        // between a skippable tail and mid-file corruption must survive the ULID case.
        var store = new MemoryStore(_root);
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "store.jsonl");
        var good = JsonSerializer.Serialize(Event(2), AQueenJson.Options);
        await File.WriteAllTextAsync(path, MalformedUlidLine(Event(9)) + "\n" + good + "\n");

        // Act + Assert
        await Assert.ThrowsExactlyAsync<JsonException>(
            async () => await store.ReadAllAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task ReadAll_TolerantOfTornFinalLine_CarryingNonStringUlidToken()
    {
        // Arrange — the tear lands so the id survives as a well-formed but non-string
        // token. Still a torn tail, so still skippable.
        var store = new MemoryStore(_root);
        await store.AppendAsync(Event(1), CancellationToken.None);
        var path = Path.Combine(_root, "store.jsonl");
        await File.AppendAllTextAsync(path, NonStringUlidLine(Event(9)) + "\n");

        // Act
        var all = await store.ReadAllAsync(CancellationToken.None);

        // Assert
        Assert.AreEqual(1, all.Count);
    }

    [TestMethod]
    public async Task ReadAll_FailsLoud_OnNonStringUlidTokenInMiddleLine()
    {
        // Arrange — the same non-string id token in a NON-final position stays fatal.
        var store = new MemoryStore(_root);
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "store.jsonl");
        var good = JsonSerializer.Serialize(Event(2), AQueenJson.Options);
        await File.WriteAllTextAsync(path, NonStringUlidLine(Event(9)) + "\n" + good + "\n");

        // Act + Assert
        await Assert.ThrowsExactlyAsync<JsonException>(
            async () => await store.ReadAllAsync(CancellationToken.None));
    }

    private static string MalformedUlidLine(MemoryEvent evt)
        => JsonSerializer.Serialize(evt, AQueenJson.Options)
            .Replace(evt.EventId.Value, "01HV0M5W2K7Z3PXY7ZB9C0NTRI");

    private static string NonStringUlidLine(MemoryEvent evt)
        => JsonSerializer.Serialize(evt, AQueenJson.Options)
            .Replace($"\"{evt.EventId.Value}\"", "123");
}
