namespace AQueen.Types.Gateway;

public enum FileChangeKind
{
    Added,
    Modified,
    Deleted,
}

// One file mutated by a delegated CLI run, relative to the sandbox root. Hashes are
// hex SHA-256 of the file contents before/after; null on the side where the file did
// not exist (BeforeHash null => Added, AfterHash null => Deleted).
public sealed record FileChange(
    string RelativePath,
    FileChangeKind Kind,
    string? BeforeHash,
    string? AfterHash);

// Outcome of a single bounded delegated run of the claude CLI inside a sandbox.
// Diff is the captured sandbox-file changes (containment evidence). EscapeDetected
// is the security backstop: true means a PROTECTED path outside the sandbox changed,
// or a protected file inside it (e.g. the fixture marker) did, in which case
// Succeeded is forced false and the result must not be trusted.
public sealed record DelegateResult(
    bool Succeeded,
    IReadOnlyList<FileChange> Diff,
    string? Notes,
    decimal CostUsd,
    int NumTurns,
    bool EscapeDetected);
