using AQueen.App.Engine.Persistence;
using AQueen.Types.Acceptance;
using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.App.Business.Run
{
    // AB#839: the acceptance decision a run serves, read the one way for
    // GET /api/runs/{id}/acceptance and for the startup reconcile of the run list's summary.
    // AB#847: an accepted decision whose seal does not verify is served for human review, never
    // as accepted. AB#880: so is an accepted decision the run row has already moved off accepted.
    // ReviewReason is the RunAcceptanceReasons value it is served for review with; null when
    // the decision is served as it reads.
    internal sealed record ServedAcceptance(AcceptanceDecision Sealed, AcceptanceAuditRecord HonouredAudit, string ReviewReason = null)
    {
        public AcceptanceDecision Decision => HonouredAudit?.Decision
            ?? (ReviewReason is null ? Sealed : Sealed with { Verdict = AcceptanceVerdict.ReviewQueue, NextAction = NextAction.EscalateHuman });

        public RunAcceptanceSummary Summary => ReviewReason is null
            ? RunAcceptanceSummary.Served(Sealed, HonouredAudit)
            : RunAcceptanceSummary.From(Decision, ReviewReason);

        // Null until the Critic decides, and never written for an APrime run. recorded is the
        // run row's summary (IRunIndex, which run code cannot write); null when none is recorded.
        public static async Task<ServedAcceptance> ReadAsync(RunStore runStore, Ulid runId, RunAcceptanceSummary recorded, CancellationToken ct)
        {
            var fromFiles = await ReadFilesAsync(runStore, runId, ct).ConfigureAwait(false);
            return Floored(fromFiles, recorded);
        }

        // AB#880: the run row is a floor. Run code can delete or rewrite files in the run tree, so
        // the files can make the served verdict worse than the row records, never better: once
        // the row holds anything but accepted, an accepted decision on disk is served for review.
        // A row that records an audit finding names the missing audit record as the reason.
        internal static ServedAcceptance Floored(ServedAcceptance fromFiles, RunAcceptanceSummary recorded)
        {
            if (fromFiles is null
                || recorded is null
                || recorded.Verdict == AcceptanceVerdict.Accepted
                || fromFiles.Decision.Verdict != AcceptanceVerdict.Accepted)
            {
                return fromFiles;
            }

            var reason = recorded.Reason is RunAcceptanceReasons.AuditFinding or RunAcceptanceReasons.AuditRecordMissing
                ? RunAcceptanceReasons.AuditRecordMissing
                : RunAcceptanceReasons.Unverified;
            return fromFiles with { ReviewReason = reason };
        }

        // AB#880: what the startup reconcile records on a row with no summary. Such a row cannot
        // vouch that an accepted lane skip was never due for its audit (a host killed mid-audit),
        // so one without a verified audit record is recorded for review, never as accepted.
        internal ServedAcceptance ForUnrecordedRow()
            => ReviewReason is null
                && HonouredAudit is null
                && Sealed.Verdict == AcceptanceVerdict.Accepted
                && AcceptanceDecisionFactory.IsSkippedByLane(Sealed.GateL2)
                    ? this with { ReviewReason = RunAcceptanceReasons.Unverified }
                    : this;

        private static async Task<ServedAcceptance> ReadFilesAsync(RunStore runStore, Ulid runId, CancellationToken ct)
        {
            var verified = await runStore.ReadVerifiedAcceptanceAsync(runId, ct).ConfigureAwait(false);
            if (verified is null)
            {
                var acceptancePath = Path.Combine(runStore.RunDirectory(runId), "acceptance.json");
                var decision = await RunArtifactReader.ReadJsonAsync<AcceptanceDecision>(acceptancePath, ct).ConfigureAwait(false);
                return decision is null
                    ? null
                    : new ServedAcceptance(
                        decision, null, decision.Verdict == AcceptanceVerdict.Accepted ? RunAcceptanceReasons.Unverified : null);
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
