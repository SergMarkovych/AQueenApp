using AQueen.App.Engine.Ants.Ide;
using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.Tests.TestBase
{
    // ADR-0025: the same task kind for every run.
    internal sealed class FixedTaskKind(TaskKind kind) : IRunTaskKindSource
    {
        public static FixedTaskKind FixBug { get; } = new(TaskKind.FixBug);

        public static FixedTaskKind AddFeature { get; } = new(TaskKind.AddFeature);

        public static FixedTaskKind Refactor { get; } = new(TaskKind.Refactor);

        public TaskKind KindFor(Ulid runId) => kind;
    }
}
