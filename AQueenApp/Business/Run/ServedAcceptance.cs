using AQueen.App.Engine.Persistence;
using AQueen.Messages;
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
    // the decision is served as it reads. AB#888: LegacyUnbound marks a decision sealed in the
    // legacy, run-independent chain format, which a file in the run tree cannot tie to this run;
    // such a run serves its row's verdict (LegacyRow) when the row has one, and review otherwise.
    // LegacyReviewReason is set when the legacy decision is a lane skip without a verified audit
    // record that passed: then even an accepted row is not served as accepted.
    internal sealed record ServedAcceptance(
        AcceptanceDecision Sealed,
        AcceptanceAuditRecord HonouredAudit,
        string ReviewReason = null,
        bool LegacyUnbound = false,
        RunAcceptanceSummary LegacyRow = null,
        string LegacyReviewReason = null)
    {
        public AcceptanceDecision Decision => HonouredAudit?.Decision
            ?? (ReviewReason is not null
                ? Sealed with { Verdict = AcceptanceVerdict.ReviewQueue, NextAction = NextAction.EscalateHuman }
                : LegacyRow is { } row ? WithVerdict(Sealed, row.Verdict) : Sealed);

        public RunAcceptanceSummary Summary => ReviewReason is not null
            ? RunAcceptanceSummary.From(Decision, ReviewReason)
            : LegacyRow is { } row
                ? row.Reason == RunAcceptanceReasons.LegacyUnboundUnaudited ? row : row with { Reason = RunAcceptanceReasons.LegacyUnbound }
                : RunAcceptanceSummary.Served(Sealed, HonouredAudit);

        // Null until the Critic decides, and never written for an APrime run. recorded is the
        // run row's summary (IRunIndex, which run code cannot write); null when none is recorded.
        // AB#888: legacyGate says whether the run may take the legacy path (its row predates the
        // run-bound cutover); null allows no run.
        public static async Task<ServedAcceptance> ReadAsync(
            RunStore runStore, Ulid runId, RunAcceptanceSummary recorded, ILegacyLedgerGate legacyGate, CancellationToken ct)
        {
            var fromFiles = await ReadFilesAsync(runStore, runId, legacyGate, ct).ConfigureAwait(false);
            return fromFiles is { LegacyUnbound: true } ? fromFiles.FromRow(recorded) : Floored(fromFiles, recorded);
        }

        // AB#888: a legacy decision gains nothing from the files: with a row, the row's verdict is
        // served (with the legacy_unbound reason); without one, review. So the startup reconcile
        // never fills an empty row with accepted from a legacy chain. A row that says accepted
        // for an unaudited lane skip (the row is set before the post-hoc audit runs) is served for
        // review too, so the startup re-derive moves it there instead of leaving it accepted.
        private ServedAcceptance FromRow(RunAcceptanceSummary recorded)
            => recorded is null
                ? this with { ReviewReason = RunAcceptanceReasons.Unverified }
                : recorded.Verdict == AcceptanceVerdict.Accepted && LegacyReviewReason is { } reason
                    ? this with { ReviewReason = reason }
                    : this with { LegacyRow = recorded };

        private static AcceptanceDecision WithVerdict(AcceptanceDecision decision, AcceptanceVerdict verdict)
            => decision.Verdict == verdict
                ? decision
                : decision with
                {
                    Verdict = verdict,
                    NextAction = verdict switch
                    {
                        AcceptanceVerdict.Accepted => NextAction.EmitCompleted,
                        AcceptanceVerdict.ReviewQueue => NextAction.EscalateHuman,
                        _ => NextAction.ReturnToProducer,
                    },
                };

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

        // AB#854: a run that ended without succeeding (Failed or Stopped) cannot vouch for an
        // accepted decision, on disk or on its row, so it is served for review, never as accepted.
        // A run still in flight is not clamped: the Queen records its verdict before the run
        // completes. ForRunStatus applies this to what GET /api/runs/{id}/acceptance serves, and
        // its summary overload to the run list's verdict and its verdict filter.
        internal ServedAcceptance ForRunStatus(RunStatus runStatus)
            => ReviewReason is null && ClampsToReview(Decision.Verdict, runStatus)
                ? this with { ReviewReason = RunAcceptanceReasons.Unverified }
                : this;

        internal static RunAcceptanceSummary ForRunStatus(RunAcceptanceSummary summary, RunStatus runStatus)
            => summary is not null && ClampsToReview(summary.Verdict, runStatus)
                ? summary with { Verdict = AcceptanceVerdict.ReviewQueue, Reason = RunAcceptanceReasons.Unverified }
                : summary;

        private static bool ClampsToReview(AcceptanceVerdict verdict, RunStatus runStatus)
            => verdict == AcceptanceVerdict.Accepted && runStatus is (RunStatus.Failed or RunStatus.Stopped);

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

        // A legacy lane skip is accepted only with a verified audit record of it that found nothing.
        private static async Task<string> LegacyReviewReasonAsync(RunStore runStore, Ulid runId, AcceptanceDecision legacy, CancellationToken ct)
        {
            if (!AcceptanceDecisionFactory.IsSkippedByLane(legacy.GateL2))
            {
                return null;
            }

            var (_, audit) = await runStore.ReadAcceptanceAuditAsync(runId, ct).ConfigureAwait(false);
            if (!await runStore.VerifyAcceptanceAuditAsync(legacy, audit, ct).ConfigureAwait(false))
            {
                return RunAcceptanceReasons.LegacyUnboundUnaudited;
            }

            return audit.Finding ? RunAcceptanceReasons.AuditFinding : null;
        }

        private static async Task<ServedAcceptance> ReadFilesAsync(RunStore runStore, Ulid runId, ILegacyLedgerGate legacyGate, CancellationToken ct)
        {
            var verified = await runStore.ReadVerifiedAcceptanceAsync(runId, ct).ConfigureAwait(false);
            if (verified is null)
            {
                var legacy = await runStore.ReadLegacyUnboundAcceptanceAsync(runId, legacyGate, ct).ConfigureAwait(false);
                if (legacy is not null)
                {
                    return new ServedAcceptance(legacy, null, LegacyUnbound: true, LegacyReviewReason: await LegacyReviewReasonAsync(runStore, runId, legacy, ct).ConfigureAwait(false));
                }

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
