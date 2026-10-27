using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AQueen.App.Engine.Runtime;

// AB#845 / ADR-0024 D2: CreateProcess with CREATE_SUSPENDED, so the process cannot create
// anything before it is in its job; it is resumed only after the container accepted it, and
// killed unresumed otherwise. (Process.Start has no suspended start before .NET 11.)
//
// The child inherits exactly its three pipe ends (PROC_THREAD_ATTRIBUTE_HANDLE_LIST), never
// the host's other inheritable handles. Pipe creation and CreateProcess are serialized, so
// a concurrent launch cannot inherit another launch's child-side pipe end and hold its
// output open. The command line and environment block are built as Process builds them:
// the program name quoted, ArgumentList elements quoted per the MSVCRT rules, Arguments
// verbatim, the variables sorted case-insensitively.
[SupportedOSPlatform("windows")]
internal static class WindowsProcessSpawn
{
    private const int PipeBufferSize = 4096;
    private const uint KilledUnresumedExitCode = 1;

    private static readonly Lock CreateProcessGate = new();

    public static LaunchedProcess Start(ProcessLaunch launch, IReadOnlyDictionary<string, string> environment, IProcessContainer container)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(container);

        var commandLine = BuildCommandLine(launch);
        var environmentBlock = BuildEnvironmentBlock(environment);

        SafeFileHandle stdinWrite = null, stdoutRead = null, stderrRead = null;
        NativeMethods.ProcessInformation info;
        try
        {
            lock (CreateProcessGate)
            {
                SafeFileHandle stdinRead = null, stdoutWrite = null, stderrWrite = null;
                try
                {
                    (stdinRead, stdinWrite) = CreatePipe(parentReads: false);
                    (stdoutRead, stdoutWrite) = CreatePipe(parentReads: true);
                    (stderrRead, stderrWrite) = CreatePipe(parentReads: true);
                    info = CreateSuspended(launch, commandLine, environmentBlock, stdinRead, stdoutWrite, stderrWrite);
                }
                finally
                {
                    // The child holds its own copies now; the host keeping these would keep
                    // the output pipes open forever.
                    stdinRead?.Dispose();
                    stdoutWrite?.Dispose();
                    stderrWrite?.Dispose();
                }
            }
        }
        catch
        {
            stdinWrite?.Dispose();
            stdoutRead?.Dispose();
            stderrRead?.Dispose();
            throw;
        }

        var process = new SafeProcessHandle(info.Process, ownsHandle: true);
        try
        {
            container.Add(process, info.ProcessId);
            if (NativeMethods.ResumeThread(info.Thread) == NativeMethods.ResumeThreadFailed)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), $"AB#845: could not resume process {info.ProcessId}.");
            }
        }
        catch
        {
            NativeMethods.TerminateProcess(process, KilledUnresumedExitCode);
            process.Dispose();
            stdinWrite.Dispose();
            stdoutRead.Dispose();
            stderrRead.Dispose();
            throw;
        }
        finally
        {
            NativeMethods.CloseHandle(info.Thread);
        }

        return new WindowsLaunchedProcess(process, stdinWrite, stdoutRead, stderrRead, launch.OutputEncoding ?? Console.OutputEncoding);
    }

    internal static string BuildCommandLine(ProcessLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        var builder = new StringBuilder();
        var fileName = launch.FileName.Trim();
        var quoted = fileName.Length >= 2 && fileName.StartsWith('"') && fileName.EndsWith('"');
        if (!quoted)
        {
            builder.Append('"');
        }

        builder.Append(fileName);
        if (!quoted)
        {
            builder.Append('"');
        }

        if (!string.IsNullOrEmpty(launch.Arguments))
        {
            builder.Append(' ').Append(launch.Arguments);
        }

        foreach (var argument in launch.ArgumentList ?? [])
        {
            builder.Append(' ');
            AppendQuoted(builder, argument ?? string.Empty);
        }

        return builder.ToString();
    }

    // The MSVCRT / CommandLineToArgvW rules: an argument with no whitespace or quote goes as
    // is; otherwise it is quoted, a quote is escaped, and the backslashes before a quote (or
    // before the closing quote) are doubled.
    private static void AppendQuoted(StringBuilder builder, string argument)
    {
        if (argument.Length > 0 && !argument.Any(c => char.IsWhiteSpace(c) || c == '"'))
        {
            builder.Append(argument);
            return;
        }

        builder.Append('"');
        var index = 0;
        while (index < argument.Length)
        {
            var c = argument[index++];
            if (c == '\\')
            {
                var backslashes = 1;
                while (index < argument.Length && argument[index] == '\\')
                {
                    index++;
                    backslashes++;
                }

                if (index == argument.Length)
                {
                    builder.Append('\\', backslashes * 2);
                }
                else if (argument[index] == '"')
                {
                    builder.Append('\\', (backslashes * 2) + 1).Append('"');
                    index++;
                }
                else
                {
                    builder.Append('\\', backslashes);
                }

                continue;
            }

            if (c == '"')
            {
                builder.Append('\\').Append('"');
                continue;
            }

            builder.Append(c);
        }

        builder.Append('"');
    }

    private static string BuildEnvironmentBlock(IReadOnlyDictionary<string, string> environment)
    {
        var names = environment.Keys.ToArray();
        Array.Sort(names, StringComparer.OrdinalIgnoreCase);
        var block = new StringBuilder();
        foreach (var name in names)
        {
            if (environment[name] is { } value)
            {
                block.Append(name).Append('=').Append(value).Append('\0');
            }
        }

        // An empty block still needs its two terminators; the marshaller adds the last one.
        if (block.Length == 0)
        {
            block.Append('\0');
        }

        return block.ToString();
    }

    private static (SafeFileHandle Read, SafeFileHandle Write) CreatePipe(bool parentReads)
    {
        var attributes = new NativeMethods.SecurityAttributes
        {
            Length = Marshal.SizeOf<NativeMethods.SecurityAttributes>(),
            InheritHandle = 1,
        };
        if (NativeMethods.CreatePipe(out var read, out var write, ref attributes, PipeBufferSize) == 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "AB#845: could not create a pipe for the command.");
        }

        var parentEnd = parentReads ? read : write;
        if (NativeMethods.SetHandleInformation(parentEnd, NativeMethods.HandleFlagInherit, 0) == 0)
        {
            var error = Marshal.GetLastPInvokeError();
            read.Dispose();
            write.Dispose();
            throw new Win32Exception(error, "AB#845: could not make the host's pipe end non-inheritable.");
        }

        return (read, write);
    }

    private static NativeMethods.ProcessInformation CreateSuspended(
        ProcessLaunch launch,
        string commandLine,
        string environmentBlock,
        SafeFileHandle stdin,
        SafeFileHandle stdout,
        SafeFileHandle stderr)
    {
        var handleCount = 3;
        var attributeListSize = IntPtr.Zero;
        NativeMethods.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attributeListSize);
        var attributeList = Marshal.AllocHGlobal(attributeListSize);
        var handles = Marshal.AllocHGlobal(IntPtr.Size * handleCount);
        var commandLineBuffer = Marshal.StringToHGlobalUni(commandLine);
        var environmentBuffer = Marshal.StringToHGlobalUni(environmentBlock);
        var workingDirectoryBuffer = string.IsNullOrEmpty(launch.WorkingDirectory) ? IntPtr.Zero : Marshal.StringToHGlobalUni(launch.WorkingDirectory);
        var attributeListInitialized = false;
        try
        {
            if (NativeMethods.InitializeProcThreadAttributeList(attributeList, 1, 0, ref attributeListSize) == 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "AB#845: could not initialize the process attribute list.");
            }

            attributeListInitialized = true;
            Marshal.WriteIntPtr(handles, 0, stdin.DangerousGetHandle());
            Marshal.WriteIntPtr(handles, IntPtr.Size, stdout.DangerousGetHandle());
            Marshal.WriteIntPtr(handles, IntPtr.Size * 2, stderr.DangerousGetHandle());
            if (NativeMethods.UpdateProcThreadAttribute(attributeList, 0, NativeMethods.ProcThreadAttributeHandleList, handles, new IntPtr(IntPtr.Size * handleCount), IntPtr.Zero, IntPtr.Zero) == 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "AB#845: could not restrict the handles the command inherits.");
            }

            var startupInfo = new NativeMethods.StartupInfoEx
            {
                StartupInfo = new NativeMethods.StartupInfo
                {
                    Cb = Marshal.SizeOf<NativeMethods.StartupInfoEx>(),
                    Flags = NativeMethods.StartfUseStdHandles,
                    StdInput = stdin.DangerousGetHandle(),
                    StdOutput = stdout.DangerousGetHandle(),
                    StdError = stderr.DangerousGetHandle(),
                },
                AttributeList = attributeList,
            };
            const uint flags = NativeMethods.CreateSuspended | NativeMethods.CreateNoWindow
                | NativeMethods.CreateUnicodeEnvironment | NativeMethods.ExtendedStartupInfoPresent;
            if (NativeMethods.CreateProcessW(IntPtr.Zero, commandLineBuffer, IntPtr.Zero, IntPtr.Zero, 1, flags,
                    environmentBuffer, workingDirectoryBuffer, ref startupInfo, out var info) == 0)
            {
                var error = Marshal.GetLastPInvokeError();
                throw new Win32Exception(error,
                    $"An error occurred trying to start process '{launch.FileName}' with working directory '{launch.WorkingDirectory ?? Environment.CurrentDirectory}'. {new Win32Exception(error).Message}");
            }

            return info;
        }
        finally
        {
            if (attributeListInitialized)
            {
                NativeMethods.DeleteProcThreadAttributeList(attributeList);
            }

            Marshal.FreeHGlobal(attributeList);
            Marshal.FreeHGlobal(handles);
            Marshal.FreeHGlobal(commandLineBuffer);
            Marshal.FreeHGlobal(environmentBuffer);
            if (workingDirectoryBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(workingDirectoryBuffer);
            }
        }
    }

    private sealed class WindowsLaunchedProcess : LaunchedProcess
    {
        private readonly SafeProcessHandle _process;
        private readonly FileStream _stdin;
        private readonly StreamReader _stdout;
        private readonly StreamReader _stderr;
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ProcessWaitHandle _waitHandle;
        private readonly RegisteredWaitHandle _registration;

        public WindowsLaunchedProcess(SafeProcessHandle process, SafeFileHandle stdin, SafeFileHandle stdout, SafeFileHandle stderr, Encoding outputEncoding)
        {
            _process = process;
            _stdin = new FileStream(stdin, FileAccess.Write, PipeBufferSize, isAsync: false);
            _stdout = new StreamReader(new FileStream(stdout, FileAccess.Read, PipeBufferSize, isAsync: false), outputEncoding, detectEncodingFromByteOrderMarks: true, PipeBufferSize);
            _stderr = new StreamReader(new FileStream(stderr, FileAccess.Read, PipeBufferSize, isAsync: false), outputEncoding, detectEncodingFromByteOrderMarks: true, PipeBufferSize);
            _waitHandle = new ProcessWaitHandle(process);
            _registration = ThreadPool.RegisterWaitForSingleObject(_waitHandle, (_, _) => _exited.TrySetResult(), null, Timeout.Infinite, executeOnlyOnce: true);
        }

        public override TextReader StandardOutput => _stdout;

        public override TextReader StandardError => _stderr;

        public override int ExitCode
            => NativeMethods.GetExitCodeProcess(_process, out var exitCode) != 0
                ? exitCode
                : throw new Win32Exception(Marshal.GetLastPInvokeError(), "AB#845: could not read the command's exit code.");

        public override async Task WriteStandardInputAsync(string text)
        {
            try
            {
                if (!string.IsNullOrEmpty(text))
                {
                    var bytes = Console.InputEncoding.GetBytes(text);
                    await _stdin.WriteAsync(bytes).ConfigureAwait(false);
                    await _stdin.FlushAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await _stdin.DisposeAsync().ConfigureAwait(false);
            }
        }

        public override Task WaitForExitAsync(CancellationToken ct) => _exited.Task.WaitAsync(ct);

        public override void Kill()
        {
            if (!_exited.Task.IsCompleted)
            {
                NativeMethods.TerminateProcess(_process, KilledUnresumedExitCode);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (!disposing)
            {
                return;
            }

            _registration.Unregister(null);
            _waitHandle.Dispose();
            _stdin.Dispose();
            _stdout.Dispose();
            _stderr.Dispose();
            _process.Dispose();
        }
    }

    // Waits on the process handle the launch owns; does not close it.
    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(SafeProcessHandle process)
        {
            SafeWaitHandle = new SafeWaitHandle(process.DangerousGetHandle(), ownsHandle: false);
        }
    }
}
