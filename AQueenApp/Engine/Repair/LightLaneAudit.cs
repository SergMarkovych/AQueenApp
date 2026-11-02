using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AQueen.App.Engine.Persistence;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Memory;
using AQueen.Types.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Repair;

// ADR-0023 D5: everything the full L2 judge needs to audit one accepted Light-lane run,
// captured in memory at decision time, so the audit judges exactly what the run was
// decided on and never re-reads a working dir that may have moved on.
public sealed record LightLaneAuditRequest(
    Ulid RunId,
    ExecutionContract Contract,
    IReadOnlyList<ExecutionLedgerEntry> Ledger,
    OutcomeResult RunResult,
    IReadOnlyList<CriterionResult> SuccessCriteria,
    DiffSnapshot Diff,
    AcceptanceInputs Acceptance,
    IReadOnlyList<ProvenanceCheckResult>? Provenance,
    string? MemoryUnavailableReason,
    RubricEvidence? RubricEvidence,
    AcceptanceDecision Decision)
{
    // AB#847: set when the request is rebuilt from the run tree on start, without the rubric
    // evidence or memory provenance the run was decided on (neither is persisted): its audit
    // never passes, and the superseding decision names this reason.
    public string? ReviewReason { get; init; }
}

// ADR-0023 D5: the post-hoc audit sample. TrySubmitAsync runs on the run's path: it samples
// and enqueues; the judge runs later on LightLaneAuditService, off the critical path. force
// bypasses the sample (tampering). Nothing is written to the run tree here, so no file there
// tells run code whether it was sampled; durability comes from RederiveAsync on start.
public interface ILightLaneAuditQueue
{
    // True when the audit was queued.
    Task<bool> TrySubmitAsync(LightLaneAuditRequest request, bool force, CancellationToken ct);
}

// Singleton. The sample is keyed by the server secret: an HMAC under the ledger key with a
// domain label of its own. Bounded so a stalled judge cannot grow memory without limit; a
// request that does not fit is re-derived on the next start. Owner decision 2026-10-27: a
// Light run whose Low nothing but the owner hint supports is due every time; the keyed sample
// applies only to a corroborated Low.
public sealed class LightLaneAuditQueue(
    IOptions<AcceptancePolicy> policy,
    ILedgerChainSigner signer,
    RunStore runStore,
    IRunAcceptanceRecorder acceptance,
    ILowRiskCorroboration corroboration,
    ILogger<LightLaneAuditQueue> logger,
    ILegacyLedgerGate legacyGate = null) : ILightLaneAuditQueue
{
    internal const int Capacity = 256;

    internal const string OwnerHintOnlyReason = "owner-hint-only";

    private const string SampleDomain = "aqueen-light-lane-audit-sample-v1";

    private readonly AcceptancePolicy _policy = (policy ?? throw new ArgumentNullException(nameof(policy))).Value;

    private readonly Channel<LightLaneAuditRequest> _channel = Channel.CreateBounded<LightLaneAuditRequest>(
        new BoundedChannelOptions(Capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    public async Task<bool> TrySubmitAsync(LightLaneAuditRequest request, bool force, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!force
            && (request.Decision.Verdict != AcceptanceVerdict.Accepted
                || !await IsDueAsync(request.RunId, request.Contract, ct).ConfigureAwait(false)))
        {
            return false;
        }

        if (!_channel.Writer.TryWrite(request))
        {
            logger.LogWarning("Light-lane audit queue is full; run {RunId} is re-derived on the next start.", request.RunId);
            return false;
        }

        logger.LogInformation("Run {RunId} queued for the post-hoc Light-lane audit (forced: {Forced}).", request.RunId, force);
        return true;
    }

    // Startup: no marker is trusted. For every finished Light run whose sealed decision
    // verifies and is an accepted lane skip, and that has no verified audit record, IsDueAsync
    // is recomputed; a due run, or one with an unverifiable audit file (planted) or outcome.json,
    // is rebuilt from its run tree and queued; one whose outcome.json (AB#880: or any other
    // evidence) cannot be read is superseded into ReviewQueue here, without the judge. The
    // rebuilt request carries no rubric evidence or provenance (neither is persisted), so its
    // audit cannot pass the run (AB#847).
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "One unreadable run must not stop the scan of the others; it is logged.")]
    public async Task<int> RederiveAsync(CancellationToken ct)
    {
        var queued = 0;
        foreach (var runId in runStore.RunIds())
        {
            try
            {
                var request = await RederiveOneAsync(runId, ct).ConfigureAwait(false);
                if (request is null)
                {
                    continue;
                }
                if (!_channel.Writer.TryWrite(request))
                {
                    logger.LogWarning("Light-lane audit queue is full during the startup scan; the rest wait for the next start.");
                    break;
                }
                queued++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Re-deriving the Light-lane audit for run {RunId} failed.", runId);
            }
        }
        return queued;
    }

    public IAsyncEnumerable<LightLaneAuditRequest> DequeueAllAsync(CancellationToken ct)
        => _channel.Reader.ReadAllAsync(ct);

    // Tests drain the queue one audit at a time without the hosted loop.
    internal bool TryDequeue(out LightLaneAuditRequest request) => _channel.Reader.TryRead(out request);

    // Whether an accepted, lane-skipped Light run is due for the audit. The reason is logged
    // only; the signed audit record is unchanged.
    internal async Task<bool> IsDueAsync(Ulid runId, ExecutionContract contract, CancellationToken ct)
    {
        if (!await corroboration.IsCorroboratedAsync(runId, contract, ct).ConfigureAwait(false))
        {
            logger.LogInformation(
                "Run {RunId} is due for the Light-lane audit without sampling (reason: {AuditReason}).", runId, OwnerHintOnlyReason);
            return true;
        }

        return await IsSampledAsync(signer, runId, _policy.SampleRate, ct).ConfigureAwait(false);
    }

    internal static async Task<bool> IsSampledAsync(ILedgerChainSigner signer, Ulid runId, double rate, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(signer);
        if (!(rate > 0))
        {
            return false;
        }
        if (rate >= 1)
        {
            return true;
        }

        var mac = await signer.SignAsync(SampleDomain, Encoding.UTF8.GetBytes(runId.Value), ct).ConfigureAwait(false);
        var bucket = uint.Parse(mac.AsSpan(0, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return bucket / 4294967296.0 < rate;
    }

    private async Task<LightLaneAuditRequest?> RederiveOneAsync(Ulid runId, CancellationToken ct)
    {
        // AB#847: the Queen writes outcome.json before it seals acceptance.json, so a run with a
        // sealed decision has finished, and one without is mid-flight or was never decided.
        // outcome.json is not the gate: deleting it must not skip the audit.
        if (!File.Exists(Path.Combine(runStore.RunDirectory(runId), "acceptance.json")))
        {
            // The Queen records the row's verdict only after sealing acceptance.json, so a row
            // with a verdict and no file means the file was deleted: the row moves to review.
            if (acceptance.Recorded(runId) is not null)
            {
                logger.LogError("Run {RunId} has a recorded acceptance verdict but no acceptance.json; it is served for human review.", runId);
                await RecordServedAsync(runId, ct).ConfigureAwait(false);
            }
            return null;
        }

        var decision = await runStore.ReadVerifiedAcceptanceAsync(runId, ct).ConfigureAwait(false);
        if (decision is null)
        {
            // No verified decision leaves nothing to anchor an audit record to (ADR-0023 D5); the
            // run row follows what the run API serves for it, never a stale "accepted". AB#888: a
            // decision sealed in the legacy, run-unbound format is not audited either; the run
            // serves its row's verdict.
            var served = await RecordServedAsync(runId, ct).ConfigureAwait(false);
            if (served is { LegacyUnbound: true })
            {
                logger.LogInformation(
                    "Run {RunId} has an acceptance decision sealed before run binding (legacy-unbound); no audit is derived and it serves its recorded verdict.",
                    runId);
            }
            else
            {
                logger.LogError(
                    "Run {RunId} has a sealed acceptance decision that does not verify; no audit is derived and it is served for human review.",
                    runId);
            }

            return null;
        }

        // Only a verified outcome's Lane can rule a run out. One that does not verify, is
        // missing, or cannot be read falls through to the sealed decision, which says whether
        // L2 was skipped by lane.
        var read = await runStore.TryReadOutcomeAsync(runId, ct).ConfigureAwait(false);
        if (read is { Verified: true } && read.Outcome.Lane != GovernanceLane.Light)
        {
            return null;
        }
        var outcomeMissing = read is null && !runStore.HasOutcome(runId);
        if (read is null)
        {
            logger.LogWarning(
                "Run {RunId} has an outcome.json that is {OutcomeState}; its sealed decision decides the audit.",
                runId, outcomeMissing ? "missing" : "unreadable");
        }
        else if (!read.Verified)
        {
            logger.LogWarning("Run {RunId} has an outcome.json that does not verify; its Lane is not trusted.", runId);
        }

        var (exists, existing) = await runStore.ReadAcceptanceAuditAsync(runId, ct).ConfigureAwait(false);
        if (exists && await runStore.VerifyAcceptanceAuditAsync(decision, existing, ct).ConfigureAwait(false))
        {
            // AB#839: the audit ran, but the host may have died before the run row was set.
            acceptance.Record(runId, RunAcceptanceSummary.Served(decision, existing));
            return null;
        }

        if (!exists
            && (decision.Verdict != AcceptanceVerdict.Accepted || !AcceptanceDecisionFactory.IsSkippedByLane(decision.GateL2)))
        {
            if (read is not { Verified: true })
            {
                logger.LogWarning("Run {RunId}: its sealed decision is not an accepted lane skip, so no Light-lane audit is due.", runId);
            }
            return null;
        }

        if (read is null)
        {
            var reason = outcomeMissing ? LightLaneAuditor.OutcomeMissingReason : LightLaneAuditor.OutcomeUnreadableReason;
            await SupersedeUnreadableOutcomeAsync(runId, decision, reason, tampered: exists, ct).ConfigureAwait(false);
            return null;
        }

        // AB#880: deleting or corrupting what the request is rebuilt from (contract, ledger, diff)
        // is no way around the audit either: an accepted lane skip whose request cannot be
        // rebuilt is superseded into ReviewQueue without the judge, as an unreadable outcome is.
        // Only the rebuild is guarded: a verified audit record has returned above, so an audit
        // file that exists here does not verify (tampered).
        try
        {
            return await RebuildRequestAsync(runId, decision, read, exists, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException
            && decision.Verdict == AcceptanceVerdict.Accepted
            && AcceptanceDecisionFactory.IsSkippedByLane(decision.GateL2))
        {
            logger.LogError(ex, "Run {RunId}: its Light-lane audit cannot be rebuilt from the run tree; it is served for human review.", runId);
            await SupersedeUnreadableOutcomeAsync(runId, decision, LightLaneAuditor.EvidenceUnreadableReason, tampered: exists, ct).ConfigureAwait(false);
            return null;
        }
    }

    private async Task<LightLaneAuditRequest?> RebuildRequestAsync(
        Ulid runId, AcceptanceDecision decision, OutcomeReadResult read, bool exists, CancellationToken ct)
    {
        var contract = await runStore.ReadContractAsync(runId, ct).ConfigureAwait(false);
        if (!exists && read.Verified && !await IsDueAsync(runId, contract, ct).ConfigureAwait(false))
        {
            return null;
        }

        // The Queen judged the Ant's steps only; the compiler's step-0 control-plane events are
        // dropped so the rebuilt evidence (logs ref) matches the bundle the run sealed.
        var outcome = read.Outcome;
        var ledger = ControlPlaneLedger.ExecutionSteps(await runStore.ReadLedgerAsync(runId, ct).ConfigureAwait(false));
        var diff = await runStore.ReadDiffSnapshotAsync(runId, ct).ConfigureAwait(false);
        var (evidence, _) = AQueen.App.Engine.Deliberation.Queen.BuildEvidenceBundle(runId, contract, diff, ledger, decision.CreatedAt);
        return new LightLaneAuditRequest(
            runId, contract, ledger, outcome.Result, outcome.SuccessCriteria, diff,
            new AcceptanceInputs(evidence, decision.FalseCompletionGuard.EvidencePresent, decision.Attempt, decision.MaxAttempts),
            null, outcome.MemoryUnavailableReason, null, decision)
        {
            ReviewReason = read.Verified ? LightLaneAuditor.RederivedReason : LightLaneAuditor.OutcomeUnverifiedReason,
        };
    }

    // AB#847: an accepted lane skip whose outcome.json cannot be read leaves the judge nothing
    // to judge, so it is not judged: the sealed decision is superseded into ReviewQueue with L2
    // recorded as the lane skip it was. Corrupting outcome.json is no way around the audit.
    private async Task SupersedeUnreadableOutcomeAsync(
        Ulid runId, AcceptanceDecision decision, string reason, bool tampered, CancellationToken ct)
    {
        var auditedAt = DateTimeOffset.UtcNow;
        var version = LightLaneAuditor.ReviewPolicyVersion(_policy.Version, reason);
        var superseding = AcceptanceDecisionFactory.SupersedeForReview(decision, decision.GateL2, version, auditedAt);
        await LightLaneAuditor.SealAsync(runStore, acceptance, runId, decision, decision.GateL2, superseding, tampered, auditedAt, ct)
            .ConfigureAwait(false);
        logger.LogWarning("Run {RunId}: {AuditReason}; human review. Acceptance moves to the review queue.", runId, reason);
    }

    // AB#847: the run row set to what GET /api/runs/{id}/acceptance serves; an acceptance.json
    // that no longer parses (or is gone) reads as awaiting review, never as accepted. AB#888:
    // not written when the row already holds it (every start re-derives a legacy run).
    private async Task<AQueen.App.Business.Run.ServedAcceptance?> RecordServedAsync(Ulid runId, CancellationToken ct)
    {
        AQueen.App.Business.Run.ServedAcceptance? served;
        try
        {
            served = await AQueen.App.Business.Run.ServedAcceptance.ReadAsync(runStore, runId, acceptance.Recorded(runId), legacyGate, ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            served = null;
        }
        var summary = served?.Summary ?? new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.Unverified, EvidencePresent: false);
        if (!summary.Equals(acceptance.Recorded(runId)))
        {
            acceptance.Record(runId, summary);
        }

        return served;
    }
}

public interface ILightLaneAuditor
{
    Task<AcceptanceAuditRecord> AuditAsync(LightLaneAuditRequest request, CancellationToken ct);
}

// Scoped, like the Critic it drives. Runs the full L2 judge over the captured inputs and
// writes acceptance-audit.json. A finding (L2 fail on the L1 pass) carries a superseding
// ReviewQueue decision. An audit file already in place that does not verify was planted by
// run code: that is tampering, recorded and superseded into ReviewQueue, never swallowed. A
// re-derived request judges without its rubric evidence or provenance, so whatever it scores
// it is superseded into ReviewQueue for a human (AB#847); its L2 fail is still a finding. An
// audit file that verifies means this audit already ran (a restart after the write). The sealed
// acceptance.json is never rewritten.
public sealed class LightLaneAuditor(
    Critic critic,
    RunStore runStore,
    IRunAcceptanceRecorder acceptance,
    IOptions<AcceptancePolicy> policy,
    ILogger<LightLaneAuditor> logger) : ILightLaneAuditor
{
    internal const string AuditPolicySuffix = "+audit";

    // AB#847: why a superseding decision is in the review queue, after AuditPolicySuffix and a
    // colon, as the lane fallback reason follows the Light policy version.
    internal const string RederivedReason = "rederived";

    internal const string OutcomeUnverifiedReason = "outcome-unverified";

    internal const string OutcomeUnreadableReason = "outcome-unreadable";

    internal const string OutcomeMissingReason = "outcome-missing";

    // AB#880: the contract, ledger or diff a re-derived request is rebuilt from cannot be read.
    internal const string EvidenceUnreadableReason = "evidence-unreadable";

    private readonly string _policyVersion = (policy ?? throw new ArgumentNullException(nameof(policy))).Value.Version;

    public async Task<AcceptanceAuditRecord> AuditAsync(LightLaneAuditRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var (exists, existing) = await runStore.ReadAcceptanceAuditAsync(request.RunId, ct).ConfigureAwait(false);
        if (exists && await runStore.VerifyAcceptanceAuditAsync(request.Decision, existing, ct).ConfigureAwait(false))
        {
            // AB#839: the audit ran, but the host may have died before the run row was set.
            acceptance.Record(request.RunId, RunAcceptanceSummary.Served(request.Decision, existing));
            return existing!;
        }
        var tampered = exists;

        var gateL2 = await critic.AuditAsync(
            request.Contract, request.Ledger, request.RunResult, request.SuccessCriteria, request.Diff,
            request.Acceptance, request.Provenance, request.MemoryUnavailableReason, request.RubricEvidence, ct)
            .ConfigureAwait(false);

        var auditedAt = DateTimeOffset.UtcNow;
        var version = ReviewPolicyVersion(_policyVersion, request.ReviewReason);
        var superseding = tampered || request.ReviewReason is not null
            ? AcceptanceDecisionFactory.SupersedeForReview(request.Decision, gateL2, version, auditedAt)
            : AcceptanceDecisionFactory.SupersedeOnAudit(request.Decision, gateL2, version, auditedAt);
        var sealedRecord = await SealAsync(runStore, acceptance, request.RunId, request.Decision, gateL2, superseding, tampered, auditedAt, ct)
            .ConfigureAwait(false);

        if (tampered)
        {
            logger.LogWarning(
                "Run {RunId} had an unverifiable acceptance-audit.json before its audit (tampering); acceptance moves to the review queue.",
                request.RunId);
        }
        else if (request.ReviewReason is { } reason && gateL2.Status != GateL2Status.Fail)
        {
            logger.LogWarning(
                "Re-derived Light-lane audit on run {RunId} ({AuditReason}) judged without its rubric evidence or provenance; acceptance moves to the review queue.",
                request.RunId, reason);
        }
        else if (sealedRecord.Finding)
        {
            logger.LogWarning(
                "Light-lane audit finding on run {RunId}: L2 {Status} on an L1 pass; acceptance moves to the review queue.",
                request.RunId, gateL2.Status);
        }
        return sealedRecord;
    }

    internal static string ReviewPolicyVersion(string policyVersion, string? reason)
        => reason is null ? policyVersion + AuditPolicySuffix : policyVersion + AuditPolicySuffix + ":" + reason;

    // Writes the audit record against the sealed decision it audits. AB#839: a superseding
    // record changes the verdict the run API serves only once it verifies against the sealed
    // decision, so the row is set afterwards to whichever verdict the API serves. AB#880: the
    // row moves to review before the write, never to empty: a host killed in between leaves it
    // in review (the run API never serves better than the row), not for the startup reconcile
    // to refill from the accepted decision on disk.
    internal static async Task<AcceptanceAuditRecord> SealAsync(
        RunStore runStore,
        IRunAcceptanceRecorder acceptance,
        Ulid runId,
        AcceptanceDecision decision,
        GateL2Result gateL2,
        AcceptanceDecision? superseding,
        bool tampered,
        DateTimeOffset auditedAt,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runStore);
        ArgumentNullException.ThrowIfNull(acceptance);
        ArgumentNullException.ThrowIfNull(decision);
        var record = new AcceptanceAuditRecord(
            AuditsDecisionId: decision.DecisionId,
            AuditsLedgerEventRef: decision.LedgerEventRef,
            GateL2: gateL2,
            Finding: superseding is not null,
            AuditedAt: auditedAt,
            Decision: superseding,
            Tampered: tampered);

        if (superseding is not null)
        {
            acceptance.Record(runId, RunAcceptanceSummary.From(superseding, RunAcceptanceReasons.AuditFinding));
        }

        var sealedRecord = await runStore.WriteAcceptanceAuditAsync(runId, record, ct, replaceUnverified: tampered)
            .ConfigureAwait(false);
        if (superseding is not null)
        {
            var honoured = await runStore.VerifyAcceptanceAuditAsync(decision, sealedRecord, ct).ConfigureAwait(false);
            acceptance.Record(runId, RunAcceptanceSummary.Served(decision, honoured ? sealedRecord : null));
        }
        return sealedRecord;
    }
}
