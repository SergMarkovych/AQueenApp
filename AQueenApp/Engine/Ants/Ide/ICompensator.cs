using AQueen.Types.Ids;

namespace AQueen.App.Engine.Ants.Ide;

// AB#529 saga compensation. RollbackAsync reads the run's durable before-image
// log and restores every snapshotted file to its pre-action state, in reverse
// order. Behind an interface so the filesystem-touching restore logic is
// injectable and unit-testable independently of the run loop.
public interface ICompensator
{
    Task RollbackAsync(Ulid runId, string workingDir, CancellationToken ct);
}
