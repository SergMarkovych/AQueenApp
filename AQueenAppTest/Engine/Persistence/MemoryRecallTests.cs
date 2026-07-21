using System.Text.Json;
using AQueen.App.Engine.Persistence;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Memory;
using AQueen.Types.Serialization;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine.Persistence;

// AB#746: the governed READ path. Deterministic, suspect-by-default, latest-per-group.
[TestClass]
public class MemoryRecallTests
{
    private string _root;

    [TestInitialize]
    public void Setup()
        => _root = Path.Combine(Path.GetTempPath(), $"aqueen-recall-{Guid.NewGuid():N}");

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private MemoryStore Store() => new(_root);

    private static MemoryRecall Recall(IMemoryStore store, bool enabled, int maxClaims = 10)
        => new(store, Options.Create(new RecallOptions { Enabled = enabled, MaxClaims = maxClaims }));

    private static MemoryEvent Event(
        MemoryEventKind kind,
        string subject,
        string content,
        DateTimeOffset recordedAt,
        IReadOnlyList<Ulid> conflictsWith = null) => new(
            EventId: Ulid.New(),
            SourceRunId: Ulid.New(),
            Kind: kind,
            Subject: subject,
            Reason: "test",
            Content: JsonSerializer.Deserialize<JsonElement>(content, AQueenJson.Options),
            RecordedAt: recordedAt,
            ConflictsWith: conflictsWith);

    [TestMethod]
    public async Task RecallAsync_WhenDisabled_ReturnsNull()
    {
        var store = Store();
        await store.AppendAsync(Event(MemoryEventKind.Decision, "goal", "{\"v\":1}", DateTimeOffset.UtcNow), CancellationToken.None);
        var recall = Recall(store, enabled: false);

        var result = await recall.RecallAsync("goal", CancellationToken.None);

        Assert.IsNull(result);
    }

    [TestMethod]
    public async Task RecallAsync_WhenEnabledAndStoreEmpty_ReturnsNonNullEmptyClaims()
    {
        var recall = Recall(Store(), enabled: true);

        var result = await recall.RecallAsync("goal", CancellationToken.None);

        Assert.IsNotNull(result);
        Assert.AreEqual(0, result.Claims.Count);
    }

    [TestMethod]
    public async Task RecallAsync_ThreeEventsSameGroup_ReturnsOnlyLatestWithSupersededCount()
    {
        var store = Store();
        var t0 = DateTimeOffset.Parse("2026-06-20T10:00:00+00:00");
        await store.AppendAsync(Event(MemoryEventKind.Decision, "goal", "{\"v\":1}", t0), CancellationToken.None);
        await store.AppendAsync(Event(MemoryEventKind.Decision, "goal", "{\"v\":2}", t0.AddMinutes(1)), CancellationToken.None);
        await store.AppendAsync(Event(MemoryEventKind.Decision, "goal", "{\"v\":3}", t0.AddMinutes(2)), CancellationToken.None);
        var recall = Recall(store, enabled: true);

        var result = await recall.RecallAsync("goal", CancellationToken.None);

        Assert.IsNotNull(result);
        Assert.AreEqual(1, result.Claims.Count);
        var claim = result.Claims[0];
        Assert.AreEqual(2, claim.SupersededCount);
        Assert.AreEqual(3, claim.Content.GetProperty("v").GetInt32());
    }

    [TestMethod]
    public async Task RecallAsync_IdenticalRecordedAt_ReturnsLastAppendedDeterministically()
    {
        // Ground truth for "latest" on a RecordedAt tie is APPEND ORDER, not EventId
        // (Ulid low bits are random). v2 is appended after v1 with an identical fixed
        // clock; recall must ALWAYS return v2. Looped to catch any nondeterminism.
        var fixedAt = DateTimeOffset.Parse("2026-06-20T10:00:00+00:00");
        for (var i = 0; i < 20; i++)
        {
            var root = Path.Combine(Path.GetTempPath(), $"aqueen-recall-tie-{Guid.NewGuid():N}");
            try
            {
                var store = new MemoryStore(root);
                await store.AppendAsync(Event(MemoryEventKind.Decision, "goal", "{\"v\":1}", fixedAt), CancellationToken.None);
                await store.AppendAsync(Event(MemoryEventKind.Decision, "goal", "{\"v\":2}", fixedAt), CancellationToken.None);
                var recall = new MemoryRecall(store, Options.Create(new RecallOptions { Enabled = true }));

                var result = await recall.RecallAsync("goal", CancellationToken.None);

                Assert.IsNotNull(result);
                Assert.AreEqual(1, result.Claims.Count);
                Assert.AreEqual(2, result.Claims[0].Content.GetProperty("v").GetInt32(),
                    $"Iteration {i}: last-appended (v2) must win a RecordedAt tie.");
                Assert.AreEqual(1, result.Claims[0].SupersededCount);
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            }
        }
    }

    [TestMethod]
    public async Task RecallAsync_SameSubjectDifferentKind_ReturnsSeparateClaims()
    {
        var store = Store();
        var now = DateTimeOffset.UtcNow;
        await store.AppendAsync(Event(MemoryEventKind.Decision, "goal", "{\"v\":1}", now), CancellationToken.None);
        await store.AppendAsync(Event(MemoryEventKind.Fact, "goal", "{\"v\":2}", now), CancellationToken.None);
        var recall = Recall(store, enabled: true);

        var result = await recall.RecallAsync("goal", CancellationToken.None);

        Assert.IsNotNull(result);
        Assert.AreEqual(2, result.Claims.Count);
        CollectionAssert.AreEquivalent(
            new[] { MemoryEventKind.Decision, MemoryEventKind.Fact },
            result.Claims.Select(c => c.Kind).ToArray());
    }

    [TestMethod]
    public async Task RecallAsync_PropagatesConflictsWithFromStoredEvent()
    {
        var store = Store();
        var conflicts = new[] { Ulid.New(), Ulid.New() };
        await store.AppendAsync(
            Event(MemoryEventKind.Decision, "goal", "{\"v\":1}", DateTimeOffset.UtcNow, conflicts),
            CancellationToken.None);
        var recall = Recall(store, enabled: true);

        var result = await recall.RecallAsync("goal", CancellationToken.None);

        Assert.IsNotNull(result);
        Assert.AreEqual(1, result.Claims.Count);
        CollectionAssert.AreEquivalent(conflicts, result.Claims[0].ConflictsWith.ToArray());
    }

    [TestMethod]
    public async Task RecallAsync_HonorsMaxClaims_WithGoalSubjectRankedFirst()
    {
        var store = Store();
        var t0 = DateTimeOffset.Parse("2026-06-20T10:00:00+00:00");
        // The goal-matching event is the OLDEST — without goal-first ranking it would
        // sort last and be dropped by the cap.
        await store.AppendAsync(Event(MemoryEventKind.Decision, "target", "{\"v\":0}", t0), CancellationToken.None);
        await store.AppendAsync(Event(MemoryEventKind.Fact, "other-a", "{\"v\":1}", t0.AddMinutes(2)), CancellationToken.None);
        await store.AppendAsync(Event(MemoryEventKind.Risk, "other-b", "{\"v\":2}", t0.AddMinutes(1)), CancellationToken.None);
        var recall = Recall(store, enabled: true, maxClaims: 2);

        var result = await recall.RecallAsync("target", CancellationToken.None);

        Assert.IsNotNull(result);
        Assert.AreEqual(2, result.Claims.Count);
        Assert.AreEqual("target", result.Claims[0].Subject);
        Assert.AreEqual("other-a", result.Claims[1].Subject);
    }

    [TestMethod]
    public async Task RecallAsync_TrimsStoredSubject_MatchingWriterNormalization()
    {
        var store = Store();
        await store.AppendAsync(Event(MemoryEventKind.Decision, "  fix bug  ", "{\"v\":1}", DateTimeOffset.UtcNow), CancellationToken.None);
        var recall = Recall(store, enabled: true);

        var result = await recall.RecallAsync("fix bug", CancellationToken.None);

        Assert.IsNotNull(result);
        Assert.AreEqual(1, result.Claims.Count);
        Assert.AreEqual("fix bug", result.Claims[0].Subject);
    }

    [TestMethod]
    public async Task RecallAsync_MarksEveryClaimSuspect()
    {
        var store = Store();
        await store.AppendAsync(Event(MemoryEventKind.Decision, "goal", "{\"v\":1}", DateTimeOffset.UtcNow), CancellationToken.None);
        var recall = Recall(store, enabled: true);

        var result = await recall.RecallAsync("goal", CancellationToken.None);

        Assert.IsNotNull(result);
        Assert.IsTrue(result.Claims.All(c => c.Suspect));
    }
}
