using System.Text.Json;
using AQueen.App.Engine.Persistence;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Memory;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine.Persistence;

// AB#562 acceptance: a conflicting write surfaces a conflict instead of silently
// overwriting. Same (Kind, Subject) + different Content = conflict; same Content =
// idempotent restatement (no false conflict). The prior event always survives.
[TestClass]
public class MemoryWriterTests
{
    private const string Subject = "fix:operator-typo:src/Calc.cs";
    private const string PriorEventId = "PPAPDP2004FEPV8GK295C05T35";

    private string _root;

    [TestInitialize]
    public void Setup()
        => _root = Path.Combine(Path.GetTempPath(), $"aqueen-memwriter-{Guid.NewGuid():N}");

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static JsonElement Content(string json)
        => JsonSerializer.Deserialize<JsonElement>(json, AQueenJson.Options);

    private MemoryWriter NewWriter() => new(new MemoryStore(_root), TimeProvider.System);

    private void SeedFromFixture()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "memory-recovery-conflicting-decisions.jsonl");
        Directory.CreateDirectory(_root);
        File.Copy(fixture, Path.Combine(_root, "store.jsonl"));
    }

    [TestMethod]
    public async Task ConflictingWrite_SurfacesConflict_DoesNotOverwrite()
    {
        // Arrange — two conflicting prior decisions in the store.
        SeedFromFixture();
        var store = new MemoryStore(_root);
        var writer = new MemoryWriter(store, TimeProvider.System);
        var before = await store.ReadAllAsync(CancellationToken.None);

        // Act — a NEW decision with the same (Kind, Subject) but different Content.
        var result = await writer.RecordAsync(
            Ulid.New(),
            MemoryEventKind.Decision,
            Subject,
            "third run re-decided the fix",
            Content("{\"newText\":\"x + y + 99\"}"),
            CancellationToken.None);

        // Assert — conflict surfaced.
        Assert.IsTrue(result.ConflictsWith.Count > 0);
        Assert.IsTrue(result.ConflictsWith.Contains(Ulid.Parse(PriorEventId)));

        // The persisted new event carries the conflict.
        Assert.IsNotNull(result.Written.ConflictsWith);
        Assert.IsTrue(result.Written.ConflictsWith.Contains(Ulid.Parse(PriorEventId)));

        // Nothing overwritten — the priors still exist and the store only grew.
        var after = await store.ReadAllAsync(CancellationToken.None);
        Assert.AreEqual(before.Count + 1, after.Count);
        Assert.IsTrue(after.Any(e => e.EventId == Ulid.Parse(PriorEventId)));
    }

    [TestMethod]
    public async Task IdempotentRestatement_SameContent_NoConflict()
    {
        // Arrange
        var writer = NewWriter();
        var content = Content("{\"newText\":\"x + y\"}");
        var first = await writer.RecordAsync(
            Ulid.New(), MemoryEventKind.Decision, Subject, "first", content, CancellationToken.None);

        // Act — same (Kind, Subject) AND same Content.
        var second = await writer.RecordAsync(
            Ulid.New(), MemoryEventKind.Decision, Subject, "restated", content, CancellationToken.None);

        // Assert — first was clean, restatement is not a conflict.
        Assert.AreEqual(0, first.ConflictsWith.Count);
        Assert.AreEqual(0, second.ConflictsWith.Count);
        Assert.IsNull(second.Written.ConflictsWith);
    }

    [TestMethod]
    public async Task ConcurrentConflictingWrites_SurfaceTheConflict_NotLostToRace()
    {
        // A store whose reads are slow enough that WITHOUT the writer's serialization
        // both concurrent writes would read prior state before either appended, both
        // miss the conflict, and the contradiction would be lost. The deliberate read
        // delay makes that race deterministic: with the gate removed this test fails;
        // with it, the second-to-commit reads the first and surfaces the conflict.
        var writer = new MemoryWriter(new SlowReadStore(readDelay: TimeSpan.FromMilliseconds(75)), TimeProvider.System);

        var results = await Task.WhenAll(
            writer.RecordAsync(Ulid.New(), MemoryEventKind.Decision, Subject, "a",
                Content("{\"newText\":\"x + y\"}"), CancellationToken.None),
            writer.RecordAsync(Ulid.New(), MemoryEventKind.Decision, Subject, "b",
                Content("{\"newText\":\"x - y\"}"), CancellationToken.None));

        Assert.AreEqual(1, results.Count(r => r.ConflictsWith.Count > 0),
            "the writer must serialize detect-then-append so the conflict is surfaced, not lost to the read race");
    }

    [TestMethod]
    public async Task SameContent_DifferentKeyOrder_IsNotAConflict()
    {
        // Arrange — record a decision, then restate it with the SAME content but the
        // JSON keys in a different order. Canonicalization sorts keys, so this is an
        // idempotent restatement, not a conflict.
        var writer = NewWriter();
        await writer.RecordAsync(Ulid.New(), MemoryEventKind.Decision, Subject, "first",
            Content("{\"a\":1,\"b\":2}"), CancellationToken.None);

        // Act — same object, keys reversed.
        var result = await writer.RecordAsync(Ulid.New(), MemoryEventKind.Decision, Subject, "reordered",
            Content("{\"b\":2,\"a\":1}"), CancellationToken.None);

        // Assert
        Assert.AreEqual(0, result.ConflictsWith.Count, "key-order-only difference must not register as a conflict");
    }

    [TestMethod]
    public async Task SameContent_DifferentNumberForm_IsNotAConflict()
    {
        // Arrange — record with integer 1 / 100, then restate with 1.0 / 1e2.
        // Canonicalization normalizes numeric form, so neither is a conflict.
        var writer = NewWriter();
        await writer.RecordAsync(Ulid.New(), MemoryEventKind.Fact, Subject, "first",
            Content("{\"n\":1,\"big\":100}"), CancellationToken.None);

        // Act — same values, different numeric tokens.
        var result = await writer.RecordAsync(Ulid.New(), MemoryEventKind.Fact, Subject, "restated",
            Content("{\"n\":1.0,\"big\":1e2}"), CancellationToken.None);

        // Assert
        Assert.AreEqual(0, result.ConflictsWith.Count, "numeric-form-only difference must not register as a conflict");
    }

    private sealed class SlowReadStore : IMemoryStore
    {
        private readonly List<MemoryEvent> _events = [];
        private readonly Lock _gate = new();
        private readonly TimeSpan _readDelay;

        public SlowReadStore(TimeSpan readDelay) => _readDelay = readDelay;

        public async Task<IReadOnlyList<MemoryEvent>> ReadAllAsync(CancellationToken ct)
        {
            await Task.Delay(_readDelay, ct).ConfigureAwait(false);
            lock (_gate) { return _events.ToList(); }
        }

        public Task AppendAsync(MemoryEvent evt, CancellationToken ct)
        {
            lock (_gate) { _events.Add(evt); }
            return Task.CompletedTask;
        }
    }

    [TestMethod]
    public async Task SubjectWhitespaceOnlyDifference_StillConflicts()
    {
        // Arrange — subjects differing only by trailing whitespace are the SAME key;
        // a different-Content write under it must still surface the conflict (the
        // dangerous false-negative direction).
        var writer = NewWriter();
        await writer.RecordAsync(Ulid.New(), MemoryEventKind.Decision, "x", "first",
            Content("{\"newText\":\"x + y\"}"), CancellationToken.None);

        // Act — same key with a trailing space, different content.
        var result = await writer.RecordAsync(Ulid.New(), MemoryEventKind.Decision, "x ", "second",
            Content("{\"newText\":\"x - y\"}"), CancellationToken.None);

        // Assert
        Assert.IsTrue(result.ConflictsWith.Count > 0, "whitespace-only subject difference must not hide a conflict");
    }

    [TestMethod]
    public async Task DifferentSubject_NoConflict()
    {
        // Arrange
        var writer = NewWriter();
        await writer.RecordAsync(
            Ulid.New(), MemoryEventKind.Decision, Subject, "first",
            Content("{\"newText\":\"x + y\"}"), CancellationToken.None);

        // Act — same Kind, DIFFERENT subject.
        var result = await writer.RecordAsync(
            Ulid.New(), MemoryEventKind.Decision, "fix:other:src/B.cs", "unrelated",
            Content("{\"newText\":\"a - b\"}"), CancellationToken.None);

        // Assert
        Assert.AreEqual(0, result.ConflictsWith.Count);
    }
}
