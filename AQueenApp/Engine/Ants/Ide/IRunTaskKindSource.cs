using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.App.Engine.Ants.Ide;

// ADR-0025: the task kind a run was started with; FixBug for a run it does not know.
public interface IRunTaskKindSource
{
    TaskKind KindFor(Ulid runId);
}
