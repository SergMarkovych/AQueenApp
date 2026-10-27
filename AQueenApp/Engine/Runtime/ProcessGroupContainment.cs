using System.Collections.Concurrent;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace AQueen.App.Engine.Runtime;

// AB#845 / ADR-0024 D2, the Linux fallback: the launcher starts each command through
// `setsid`, so the command leads a new session and process group whose id is its pid, and
// a kill signals the whole group. Weaker than a job object, as the ADR records: a process
// that calls setsid itself leaves the group, and a host crash does not kill the group.
[SupportedOSPlatform("linux")]
internal sealed class ProcessGroupContainment : IProcessContainment, IDisposable
{
    private readonly ConcurrentDictionary<Group, byte> _open = new();
    private int _disposed;

    public IProcessContainer Create()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var group = new Group(this);
        _open.TryAdd(group, 0);
        if (Volatile.Read(ref _disposed) != 0)
        {
            group.Revoke();
            throw new ObjectDisposedException(nameof(ProcessGroupContainment));
        }

        return group;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var group in _open.Keys)
        {
            group.Revoke();
        }
    }

    private void Release(Group group) => _open.TryRemove(group, out _);

    private sealed class Group(ProcessGroupContainment owner) : IProcessContainer
    {
        private readonly Lock _gate = new();
        private int _leader;
        private bool _closed;
        private volatile bool _revoked;

        public bool IsRevoked => _revoked;

        public void Add(SafeProcessHandle process, int processId)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                _leader = processId;
            }
        }

        public void Terminate()
        {
            lock (_gate)
            {
                if (_closed || _leader <= 0)
                {
                    return;
                }

                // The group only: Linux keeps a pid unused while it names a live group, so the
                // signal never reaches a process outside it. The launcher kills the leader
                // itself through its own process handle.
                NativeMethods.Kill(-_leader, NativeMethods.SigKill);
            }
        }

        public void Revoke()
        {
            _revoked = true;
            Dispose();
        }

        public void Dispose()
        {
            Terminate();
            lock (_gate)
            {
                _closed = true;
            }

            owner.Release(this);
        }
    }
}
