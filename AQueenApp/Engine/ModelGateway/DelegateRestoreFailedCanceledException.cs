namespace AQueen.App.Engine.ModelGateway;

// AB#852: a delegated run was cancelled and ClaudeCliDelegate could not put the sandbox's
// protected files back. Still a cancellation, so every OperationCanceledException handler
// sees it as one, but the sandbox is not trusted: RunExecutionService fails the run instead
// of leaving it resumable. RestoreFailures are the same entries the escaped result reports.
public sealed class DelegateRestoreFailedCanceledException : OperationCanceledException
{
    public DelegateRestoreFailedCanceledException(string message, IReadOnlyList<string> restoreFailures, Exception inner, CancellationToken token)
        : base(message, inner, token)
    {
        ArgumentNullException.ThrowIfNull(restoreFailures);
        RestoreFailures = restoreFailures;
    }

    public IReadOnlyList<string> RestoreFailures { get; }
}
