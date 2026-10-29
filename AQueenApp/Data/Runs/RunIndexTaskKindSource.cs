using AQueen.App.Engine.Ants.Ide;
using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.App.Data.Runs
{
    // ADR-0025: the IDE Ant's task kind, as the run was registered with it.
    public sealed class RunIndexTaskKindSource(IRunIndex runIndex) : IRunTaskKindSource
    {
        public TaskKind KindFor(Ulid runId) => runIndex.Get(runId.Value)?.Kind ?? TaskKind.FixBug;
    }
}
