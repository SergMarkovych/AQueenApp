namespace AQueen.Types.Ledger;

public sealed record ModelUsage(
    int InputTokens,
    int OutputTokens,
    int CacheReadTokens,
    int CacheCreationTokens,
    Money Cost);
