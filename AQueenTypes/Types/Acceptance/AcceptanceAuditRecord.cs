using System.Text.Json.Serialization;

namespace AQueen.Types.Acceptance;

// ADR-0023 D5: the post-hoc L2 audit of one accepted Light-lane decision, appended next
// to the sealed acceptance.json and never replacing it. GateL2 is the audit judge's
// result; Finding is an L2 fail on the original L1 pass, in which case Decision is the
// superseding ReviewQueue decision. Tampered: an unverifiable audit file was already in
// place when the audit ran (run code planted it), which supersedes into ReviewQueue
// whatever the judge scores. LedgerEventRef chains the record to the sealed decision it
// audits when a chain signer is configured.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AcceptanceAuditRecord(
    string AuditsDecisionId,
    string? AuditsLedgerEventRef,
    GateL2Result GateL2,
    bool Finding,
    DateTimeOffset AuditedAt,
    AcceptanceDecision? Decision = null,
    bool Tampered = false,
    string? LedgerEventRef = null,
    string SchemaVersion = "1.0");
