using AQueen.Types.Configurations;
using AQueen.Types.Memory;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Persistence;

// AB#746: the governed cross-run READ path. Fully deterministic — no LLM, no
// randomness. Reads the append-only memory log, keeps only the LATEST event per
// (Kind, trimmed Subject) group, and returns each as a suspect-by-default claim.
public sealed class MemoryRecall(IMemoryStore store, IOptions<RecallOptions> options) : IMemoryRecall
{
    private readonly IMemoryStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly RecallOptions _options = options?.Value ?? throw new ArgumentNullException(nameof(options));

    public bool IsArmed => _options.Enabled;

    public async Task<RecallContext?> RecallAsync(string goal, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(goal);

        // Absence over fallback: a disarmed recall returns null (callers do nothing),
        // never an empty context — the two states are semantically distinct.
        if (!_options.Enabled)
        {
            return null;
        }

        // Same subject normalization the writer uses for its conflict key
        // (MemoryWriter.RecordAsync): an un-trimmed goal would miss a matching claim.
        var trimmedGoal = goal.Trim();

        var all = await _store.ReadAllAsync(ct).ConfigureAwait(false);

        // Group by the writer's conflict key. Serving a superseded value is a
        // MEMORY-class false completion, so return ONLY the latest event per group,
        // with earlier events counted as SupersededCount rather than returned as
        // stale claims. "Latest" ties on RecordedAt break by APPEND ORDER (the
        // store's file order = index), never by EventId: a Ulid's low 80 bits are
        // random and non-monotonic, so an EventId tie-break would pick the winner
        // ~50/50 and could surface the superseded value.
        var indexed = all
            .Select((e, index) => (Event: e, Index: index))
            .ToList();

        // Cross-goal recall is INTENTIONAL (accepted security finding, not scoped to
        // the current goal): groups span ALL subjects, so a run recalls prior-run
        // learning across goals — that cross-goal generalization is the subject under
        // the GATE-B ablation; goal-only scoping would fire solely on exact goal
        // re-runs. Flip: if goals ever come from untrusted submitters or multi-tenant
        // use, filter to the current goal (subject match) before arming recall.
        var claims = indexed
            .GroupBy(x => (x.Event.Kind, Subject: x.Event.Subject.Trim()))
            .Select(g =>
            {
                var ordered = g
                    .OrderByDescending(x => x.Event.RecordedAt)
                    .ThenByDescending(x => x.Index)
                    .ToList();
                var latest = ordered[0];
                return (
                    Claim: new RecalledClaim(
                        EventId: latest.Event.EventId,
                        SourceRunId: latest.Event.SourceRunId,
                        Kind: latest.Event.Kind,
                        Subject: g.Key.Subject,
                        Content: latest.Event.Content,
                        RecordedAt: latest.Event.RecordedAt,
                        ConflictsWith: latest.Event.ConflictsWith ?? [],
                        SupersededCount: ordered.Count - 1,
                        Suspect: true),
                    LatestIndex: latest.Index);
            })
            .OrderByDescending(c => string.Equals(c.Claim.Subject, trimmedGoal, StringComparison.Ordinal))
            .ThenByDescending(c => c.Claim.RecordedAt)
            .ThenByDescending(c => c.LatestIndex)
            .Take(_options.MaxClaims)
            .Select(c => c.Claim)
            .ToList();

        return new RecallContext(claims);
    }
}
