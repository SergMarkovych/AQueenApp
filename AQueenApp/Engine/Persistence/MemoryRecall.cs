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
        // MEMORY-class false completion, so return ONLY the latest event per group
        // (by RecordedAt, tie-break EventId); the count of earlier events rides along
        // as SupersededCount rather than being returned as stale claims.
        var claims = all
            .GroupBy(e => (e.Kind, Subject: e.Subject.Trim()))
            .Select(g =>
            {
                var ordered = g
                    .OrderByDescending(e => e.RecordedAt)
                    .ThenByDescending(e => e.EventId.Value, StringComparer.Ordinal)
                    .ToList();
                var latest = ordered[0];
                return new RecalledClaim(
                    EventId: latest.EventId,
                    SourceRunId: latest.SourceRunId,
                    Kind: latest.Kind,
                    Subject: g.Key.Subject,
                    Content: latest.Content,
                    RecordedAt: latest.RecordedAt,
                    ConflictsWith: latest.ConflictsWith ?? [],
                    SupersededCount: ordered.Count - 1,
                    Suspect: true);
            })
            .OrderByDescending(c => string.Equals(c.Subject, trimmedGoal, StringComparison.Ordinal))
            .ThenByDescending(c => c.RecordedAt)
            .ThenByDescending(c => c.EventId.Value, StringComparer.Ordinal)
            .Take(_options.MaxClaims)
            .ToList();

        return new RecallContext(claims);
    }
}
