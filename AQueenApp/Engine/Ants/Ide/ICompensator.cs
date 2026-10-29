using AQueen.Types.Ids;

namespace AQueen.App.Engine.Ants.Ide;

// AB#529 saga compensation. RollbackAsync reads the run's durable before-image
// log and restores every snapshotted file to its pre-action state, in reverse
// order. Behind an interface so the filesystem-touching restore logic is
// injectable and unit-testable independently of the run loop.
public interface ICompensator
{
    Task RollbackAsync(Ulid runId, string workingDir, CancellationToken ct);

    // ADR-0025 Discard: the same replay, but right before it rewrites or deletes a file it
    // asks mayTouch(log path, full path); false stops it with CompensationBlockedException.
    // A file that cannot be replaced or deleted (held open without delete sharing) stops it
    // the same way, naming the file. What was restored before the stop stays restored.
    Task RollbackGuardedAsync(Ulid runId, string workingDir, Func<string, string, bool> mayTouch, CancellationToken ct);
}

// A guarded rollback stopped at FilePath (the compensation log's path): its content was not
// one the guard allows, or the file could not be replaced or deleted (Locked).
public sealed class CompensationBlockedException : IOException
{
    public CompensationBlockedException(string filePath, bool locked, Exception inner = null)
        : base(locked ? $"{filePath} could not be replaced or deleted." : $"{filePath} changed since the run.", inner)
    {
        FilePath = filePath;
        Locked = locked;
    }

    public string FilePath { get; }

    public bool Locked { get; }
}
