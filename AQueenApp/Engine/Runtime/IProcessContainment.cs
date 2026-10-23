using Microsoft.Win32.SafeHandles;

namespace AQueen.App.Engine.Runtime;

// AB#845 / ADR-0024 D2: what holds one launched command's process tree, so the whole tree
// can be killed at once. The launcher creates a fresh container per command, adds the
// command's process before it runs (on Windows it is still suspended), terminates the
// container on every exit path, then disposes it.
//
// Singleton. Disposing the containment (host shutdown) revokes every container still open:
// their trees are killed and IsRevoked turns true, so the launcher reports a cancellation,
// never a verdict from a killed run.
internal interface IProcessContainment
{
    IProcessContainer Create();
}

internal interface IProcessContainer : IDisposable
{
    // The owning containment was disposed under this container (host shutdown).
    bool IsRevoked { get; }

    // Throws when the process cannot be contained; the launcher then kills it unresumed.
    void Add(SafeProcessHandle process, int processId);

    // Kills every process still in the container. Safe to call more than once and after
    // the container is revoked.
    void Terminate();
}

internal static class ProcessContainment
{
    // Windows: a kill-on-close job object. Linux: a new session plus a process-group kill,
    // which is weaker (a process that starts its own session leaves the group, and a host
    // crash does not reach the group). Elsewhere containment is unsupported and every
    // launch fails rather than run uncontained.
    public static IProcessContainment ForCurrentPlatform()
    {
        if (OperatingSystem.IsWindows())
        {
            return new JobObjectContainment();
        }

        if (OperatingSystem.IsLinux())
        {
            return new ProcessGroupContainment();
        }

        return new UnsupportedContainment();
    }

    private sealed class UnsupportedContainment : IProcessContainment
    {
        public IProcessContainer Create()
            => throw new PlatformNotSupportedException(
                "AB#845: agent-executed commands run only inside a process containment (a job object on Windows, a process group on Linux); this platform has neither.");
    }
}
