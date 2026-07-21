using AQueen.Types.Memory;

namespace AQueen.App.Engine.Persistence;

// AB#746: the governed cross-run memory READ path. Returns null when recall is
// disarmed (RecallOptions.Enabled=false) — null means "recall not armed", distinct
// from an armed-but-empty RecallContext.
public interface IMemoryRecall
{
    Task<RecallContext?> RecallAsync(string goal, CancellationToken ct);
}
