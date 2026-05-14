using System.Text.Json.Serialization;

namespace AQueen.Types.Contracts;

// Discriminated union: { "kind": "exitCode" | "fileUnchanged", ... }.
// New CheckSpec kinds are added when a real demo needs them — see
// docs/03-execution-truth.md §3.2.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(ExitCodeCheck), typeDiscriminator: "exitCode")]
[JsonDerivedType(typeof(FileUnchangedCheck), typeDiscriminator: "fileUnchanged")]
public abstract record CheckSpec;

public sealed record ExitCodeCheck(string Command, int Expected) : CheckSpec;

public sealed record FileUnchangedCheck(string Glob) : CheckSpec;
