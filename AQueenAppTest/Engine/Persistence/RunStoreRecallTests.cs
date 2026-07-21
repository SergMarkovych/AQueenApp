using System.Text.Json;
using AQueen.App.Engine.Persistence;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Memory;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine.Persistence;

// AB#746: recall.json is written into the run tree and deserializes back to equal
// claims — the join point for the AB#745 memory-FC attribution instrument.
[TestClass]
public class RunStoreRecallTests
{
    private string _root;

    [TestInitialize]
    public void Setup()
        => _root = Path.Combine(Path.GetTempPath(), $"aqueen-runstore-recall-{Guid.NewGuid():N}");

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [TestMethod]
    public async Task WriteRecallAsync_WritesFileInRunTree_ThatRoundTripsToEqualClaims()
    {
        var store = new RunStore(_root);
        var runId = Ulid.New();
        var context = new RecallContext(
        [
            new RecalledClaim(
                EventId: Ulid.New(),
                SourceRunId: Ulid.New(),
                Kind: MemoryEventKind.Decision,
                Subject: "fix the calculator",
                Content: JsonSerializer.Deserialize<JsonElement>("{\"result\":\"Success\"}", AQueenJson.Options),
                RecordedAt: DateTimeOffset.Parse("2026-06-20T10:15:00+00:00"),
                ConflictsWith: [Ulid.New()],
                SupersededCount: 1,
                Suspect: true),
        ]);

        await store.WriteRecallAsync(runId, context, CancellationToken.None);

        var path = Path.Combine(store.RunDirectory(runId), "recall.json");
        Assert.IsTrue(File.Exists(path));

        var json = await File.ReadAllTextAsync(path);
        var back = JsonSerializer.Deserialize<RecallContext>(json, AQueenJson.Options);

        Assert.IsNotNull(back);
        Assert.AreEqual(1, back.Claims.Count);
        Assert.AreEqual(context.Claims[0].EventId, back.Claims[0].EventId);
        Assert.AreEqual(context.Claims[0].Subject, back.Claims[0].Subject);
        Assert.AreEqual(context.Claims[0].SupersededCount, back.Claims[0].SupersededCount);
        Assert.AreEqual(1, back.Claims[0].ConflictsWith.Count);
        Assert.IsTrue(back.Claims[0].Suspect);
    }
}
