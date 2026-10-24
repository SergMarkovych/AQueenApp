using AQueen.App.Engine.Persistence;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.App.Business.Run
{
    // AB#839: the acceptance decision a run serves, read the one way for
    // GET /api/runs/{id}/acceptance and for the startup reconcile of the run list's summary.
    internal sealed record ServedAcceptance(AcceptanceDecision Sealed, AcceptanceAuditRecord HonouredAudit)
    {
        public AcceptanceDecision Decision => HonouredAudit?.Decision ?? Sealed;

        public RunAcceptanceSummary Summary => RunAcceptanceSummary.Served(Sealed, HonouredAudit);

        // Null until the Critic decides, and never written for an APrime run.
        public static async Task<ServedAcceptance> ReadAsync(RunStore runStore, Ulid runId, CancellationToken ct)
        {
            var acceptancePath = Path.Combine(runStore.RunDirectory(runId), "acceptance.json");
            var decision = await RunArtifactReader.ReadJsonAsync<AcceptanceDecision>(acceptancePath, ct).ConfigureAwait(false);
            if (decision is null)
            {
                return null;
            }

            // ADR-0023 D5: a Light-lane audit finding supersedes the sealed decision (which
            // stays on disk untouched), so the run reads as awaiting human review. Run code can
            // write into the run tree, so the record is honoured only on a Light run, only when
            // it is chained to this sealed decision, and only as a ReviewQueue verdict.
            var outcomePath = Path.Combine(runStore.RunDirectory(runId), "outcome.json");
            var outcome = await RunArtifactReader.ReadJsonAsync<Outcome>(outcomePath, ct).ConfigureAwait(false);
            if (outcome?.Lane == GovernanceLane.Light)
            {
                var (_, audit) = await runStore.ReadAcceptanceAuditAsync(runId, ct).ConfigureAwait(false);
                if (audit?.Decision is { Verdict: AcceptanceVerdict.ReviewQueue }
                    && await runStore.VerifyAcceptanceAuditAsync(decision, audit, ct).ConfigureAwait(false))
                {
                    return new ServedAcceptance(decision, audit);
                }
            }

            return new ServedAcceptance(decision, null);
        }
    }
}
