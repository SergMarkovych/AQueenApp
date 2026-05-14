using System.Text.Json.Serialization;

namespace AQueen.Types.Contracts;

// Discriminated union for ActionDescriptor.bounded entries.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(PathGlobBound), typeDiscriminator: "pathGlob")]
[JsonDerivedType(typeof(CommandBound), typeDiscriminator: "command")]
public abstract record BoundSpec;

public sealed record PathGlobBound(string Pattern) : BoundSpec;

public sealed record CommandBound(string Command) : BoundSpec;
