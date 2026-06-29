using System.Text.Json;
using AQueen.App.Engine.Persistence;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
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
        // Arrange — one writer, two writes with the same (Kind, Subject) but different
        // Content fired concurrently. The writer must serialize detect-then-append so
        // the second-to-commit sees the first and records the conflict.
        var writer = NewWriter();

        // Act
        var results = await Task.WhenAll(
            writer.RecordAsync(Ulid.New(), MemoryEventKind.Decision, Subject, "a",
                Content("{\"newText\":\"x + y\"}"), CancellationToken.None),
            writer.RecordAsync(Ulid.New(), MemoryEventKind.Decision, Subject, "b",
                Content("{\"newText\":\"x - y\"}"), CancellationToken.None));

        // Assert — exactly one of the two surfaced the conflict (the one that committed
        // second); the conflict was not lost to the read-check-append race.
        var withConflict = results.Count(r => r.ConflictsWith.Count > 0);
        Assert.AreEqual(1, withConflict, "exactly one concurrent conflicting write must surface the conflict");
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
