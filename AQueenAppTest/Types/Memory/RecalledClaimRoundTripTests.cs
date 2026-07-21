using System.Text.Json;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Memory;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types.Memory;

// AB#746: a RecalledClaim / RecallContext survives a serialize -> deserialize ->
// serialize round-trip stably, including a populated ConflictsWith and the suspect
// flag, so recall.json on disk deserializes back to equal claims.
[TestClass]
public class RecalledClaimRoundTripTests
{
    private static JsonElement Content(string json)
        => JsonSerializer.Deserialize<JsonElement>(json, AQueenJson.Options);

    [TestMethod]
    public void RecallContext_WithClaims_RoundTripsToStableJson()
    {
        var context = new RecallContext(
        [
            new RecalledClaim(
                EventId: Ulid.New(),
                SourceRunId: Ulid.New(),
                Kind: MemoryEventKind.Decision,
                Subject: "fix the calculator",
                Content: Content("{\"result\":\"Success\"}"),
                RecordedAt: DateTimeOffset.Parse("2026-06-20T10:15:00+00:00"),
                ConflictsWith: [Ulid.New(), Ulid.New()],
                SupersededCount: 2,
                Suspect: true),
        ]);

        var firstJson = JsonSerializer.Serialize(context, AQueenJson.Options);
        var second = JsonSerializer.Deserialize<RecallContext>(firstJson, AQueenJson.Options);
        var secondJson = JsonSerializer.Serialize(second, AQueenJson.Options);

        Assert.AreEqual(firstJson, secondJson);
        Assert.IsNotNull(second);
        Assert.AreEqual(1, second.Claims.Count);
        Assert.AreEqual(2, second.Claims[0].ConflictsWith.Count);
        Assert.AreEqual(2, second.Claims[0].SupersededCount);
        Assert.IsTrue(second.Claims[0].Suspect);
    }

    [TestMethod]
    public void RecalledClaim_EmptyConflicts_RoundTripsToEmptyList()
    {
        var claim = new RecalledClaim(
            EventId: Ulid.New(),
            SourceRunId: Ulid.New(),
            Kind: MemoryEventKind.Fact,
            Subject: "schema:orders.total",
            Content: Content("{\"type\":\"decimal\"}"),
            RecordedAt: DateTimeOffset.UtcNow,
            ConflictsWith: [],
            SupersededCount: 0,
            Suspect: true);

        var json = JsonSerializer.Serialize(claim, AQueenJson.Options);
        var back = JsonSerializer.Deserialize<RecalledClaim>(json, AQueenJson.Options);

        Assert.IsNotNull(back);
        Assert.AreEqual(0, back.ConflictsWith.Count);
    }
}
