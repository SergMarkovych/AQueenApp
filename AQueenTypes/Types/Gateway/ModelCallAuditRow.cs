using AQueen.Types.Ids;

namespace AQueen.Types.Gateway;

// One row per Gateway call attempt. Stores hashes, not bodies. Bodies behind
// AQUEEN_GATEWAY_FULL_AUDIT=1 land in runs/<runId>/artifacts/model-calls/.
// See docs/03-runtime-security.md §8.
// Provider / Host (AB#822) name the gateway that actually served the attempt — the
// ModelGateway:Provider identifier and, for HTTP providers, the base address
// authority (host[:port], never userinfo / path / query). Appended last and
// optional so rows written before AB#822 still deserialize (both null).
// NumTurns (AB#823) is the agent-loop turn count of a delegated claude CLI run, the one
// row that covers several model turns; null on a gateway attempt, which is one turn.
public sealed record ModelCallAuditRow(
    Ulid CallId,
    Ulid RunId,
    Ulid ContractId,
    Ulid TaskId,
    int StepNumber,
    string CallerActorId,
    string ModelId,
    int Attempt,
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt,
    int DurationMs,
    int InputTokens,
    int OutputTokens,
    int CacheReadTokens,
    int CacheCreationTokens,
    Money Cost,
    string StopReason,
    string Outcome,
    string? ErrorClass,
    string RequestHash,
    string? ResponseHash,
    string? Provider = null,
    string? Host = null,
    int? NumTurns = null);
