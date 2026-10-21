using System.Text.Json.Serialization;
using AQueen.Types.Enums;

namespace AQueen.Types.Acceptance;

[JsonConverter(typeof(SnakeCaseLowerEnumConverter<ArtifactKind>))]
public enum ArtifactKind
{
    File,
    Diff,
    Log,
    Url,
    Dataset,
    Report,
}

[JsonConverter(typeof(SnakeCaseLowerEnumConverter<CheckType>))]
public enum CheckType
{
    Deterministic,
    Test,
}

[JsonConverter(typeof(SnakeCaseLowerEnumConverter<AcceptanceVerdict>))]
public enum AcceptanceVerdict
{
    Accepted,
    Rejected,
    ReviewQueue,
}

[JsonConverter(typeof(SnakeCaseLowerEnumConverter<GateStatus>))]
public enum GateStatus
{
    Pass,
    Fail,
    Error,
}

[JsonConverter(typeof(SnakeCaseLowerEnumConverter<GateL2Status>))]
public enum GateL2Status
{
    Pass,
    Fail,
    Skipped,
}

// ADR-0023 D4: why an L2 gate did not run. A skipped gate always names its reason,
// so "judge not run" can never read as "judge passed".
[JsonConverter(typeof(SnakeCaseLowerEnumConverter<GateL2SkipReason>))]
public enum GateL2SkipReason
{
    Lane,
}

[JsonConverter(typeof(SnakeCaseLowerEnumConverter<NextAction>))]
public enum NextAction
{
    EmitCompleted,
    ReturnToProducer,
    EscalateHuman,
}

[JsonConverter(typeof(SnakeCaseLowerEnumConverter<AggregateMethod>))]
public enum AggregateMethod
{
    Min,
    Median,
}
