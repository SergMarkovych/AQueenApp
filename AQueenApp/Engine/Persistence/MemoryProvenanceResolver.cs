using System.Text.Json;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Memory;

namespace AQueen.App.Engine.Persistence;

// AB#747: deterministic re-resolution of recalled provenance. Ground truth for
// "chains to a real completed run" is a written outcome in the run tree for the
// claim's SourceRunId (the file WriteOutcomeAsync writes; probed via IRunOutcomeProbe
// so the outcome.json path convention lives in one place). Fail-closed per claim: any
// IO/exception while checking one claim yields an unresolved result with the exception
// type in Reason, so a poisoned or unreadable source never propagates as a throw — only
// OperationCanceledException escapes.
//
// AB#770: a run that exists is not enough. The claim must equal, exactly, the memory
// event RunModeDispatcher would write from that run: Kind and Content recomputed from
// outcome.json via OutcomeMemoryProjection, Subject equal to contract.json's Goal. That is
// all a claim records, so this verifies the claim against the run's recorded outcome
// SUMMARY — not against the ledger, and not that the outcome itself is true.
//
// AB#832: Resolved also requires outcome.json's signature to verify, so a claim cannot be
// backed by an outcome planted or rewritten in the run tree. A run recorded before AB#832
// has no signature and backs no claim.
public sealed class MemoryProvenanceResolver(IRunOutcomeProbe outcomeProbe) : IMemoryProvenanceResolver
{
    internal const string NoCompletedRunReason = "no completed run tree for source run id";
    internal const string ReconciledReason = "kind, subject and content reconcile with the source run's recorded outcome";
    internal const string RunIdMismatchReason = "source run tree records a different run id";
    internal const string NoGoalReason = "source contract has no goal";
    internal const string KindMismatchReason = "claim kind does not match the source run's outcome";
    internal const string SubjectMismatchReason = "claim subject does not match the source run's goal";
    internal const string ContentMismatchReason = "claim content does not match the source run's outcome";
    internal const string OutcomeUnverifiedReason = "source run's outcome.json is unsigned or its signature does not verify";

    private readonly IRunOutcomeProbe _outcomeProbe = outcomeProbe ?? throw new ArgumentNullException(nameof(outcomeProbe));

    public async Task<IReadOnlyList<ProvenanceCheckResult>> ResolveAsync(RecallContext recall, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recall);
        ct.ThrowIfCancellationRequested();

        var results = new List<ProvenanceCheckResult>(recall.Claims.Count);
        foreach (var claim in recall.Claims)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(await ResolveClaimAsync(claim, ct).ConfigureAwait(false));
        }

        return results;
    }

    private async Task<ProvenanceCheckResult> ResolveClaimAsync(RecalledClaim claim, CancellationToken ct)
    {
        try
        {
            if (!_outcomeProbe.HasOutcome(claim.SourceRunId))
            {
                return Result(claim, ProvenanceStatus.SourceMissing, NoCompletedRunReason);
            }

            var recorded = await _outcomeProbe.ReadOutcomeAsync(claim.SourceRunId, ct).ConfigureAwait(false);
            var contract = await _outcomeProbe.ReadContractAsync(claim.SourceRunId, ct).ConfigureAwait(false);
            var (status, reason) = Reconcile(claim, recorded.Outcome, contract);
            if (status == ProvenanceStatus.Resolved && !recorded.Verified)
            {
                // AB#832: an outcome.json that does not verify under the ledger key grants nothing.
                return Result(claim, ProvenanceStatus.ContentMismatch, OutcomeUnverifiedReason);
            }
            return Result(claim, status, reason);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // AB#776: a real run writes its tree at start, so a missing source file was deleted.
            return Result(claim, ProvenanceStatus.ContentMismatch, ex.GetType().Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result(claim, ProvenanceStatus.SourceUnreadable, ex.GetType().Name);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // AB#776: the source file exists and was read, so a parse failure or null
            // document is corruption or tampering, not an outage.
            return Result(claim, ProvenanceStatus.ContentMismatch, ex.GetType().Name);
        }
    }

    internal static (ProvenanceStatus Status, string Reason) Reconcile(
        RecalledClaim claim, Outcome outcome, ExecutionContract contract)
    {
        if (outcome.RunId != claim.SourceRunId || contract.RunId != claim.SourceRunId)
        {
            return (ProvenanceStatus.ContentMismatch, RunIdMismatchReason);
        }
        if (string.IsNullOrWhiteSpace(contract.Goal))
        {
            return (ProvenanceStatus.ContentMismatch, NoGoalReason);
        }
        if (claim.Kind != OutcomeMemoryProjection.KindFor(outcome))
        {
            return (ProvenanceStatus.ContentMismatch, KindMismatchReason);
        }
        if (!string.Equals(claim.Subject?.Trim(), contract.Goal.Trim(), StringComparison.Ordinal))
        {
            return (ProvenanceStatus.ContentMismatch, SubjectMismatchReason);
        }
        if (claim.Content.ValueKind == JsonValueKind.Undefined
            || !string.Equals(
                MemoryWriter.Canonical(claim.Content),
                MemoryWriter.Canonical(OutcomeMemoryProjection.ContentFor(outcome)),
                StringComparison.Ordinal))
        {
            return (ProvenanceStatus.ContentMismatch, ContentMismatchReason);
        }
        return (ProvenanceStatus.Resolved, ReconciledReason);
    }

    private static ProvenanceCheckResult Result(RecalledClaim claim, ProvenanceStatus status, string reason)
        => new(claim.EventId, claim.SourceRunId, status, reason);
}
