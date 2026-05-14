using System.Text.Json;
using System.Text.Json.Serialization;

namespace AQueen.Types.Gateway;

// Discriminated union on "kind". Mirrors Anthropic message content blocks
// but stays AQueen-owned per ADR-0002.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(TextBlock), typeDiscriminator: "text")]
[JsonDerivedType(typeof(ToolUseBlock), typeDiscriminator: "tool_use")]
[JsonDerivedType(typeof(ToolResultBlock), typeDiscriminator: "tool_result")]
public abstract record ContentBlock;

public sealed record TextBlock(
    string Text,
    CacheControl? CacheControl = null) : ContentBlock;

public sealed record ToolUseBlock(
    string ToolCallId,
    string Name,
    JsonElement Input) : ContentBlock;

public sealed record ToolResultBlock(
    string ToolCallId,
    JsonElement Output,
    bool IsError) : ContentBlock;
