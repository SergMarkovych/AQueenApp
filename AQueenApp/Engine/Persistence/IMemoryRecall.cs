using AQueen.Types.Memory;

namespace AQueen.App.Engine.Persistence;

// AB#746: the governed cross-run memory READ path. Returns null when recall is
// disarmed (RecallOptions.Enabled=false) — null means "recall not armed", distinct
// from an armed-but-empty RecallContext.
public interface IMemoryRecall
{
    // AB#771: true when recall is configured ON. A caller that catches a failed
    // RecallAsync cannot otherwise tell "disarmed, nothing was expected" from
    // "armed, and the memory layer broke" — both look like a null context — and the
    // second is a governance signal that must reach the Critic, not an absence.
    // Only this component knows the config, so the flag lives here.
    bool IsArmed { get; }

    Task<RecallContext?> RecallAsync(string goal, CancellationToken ct);
}
