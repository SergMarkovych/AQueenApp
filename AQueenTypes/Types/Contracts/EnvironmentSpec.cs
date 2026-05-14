using AQueen.Types.Enums;

namespace AQueen.Types.Contracts;

public sealed record EnvironmentSpec(
    EnvironmentKind Kind,
    string WorkingDir,
    string TestCommand);
