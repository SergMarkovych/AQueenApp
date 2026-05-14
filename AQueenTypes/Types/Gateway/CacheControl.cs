namespace AQueen.Types.Gateway;

// JSON shape: { "type": "ephemeral" }. Only "ephemeral" is supported at v1;
// the field stays a string so future Anthropic cache types add cleanly.
public sealed record CacheControl(string Type);

public sealed record SystemPromptPart(
    string Text,
    CacheControl? CacheControl);
