namespace AQueen.App.Engine.Persistence;

// AB#888: which runs may still be read in the legacy (format 1, run-independent) ledger chain
// format. Every chain written since AB#888 is run-bound (format 2), so a legacy chain is accepted
// only for a run whose row was created before RunBoundSince, judged by the run row's CreatedAt
// from the run index (which run code cannot write), never by a file in the run tree. Even then
// it only identifies the run as legacy: it never makes a verdict better than the row records.
// RunBoundSince is set no later than the first host build that writes format 2, so no run created
// by such a build can fall back. A run created after it by an older build reads as untrusted:
// fail-closed, not legacy.
public static class LedgerChainFormats
{
    public static readonly DateTimeOffset RunBoundSince = new(2026, 10, 30, 0, 0, 0, TimeSpan.Zero);

    public static bool AllowsLegacy(DateTimeOffset? runCreatedAt)
        => runCreatedAt is { } createdAt && createdAt < RunBoundSince;
}
