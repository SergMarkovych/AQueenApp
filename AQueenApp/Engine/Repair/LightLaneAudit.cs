using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using AQueen.App.Engine.Persistence;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Memory;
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

// ADR-0023 D5: the post-hoc audit sample. TrySubmit is called on the run's path and only
// samples and enqueues; the judge runs later on LightLaneAuditService, off the critical path.
public interface ILightLaneAuditQueue
{
    // True when the run was sampled and its audit queued.
    bool TrySubmit(LightLaneAuditRequest request);
}

// Singleton. Bounded so a stalled judge cannot grow memory without limit: a full queue
// drops the audit and says so in the log (the sample is statistical, the run is unaffected).
public sealed class LightLaneAuditQueue(IOptions<AcceptancePolicy> policy, ILogger<LightLaneAuditQueue> logger) : ILightLaneAuditQueue
{
    internal const int Capacity = 256;

    private readonly double _sampleRate = (policy ?? throw new ArgumentNullException(nameof(policy))).Value.SampleRate;

    private readonly Channel<LightLaneAuditRequest> _channel = Channel.CreateBounded<LightLaneAuditRequest>(
        new BoundedChannelOptions(Capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    public bool TrySubmit(LightLaneAuditRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Decision.Verdict != AcceptanceVerdict.Accepted || !IsSampled(request.RunId, _sampleRate))
        {
            return false;
        }

        if (!_channel.Writer.TryWrite(request))
        {
            logger.LogWarning("Light-lane audit queue is full; run {RunId} was sampled but not audited.", request.RunId);
            return false;
        }

        logger.LogInformation("Run {RunId} sampled for the post-hoc Light-lane audit.", request.RunId);
        return true;
    }

    public IAsyncEnumerable<LightLaneAuditRequest> DequeueAllAsync(CancellationToken ct)
        => _channel.Reader.ReadAllAsync(ct);

    // Tests drain the queue one audit at a time without the hosted loop.
    internal bool TryDequeue(out LightLaneAuditRequest request) => _channel.Reader.TryRead(out request);

    // Deterministic per run id, so a run's sampling is reproducible from its id and the
    // rate. Run ids are minted by the server, so a producer cannot pick an unsampled one.
    internal static bool IsSampled(Ulid runId, double rate)
    {
        if (!(rate > 0))
        {
            return false;
        }
        if (rate >= 1)
        {
            return true;
        }

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(runId.Value), hash);
        return BinaryPrimitives.ReadUInt32BigEndian(hash) / 4294967296.0 < rate;
    }
}

public interface ILightLaneAuditor
{
    Task<AcceptanceAuditRecord> AuditAsync(LightLaneAuditRequest request, CancellationToken ct);
}

// Scoped, like the Critic it drives. Runs the full L2 judge over the captured inputs and
// appends acceptance-audit.json. A finding (L2 fail on the L1 pass) carries a superseding
// ReviewQueue decision; the sealed acceptance.json is never rewritten.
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

        var gateL2 = await critic.AuditAsync(
            request.Contract, request.Ledger, request.RunResult, request.SuccessCriteria, request.Diff,
            request.Acceptance, request.Provenance, request.MemoryUnavailableReason, request.RubricEvidence, ct)
            .ConfigureAwait(false);

        var auditedAt = DateTimeOffset.UtcNow;
        var superseding = AcceptanceDecisionFactory.SupersedeOnAudit(
            request.Decision, gateL2, _policyVersion + AuditPolicySuffix, auditedAt);
        var record = new AcceptanceAuditRecord(
            AuditsDecisionId: request.Decision.DecisionId,
            AuditsLedgerEventRef: request.Decision.LedgerEventRef,
            GateL2: gateL2,
            Finding: superseding is not null,
            AuditedAt: auditedAt,
            Decision: superseding);

        var sealedRecord = await runStore.WriteAcceptanceAuditAsync(request.RunId, record, ct).ConfigureAwait(false);
        if (sealedRecord.Finding)
        {
            logger.LogWarning(
                "Light-lane audit finding on run {RunId}: L2 {Status} on an L1 pass; acceptance moves to the review queue.",
                request.RunId, gateL2.Status);
        }
        return sealedRecord;
    }
}
