using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace AQueen.App.Engine.Runtime;

// AB#845 / ADR-0024 D2: one Windows job object per command, with kill-on-job-close and no
// breakaway allowed (JOB_OBJECT_LIMIT_BREAKAWAY_OK is not set), so every process the command
// creates is in the job. The job handle is not inheritable, so only the host holds it: when
// the host disposes the container, stops, or crashes, the handle closes and the OS kills the
// whole tree, including grandchildren whose parent already exited.
[SupportedOSPlatform("windows")]
internal sealed class JobObjectContainment : IProcessContainment, IDisposable
{
    private const uint TerminatedExitCode = 1;

    private readonly ConcurrentDictionary<Container, byte> _open = new();
    private int _disposed;

    public IProcessContainer Create()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var job = NativeMethods.CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        if (job.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            job.Dispose();
            throw new Win32Exception(error, "AB#845: could not create a job object for the command.");
        }

        var limits = new NativeMethods.JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new NativeMethods.JobObjectBasicLimitInformation { LimitFlags = NativeMethods.JobObjectLimitKillOnJobClose },
        };
        if (NativeMethods.SetInformationJobObject(job, NativeMethods.JobObjectExtendedLimitInformationClass, ref limits, Marshal.SizeOf<NativeMethods.JobObjectExtendedLimitInformation>()) == 0)
        {
            var error = Marshal.GetLastPInvokeError();
            job.Dispose();
            throw new Win32Exception(error, "AB#845: could not set kill-on-close on the command's job object.");
        }

        var container = new Container(job, this);
        _open.TryAdd(container, 0);
        if (Volatile.Read(ref _disposed) != 0)
        {
            container.Revoke();
            throw new ObjectDisposedException(nameof(JobObjectContainment));
        }

        return container;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var container in _open.Keys)
        {
            container.Revoke();
        }
    }

    private void Release(Container container) => _open.TryRemove(container, out _);

    private sealed class Container(SafeJobHandle job, JobObjectContainment owner) : IProcessContainer
    {
        private readonly Lock _gate = new();
        private volatile bool _revoked;

        public bool IsRevoked => _revoked;

        public void Add(SafeProcessHandle process, int processId)
        {
            ArgumentNullException.ThrowIfNull(process);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(job.IsClosed, this);
                if (NativeMethods.AssignProcessToJobObject(job, process) == 0)
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), $"AB#845: could not assign process {processId} to the command's job object.");
                }
            }
        }

        public void Terminate()
        {
            lock (_gate)
            {
                if (!job.IsClosed)
                {
                    NativeMethods.TerminateJobObject(job, TerminatedExitCode);
                }
            }
        }

        public void Revoke()
        {
            _revoked = true;
            Dispose();
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (job.IsClosed)
                {
                    return;
                }

                NativeMethods.TerminateJobObject(job, TerminatedExitCode);
                job.Dispose();
            }

            owner.Release(this);
        }
    }
}
