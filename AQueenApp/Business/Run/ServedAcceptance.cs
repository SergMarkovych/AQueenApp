using AQueen.App.Engine.Persistence;
using AQueen.Types.Acceptance;
using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.App.Business.Run
{
    // AB#839: the acceptance decision a run serves, read the one way for
    // GET /api/runs/{id}/acceptance and for the startup reconcile of the run list's summary.
    // AB#847: Unverified marks an accepted decision whose seal does not verify; it is served
    // for human review, never as accepted.
    internal sealed record ServedAcceptance(AcceptanceDecision Sealed, AcceptanceAuditRecord HonouredAudit, bool Unverified = false)
    {
        public AcceptanceDecision Decision => HonouredAudit?.Decision
            ?? (Unverified ? Sealed with { Verdict = AcceptanceVerdict.ReviewQueue, NextAction = NextAction.EscalateHuman } : Sealed);

        public RunAcceptanceSummary Summary => Unverified
            ? RunAcceptanceSummary.From(Decision, RunAcceptanceReasons.Unverified)
            : RunAcceptanceSummary.Served(Sealed, HonouredAudit);

        // Null until the Critic decides, and never written for an APrime run.
        public static async Task<ServedAcceptance> ReadAsync(RunStore runStore, Ulid runId, CancellationToken ct)
        {
            var verified = await runStore.ReadVerifiedAcceptanceAsync(runId, ct).ConfigureAwait(false);
            if (verified is null)
            {
                var acceptancePath = Path.Combine(runStore.RunDirectory(runId), "acceptance.json");
                var decision = await RunArtifactReader.ReadJsonAsync<AcceptanceDecision>(acceptancePath, ct).ConfigureAwait(false);
                return decision is null
                    ? null
                    : new ServedAcceptance(decision, null, Unverified: decision.Verdict == AcceptanceVerdict.Accepted);
            }

            // ADR-0023 D5: a Light-lane audit finding supersedes the sealed decision (which
            // stays on disk untouched), so the run reads as awaiting human review. Run code can
            // write into the run tree, so the record is honoured only on a Light run, only when
            // it is chained to this sealed decision, and only as a ReviewQueue verdict. AB#847:
            // "a Light run" is the verified decision's L2 lane skip, never outcome.json's Lane.
            if (AcceptanceDecisionFactory.IsSkippedByLane(verified.GateL2))
            {
                var (_, audit) = await runStore.ReadAcceptanceAuditAsync(runId, ct).ConfigureAwait(false);
                if (audit?.Decision is { Verdict: AcceptanceVerdict.ReviewQueue }
                    && await runStore.VerifyAcceptanceAuditAsync(verified, audit, ct).ConfigureAwait(false))
                {
                    return new ServedAcceptance(verified, audit);
                }
            }

            return new ServedAcceptance(verified, null);
        }
    }
}
