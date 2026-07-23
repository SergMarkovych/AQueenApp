using AQueen.Types.Memory;

namespace AQueen.App.Engine.Persistence;

// AB#747: deterministic re-resolution of recalled provenance. Ground truth for
// "chains to a real completed run" is a written outcome in the run tree for the
// claim's SourceRunId (the file WriteOutcomeAsync writes; probed via IRunOutcomeProbe
// so the outcome.json path convention lives in one place). Fail-closed per claim: any
// IO/exception while checking one claim yields Resolved=false with the exception type in
// Reason, so a poisoned or unreadable source never propagates as a throw — only
// OperationCanceledException escapes.
public sealed class MemoryProvenanceResolver(IRunOutcomeProbe outcomeProbe) : IMemoryProvenanceResolver
{
    internal const string NoCompletedRunReason = "no completed run tree for source run id";

    private readonly IRunOutcomeProbe _outcomeProbe = outcomeProbe ?? throw new ArgumentNullException(nameof(outcomeProbe));

    public Task<IReadOnlyList<ProvenanceCheckResult>> ResolveAsync(RecallContext recall, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recall);
        ct.ThrowIfCancellationRequested();

        var results = new List<ProvenanceCheckResult>(recall.Claims.Count);
        foreach (var claim in recall.Claims)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(Resolve(claim));
        }

        return Task.FromResult<IReadOnlyList<ProvenanceCheckResult>>(results);
    }

    private ProvenanceCheckResult Resolve(RecalledClaim claim)
    {
        try
        {
            var resolved = _outcomeProbe.HasOutcome(claim.SourceRunId);
            return new ProvenanceCheckResult(
                claim.EventId,
                claim.SourceRunId,
                resolved,
                resolved ? "chains to a completed run tree" : NoCompletedRunReason);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ProvenanceCheckResult(claim.EventId, claim.SourceRunId, Resolved: false, ex.GetType().Name);
        }
    }
}
