using System.Text.Json;
using System.Text.Json.Serialization;

namespace AQueen.Types.Acceptance;

// The evidence package a producer attaches to claim task completion. Born-verified:
// acceptance is unreachable without a non-empty Evidence Bundle. Heavy content
// (files, diffs, logs) is stored by content-address (contentRef), never inlined.
// Mirrors schemas/evidence_bundle.schema.json (AB#751); field naming follows the
// repo's camelCase System.Text.Json convention, not the external snake_case.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EvidenceBundle(
    string TaskId,
    string ContractRef,
    Producer ProducedBy,
    DateTimeOffset CreatedAt,
    IReadOnlyList<ArtifactItem> Artifacts,
    IReadOnlyList<CheckResultItem>? CheckResults = null,
    IReadOnlyDictionary<string, JsonElement>? Metrics = null,
    IReadOnlyList<string>? Claims = null,
    string? LogsRef = null,
    string SchemaVersion = "1.0");

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record Producer(
    string AgentId,
    string RunId,
    string? Model = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ArtifactItem(
    string Name,
    ArtifactKind Kind,
    string ContentRef,
    string? MediaType = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CheckResultItem(
    string CriterionId,
    CheckType CheckType,
    string CheckRef,
    GateStatus Status,
    int? ExitCode = null,
    string? DetailRef = null);
