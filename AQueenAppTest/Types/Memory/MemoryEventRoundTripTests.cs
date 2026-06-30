using System.Text.Json;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Memory;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types.Memory;

// AB#562: a MemoryEvent (including a populated ConflictsWith) survives a serialize
// -> deserialize -> serialize round-trip stably, and MemoryEventKind serializes
// snake_case (executor_scorecard is the load-bearing multi-word case).
[TestClass]
public class MemoryEventRoundTripTests
{
    private static JsonElement Content(string json)
        => JsonSerializer.Deserialize<JsonElement>(json, AQueenJson.Options);

    [TestMethod]
    public void MemoryEvent_WithConflicts_RoundTripsToStableJson()
    {
        var evt = new MemoryEvent(
            EventId: Ulid.New(),
            SourceRunId: Ulid.New(),
            Kind: MemoryEventKind.Decision,
            Subject: "fix:operator-typo:src/Calc.cs",
            Reason: "addition was implemented as subtraction",
            Content: Content("{\"newText\":\"x + y\"}"),
            RecordedAt: DateTimeOffset.Parse("2026-06-20T10:15:00+00:00"),
            ConflictsWith: [Ulid.New(), Ulid.New()]);

        var firstJson = JsonSerializer.Serialize(evt, AQueenJson.Options);
        var second = JsonSerializer.Deserialize<MemoryEvent>(firstJson, AQueenJson.Options);
        var secondJson = JsonSerializer.Serialize(second, AQueenJson.Options);

        Assert.AreEqual(firstJson, secondJson);
        Assert.IsNotNull(second);
        Assert.AreEqual(2, second.ConflictsWith.Count);
    }

    [TestMethod]
    public void MemoryEvent_WithoutConflicts_OmitsConflictsWith()
    {
        var evt = new MemoryEvent(
            EventId: Ulid.New(),
            SourceRunId: Ulid.New(),
            Kind: MemoryEventKind.Fact,
            Subject: "schema:orders.total",
            Reason: "observed column type",
            Content: Content("{\"type\":\"decimal\"}"),
            RecordedAt: DateTimeOffset.UtcNow);

        var json = JsonSerializer.Serialize(evt, AQueenJson.Options);

        Assert.IsFalse(json.Contains("conflictsWith", StringComparison.Ordinal));
    }

    [TestMethod]
    public void MemoryEventKind_ExecutorScorecard_SerializesSnakeCase()
    {
        var evt = new MemoryEvent(
            EventId: Ulid.New(),
            SourceRunId: Ulid.New(),
            Kind: MemoryEventKind.ExecutorScorecard,
            Subject: "executor:ide-ant",
            Reason: "per-run scorecard",
            Content: Content("{\"passRate\":0.8}"),
            RecordedAt: DateTimeOffset.UtcNow);

        var json = JsonSerializer.Serialize(evt, AQueenJson.Options);

        Assert.IsTrue(json.Contains("\"kind\":\"executor_scorecard\"", StringComparison.Ordinal));
    }
}
