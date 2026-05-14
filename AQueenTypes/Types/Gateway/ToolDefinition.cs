using System.Text.Json;

namespace AQueen.Types.Gateway;

public sealed record ToolDefinition(
    string Name,
    string Description,
    JsonElement InputSchema,
    CacheControl? CacheControl);
