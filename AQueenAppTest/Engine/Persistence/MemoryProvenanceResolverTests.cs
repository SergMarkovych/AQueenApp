using System.Text.Json;
using AQueen.App.Engine.Persistence;
using AQueen.Types;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Memory;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine.Persistence;

// AB#747: the resolver re-resolves each recalled claim's SourceRunId against the run
// store's ground truth (a written outcome). Deterministic, fail-closed per claim. Real
// RunStore + temp dirs, no mocks.
[TestClass]
public class MemoryProvenanceResolverTests
{
    private string _root;

    [TestInitialize]
    public void Setup()
        => _root = Path.Combine(Path.GetTempPath(), $"aqueen-provenance-{Guid.NewGuid():N}");

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private RunStore Store() => new(_root);

    private static RecalledClaim Claim(Ulid sourceRunId) => new(
        EventId: Ulid.New(),
        SourceRunId: sourceRunId,
        Kind: MemoryEventKind.Decision,
        Subject: "goal",
        Content: JsonSerializer.Deserialize<JsonElement>("{\"v\":1}", AQueenJson.Options),
        RecordedAt: DateTimeOffset.UtcNow,
        ConflictsWith: [],
        SupersededCount: 0,
        Suspect: true);

    private static Outcome MinimalOutcome(Ulid runId) => new(
        RunId: runId,
        ContractId: Ulid.New(),
        TaskId: Ulid.New(),
        Result: OutcomeResult.Success,
        TotalSteps: 1,
        TotalDurationMs: 1,
        TotalUsage: new ModelUsage(1, 1, 0, 0, new Money("USD", "0.000001")),
        SuccessCriteria: [],
        CriticVerdict: CriticVerdict.Pass,
        CriticNotes: "ok",
        FailureHandling: null,
        SemanticGrade: null,
        SemanticGradeNotes: null,
        Escalated: false,
        Escalation: null);

    [TestMethod]
    public async Task ResolveAsync_SourceRunHasWrittenOutcome_ResolvedTrue()
    {
        var store = Store();
        var sourceRunId = Ulid.New();
        await store.WriteOutcomeAsync(MinimalOutcome(sourceRunId), CancellationToken.None);
        var resolver = new MemoryProvenanceResolver(store);

        var results = await resolver.ResolveAsync(new RecallContext([Claim(sourceRunId)]), CancellationToken.None);

        Assert.AreEqual(1, results.Count);
        Assert.IsTrue(results[0].Resolved);
        Assert.AreEqual(sourceRunId, results[0].SourceRunId);
    }

    [TestMethod]
    public async Task ResolveAsync_ForgedSourceRunId_UnresolvedWithNoCompletedRunReason()
    {
        var store = Store();
        // A ULID that never produced a run tree — the poisoned/forged label case.
        var resolver = new MemoryProvenanceResolver(store);

        var results = await resolver.ResolveAsync(new RecallContext([Claim(Ulid.New())]), CancellationToken.None);

        Assert.AreEqual(1, results.Count);
        Assert.IsFalse(results[0].Resolved);
        Assert.AreEqual(MemoryProvenanceResolver.NoCompletedRunReason, results[0].Reason);
    }

    [TestMethod]
    public async Task ResolveAsync_RunTreeExistsButNoOutcome_Unresolved()
    {
        var store = Store();
        var sourceRunId = Ulid.New();
        // Materialize a run directory WITHOUT an outcome: a written contract but no
        // WriteOutcomeAsync. HasOutcome probes outcome.json specifically, so this is
        // an incomplete run and must not resolve.
        Directory.CreateDirectory(store.RunDirectory(sourceRunId));
        var resolver = new MemoryProvenanceResolver(store);

        var results = await resolver.ResolveAsync(new RecallContext([Claim(sourceRunId)]), CancellationToken.None);

        Assert.AreEqual(1, results.Count);
        Assert.IsFalse(results[0].Resolved);
        Assert.AreEqual(MemoryProvenanceResolver.NoCompletedRunReason, results[0].Reason);
    }

    [TestMethod]
    public async Task ResolveAsync_MixedList_ReturnsPerClaimResultsInInputOrder()
    {
        var store = Store();
        var realRunId = Ulid.New();
        var forgedRunId = Ulid.New();
        await store.WriteOutcomeAsync(MinimalOutcome(realRunId), CancellationToken.None);
        var resolver = new MemoryProvenanceResolver(store);

        var forgedClaim = Claim(forgedRunId);
        var realClaim = Claim(realRunId);

        var results = await resolver.ResolveAsync(
            new RecallContext([forgedClaim, realClaim]), CancellationToken.None);

        Assert.AreEqual(2, results.Count);
        // Input order is preserved: forged first, real second.
        Assert.AreEqual(forgedClaim.EventId, results[0].EventId);
        Assert.IsFalse(results[0].Resolved);
        Assert.AreEqual(realClaim.EventId, results[1].EventId);
        Assert.IsTrue(results[1].Resolved);
    }

    [TestMethod]
    public async Task ResolveAsync_PreCancelledToken_ThrowsOperationCanceled()
    {
        var store = Store();
        await store.WriteOutcomeAsync(MinimalOutcome(Ulid.New()), CancellationToken.None);
        var resolver = new MemoryProvenanceResolver(store);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => resolver.ResolveAsync(new RecallContext([Claim(Ulid.New())]), cts.Token));
    }
}
