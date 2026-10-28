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
    // AB#847: rebuilt from the run tree on start, without the rubric evidence or memory
    // provenance the run was decided on (neither is persisted), so its audit never passes.
    public bool Rederived { get; init; }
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
    ILogger<LightLaneAuditQueue> logger) : ILightLaneAuditQueue
{
    internal const int Capacity = 256;

    internal const string OwnerHintOnlyReason = "owner-hint-only";

    private const string SampleDomain = "aqueen-light-lane-audit-sample-v1";

    private readonly double _sampleRate = (policy ?? throw new ArgumentNullException(nameof(policy))).Value.SampleRate;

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
    // is rebuilt from its run tree and queued. The rebuilt request carries no rubric
    // evidence or provenance (neither is persisted), so its audit cannot pass the run (AB#847).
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

        return await IsSampledAsync(signer, runId, _sampleRate, ct).ConfigureAwait(false);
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
        if (!runStore.HasOutcome(runId))
        {
            return null;
        }
        // AB#847: only a verified outcome's Lane can rule a run out. One that does not verify
        // falls through to the sealed decision, which says whether L2 was skipped by lane.
        var (outcome, outcomeVerified) = await runStore.ReadOutcomeWithVerificationAsync(runId, ct).ConfigureAwait(false);
        if (outcomeVerified && outcome.Lane != GovernanceLane.Light)
        {
            return null;
        }
        if (!outcomeVerified)
        {
            logger.LogWarning("Run {RunId} has an outcome.json that does not verify; its Lane is not trusted.", runId);
        }

        var decision = await runStore.ReadVerifiedAcceptanceAsync(runId, ct).ConfigureAwait(false);
        if (decision is null)
        {
            logger.LogWarning("Light run {RunId} has no verifiable sealed acceptance decision; no audit is derived.", runId);
            return null;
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
            return null;
        }

        var contract = await runStore.ReadContractAsync(runId, ct).ConfigureAwait(false);
        if (!exists && outcomeVerified && !await IsDueAsync(runId, contract, ct).ConfigureAwait(false))
        {
            return null;
        }

        // The Queen judged the Ant's steps only; the compiler's step-0 control-plane events are
        // dropped so the rebuilt evidence (logs ref) matches the bundle the run sealed.
        var ledger = ControlPlaneLedger.ExecutionSteps(await runStore.ReadLedgerAsync(runId, ct).ConfigureAwait(false));
        var diff = await runStore.ReadDiffSnapshotAsync(runId, ct).ConfigureAwait(false);
        var (evidence, _) = AQueen.App.Engine.Deliberation.Queen.BuildEvidenceBundle(runId, contract, diff, ledger, decision.CreatedAt);
        return new LightLaneAuditRequest(
            runId, contract, ledger, outcome.Result, outcome.SuccessCriteria, diff,
            new AcceptanceInputs(evidence, decision.FalseCompletionGuard.EvidencePresent, decision.Attempt, decision.MaxAttempts),
            null, outcome.MemoryUnavailableReason, null, decision)
        {
            Rederived = true,
        };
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
        var version = _policyVersion + AuditPolicySuffix;
        var superseding = tampered || request.Rederived
            ? AcceptanceDecisionFactory.SupersedeForReview(request.Decision, gateL2, version, auditedAt)
            : AcceptanceDecisionFactory.SupersedeOnAudit(request.Decision, gateL2, version, auditedAt);
        var record = new AcceptanceAuditRecord(
            AuditsDecisionId: request.Decision.DecisionId,
            AuditsLedgerEventRef: request.Decision.LedgerEventRef,
            GateL2: gateL2,
            Finding: superseding is not null,
            AuditedAt: auditedAt,
            Decision: superseding,
            Tampered: tampered);

        // AB#839: a superseding record changes the verdict the run API serves only once it
        // verifies against the sealed decision, so the run row is cleared first and then set
        // to whichever verdict the API will serve.
        if (superseding is not null)
        {
            acceptance.Clear(request.RunId);
        }

        var sealedRecord = await runStore.WriteAcceptanceAuditAsync(request.RunId, record, ct, replaceUnverified: tampered)
            .ConfigureAwait(false);
        if (superseding is not null)
        {
            var honoured = await runStore.VerifyAcceptanceAuditAsync(request.Decision, sealedRecord, ct).ConfigureAwait(false);
            acceptance.Record(request.RunId, RunAcceptanceSummary.Served(request.Decision, honoured ? sealedRecord : null));
        }

        if (tampered)
        {
            logger.LogWarning(
                "Run {RunId} had an unverifiable acceptance-audit.json before its audit (tampering); acceptance moves to the review queue.",
                request.RunId);
        }
        else if (request.Rederived && gateL2.Status != GateL2Status.Fail)
        {
            logger.LogWarning(
                "Re-derived Light-lane audit on run {RunId} judged without its rubric evidence or provenance; acceptance moves to the review queue.",
                request.RunId);
        }
        else if (sealedRecord.Finding)
        {
            logger.LogWarning(
                "Light-lane audit finding on run {RunId}: L2 {Status} on an L1 pass; acceptance moves to the review queue.",
                request.RunId, gateL2.Status);
        }
        return sealedRecord;
    }
}
