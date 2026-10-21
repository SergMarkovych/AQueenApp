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
    AcceptanceDecision Decision);

// ADR-0023 D5: the post-hoc audit sample. TrySubmitAsync runs on the run's path: it samples,
// persists a signed pending marker next to the run, and enqueues; the judge runs later on
// LightLaneAuditService, off the critical path. force bypasses the sample (tampering).
public interface ILightLaneAuditQueue
{
    // True when the audit was persisted and queued.
    Task<bool> TrySubmitAsync(LightLaneAuditRequest request, bool force, CancellationToken ct);
}

// Singleton. The sample is keyed by the server secret: an HMAC under the ledger key with a
// domain label of its own, so run code cannot compute whether its run will be audited.
// Bounded so a stalled judge cannot grow memory without limit; a request that does not fit
// keeps its pending marker and is restored on the next start.
public sealed class LightLaneAuditQueue(
    IOptions<AcceptancePolicy> policy,
    ILedgerChainSigner signer,
    RunStore runStore,
    ILogger<LightLaneAuditQueue> logger) : ILightLaneAuditQueue
{
    internal const int Capacity = 256;

    private const string SampleDomain = "aqueen-light-lane-audit-sample-v1";
    private const string PendingDomain = "aqueen-light-lane-audit-pending-v1:";

    private readonly double _sampleRate = (policy ?? throw new ArgumentNullException(nameof(policy))).Value.SampleRate;

    private readonly Channel<LightLaneAuditRequest> _channel = Channel.CreateBounded<LightLaneAuditRequest>(
        new BoundedChannelOptions(Capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    public async Task<bool> TrySubmitAsync(LightLaneAuditRequest request, bool force, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!force
            && (request.Decision.Verdict != AcceptanceVerdict.Accepted
                || !await IsSampledAsync(signer, request.RunId, _sampleRate, ct).ConfigureAwait(false)))
        {
            return false;
        }

        await PersistPendingAsync(request, ct).ConfigureAwait(false);
        if (!_channel.Writer.TryWrite(request))
        {
            logger.LogWarning("Light-lane audit queue is full; run {RunId} stays pending and is restored on the next start.", request.RunId);
            return false;
        }

        logger.LogInformation("Run {RunId} queued for the post-hoc Light-lane audit (forced: {Forced}).", request.RunId, force);
        return true;
    }

    // Startup: re-queue every pending audit whose marker verifies. A marker that does not
    // verify (forged, torn, or for another decision) is logged and left for inspection.
    public async Task<int> RestorePendingAsync(CancellationToken ct)
    {
        var restored = 0;
        foreach (var runId in runStore.RunIdsWithAuditPending())
        {
            var request = await ReadVerifiedPendingAsync(runId, ct).ConfigureAwait(false);
            if (request is null)
            {
                logger.LogWarning("Pending Light-lane audit marker for run {RunId} does not verify; not restored.", runId);
                continue;
            }
            if (_channel.Writer.TryWrite(request))
            {
                restored++;
            }
        }
        return restored;
    }

    public IAsyncEnumerable<LightLaneAuditRequest> DequeueAllAsync(CancellationToken ct)
        => _channel.Reader.ReadAllAsync(ct);

    // Tests drain the queue one audit at a time without the hosted loop.
    internal bool TryDequeue(out LightLaneAuditRequest request) => _channel.Reader.TryRead(out request);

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

    // Marker format: line 1 is the HMAC, the rest is the request JSON exactly as signed. The
    // anchor binds the run id and the sealed decision, so a marker cannot move between runs.
    private async Task PersistPendingAsync(LightLaneAuditRequest request, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(request, AQueenJson.Options);
        var mac = await signer.SignAsync(PendingAnchor(request.RunId, request.Decision), Encoding.UTF8.GetBytes(payload), ct)
            .ConfigureAwait(false);
        await runStore.WriteAuditPendingAsync(request.RunId, mac + "\n" + payload, ct).ConfigureAwait(false);
    }

    private async Task<LightLaneAuditRequest?> ReadVerifiedPendingAsync(Ulid runId, CancellationToken ct)
    {
        var text = await runStore.ReadAuditPendingAsync(runId, ct).ConfigureAwait(false);
        var newline = text?.IndexOf('\n', StringComparison.Ordinal) ?? -1;
        if (newline <= 0)
        {
            return null;
        }

        var mac = text![..newline];
        var payload = text[(newline + 1)..];
        LightLaneAuditRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<LightLaneAuditRequest>(payload, AQueenJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
        if (request?.Decision is null || request.RunId != runId)
        {
            return null;
        }

        var expected = await signer.SignAsync(PendingAnchor(runId, request.Decision), Encoding.UTF8.GetBytes(payload), ct)
            .ConfigureAwait(false);
        return string.Equals(expected, mac, StringComparison.Ordinal) ? request : null;
    }

    private static string PendingAnchor(Ulid runId, AcceptanceDecision decision)
        => PendingDomain + runId.Value + ":" + decision.DecisionId + ":" + (decision.LedgerEventRef ?? string.Empty);
}

public interface ILightLaneAuditor
{
    Task<AcceptanceAuditRecord> AuditAsync(LightLaneAuditRequest request, CancellationToken ct);
}

// Scoped, like the Critic it drives. Runs the full L2 judge over the captured inputs and
// writes acceptance-audit.json. A finding (L2 fail on the L1 pass) carries a superseding
// ReviewQueue decision. An audit file already in place that does not verify was planted by
// run code: that is tampering, recorded and superseded into ReviewQueue, never swallowed. A
// verified one means this audit already ran (a restart after the write). The sealed
// acceptance.json is never rewritten.
public sealed class LightLaneAuditor(
    Critic critic,
    RunStore runStore,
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
            runStore.DeleteAuditPending(request.RunId);
            return existing!;
        }
        var tampered = exists;

        var gateL2 = await critic.AuditAsync(
            request.Contract, request.Ledger, request.RunResult, request.SuccessCriteria, request.Diff,
            request.Acceptance, request.Provenance, request.MemoryUnavailableReason, request.RubricEvidence, ct)
            .ConfigureAwait(false);

        var auditedAt = DateTimeOffset.UtcNow;
        var version = _policyVersion + AuditPolicySuffix;
        var superseding = tampered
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

        var sealedRecord = await runStore.WriteAcceptanceAuditAsync(request.RunId, record, ct, replaceUnverified: tampered)
            .ConfigureAwait(false);
        runStore.DeleteAuditPending(request.RunId);
        if (tampered)
        {
            logger.LogWarning(
                "Run {RunId} had an unverifiable acceptance-audit.json before its audit (tampering); acceptance moves to the review queue.",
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
