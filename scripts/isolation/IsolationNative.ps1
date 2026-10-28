#Requires -Version 7.0
<#
.SYNOPSIS
    P/Invoke for the AB#845 Phase 3 spike: LSA user rights, a LogonUser credential test, and
    CreateProcessWithLogonW into a kill-on-close job (created suspended, assigned, resumed;
    ADR-0024 D2). A child the job refuses is terminated while still suspended, never resumed. Compiled on first use only, in memory; nothing is written to disk.
#>

$script:AqIsolationNativeSource = @'
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;

namespace AQueenIsolation
{
    public static class AccountRights
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct LsaUnicodeString { public ushort Length; public ushort MaximumLength; public IntPtr Buffer; }

        [StructLayout(LayoutKind.Sequential)]
        private struct LsaObjectAttributes { public int Length; public IntPtr RootDirectory; public IntPtr ObjectName; public int Attributes; public IntPtr SecurityDescriptor; public IntPtr SecurityQualityOfService; }

        private const int PolicyLookupNames = 0x00000800;
        private const int PolicyCreateAccount = 0x00000010;
        private const uint StatusObjectNameNotFound = 0xC0000034;

        [DllImport("advapi32.dll")] private static extern uint LsaOpenPolicy(IntPtr systemName, ref LsaObjectAttributes attributes, int access, out IntPtr policy);
        [DllImport("advapi32.dll")] private static extern uint LsaClose(IntPtr policy);
        [DllImport("advapi32.dll")] private static extern uint LsaFreeMemory(IntPtr buffer);
        [DllImport("advapi32.dll")] private static extern int LsaNtStatusToWinError(uint status);
        [DllImport("advapi32.dll")] private static extern uint LsaEnumerateAccountRights(IntPtr policy, byte[] sid, out IntPtr rights, out uint count);
        [DllImport("advapi32.dll")] private static extern uint LsaAddAccountRights(IntPtr policy, byte[] sid, LsaUnicodeString[] rights, uint count);
        [DllImport("advapi32.dll")] private static extern uint LsaRemoveAccountRights(IntPtr policy, byte[] sid, [MarshalAs(UnmanagedType.U1)] bool allRights, LsaUnicodeString[] rights, uint count);

        private static IntPtr Open(int access)
        {
            var attributes = new LsaObjectAttributes { Length = Marshal.SizeOf<LsaObjectAttributes>() };
            IntPtr policy;
            Check(LsaOpenPolicy(IntPtr.Zero, ref attributes, access, out policy), "LsaOpenPolicy");
            return policy;
        }

        private static void Check(uint status, string call)
        {
            if (status != 0) { throw new Win32Exception(LsaNtStatusToWinError(status), call + " failed"); }
        }

        public static string[] Enumerate(byte[] sid)
        {
            var policy = Open(PolicyLookupNames);
            try
            {
                IntPtr buffer;
                uint count;
                var status = LsaEnumerateAccountRights(policy, sid, out buffer, out count);
                if (status == StatusObjectNameNotFound) { return new string[0]; }
                Check(status, "LsaEnumerateAccountRights");
                try
                {
                    var result = new string[count];
                    var size = Marshal.SizeOf<LsaUnicodeString>();
                    for (var i = 0; i < count; i++)
                    {
                        var entry = Marshal.PtrToStructure<LsaUnicodeString>(buffer + (i * size));
                        result[i] = Marshal.PtrToStringUni(entry.Buffer, entry.Length / 2);
                    }
                    return result;
                }
                finally { LsaFreeMemory(buffer); }
            }
            finally { LsaClose(policy); }
        }

        public static void Add(byte[] sid, string right) { Change(sid, right, true); }

        public static void Remove(byte[] sid, string right) { Change(sid, right, false); }

        public static void RemoveAll(byte[] sid)
        {
            var policy = Open(PolicyLookupNames | PolicyCreateAccount);
            try
            {
                var status = LsaRemoveAccountRights(policy, sid, true, null, 0);
                if (status != StatusObjectNameNotFound) { Check(status, "LsaRemoveAccountRights(all)"); }
            }
            finally { LsaClose(policy); }
        }

        private static void Change(byte[] sid, string right, bool add)
        {
            var policy = Open(PolicyLookupNames | PolicyCreateAccount);
            var native = new LsaUnicodeString { Buffer = Marshal.StringToHGlobalUni(right), Length = (ushort)(right.Length * 2), MaximumLength = (ushort)((right.Length * 2) + 2) };
            try
            {
                var rights = new[] { native };
                var status = add ? LsaAddAccountRights(policy, sid, rights, 1) : LsaRemoveAccountRights(policy, sid, false, rights, 1);
                if (!add && status == StatusObjectNameNotFound) { return; }
                Check(status, add ? "LsaAddAccountRights" : "LsaRemoveAccountRights");
            }
            finally
            {
                Marshal.FreeHGlobal(native.Buffer);
                LsaClose(policy);
            }
        }
    }

    public sealed class LaunchResult
    {
        public bool Started;
        public int Win32Error;
        public long LogonMs;
        public bool AssignedToJob;
        public int AssignError;
        public bool TerminatedUnassigned;
        public bool TimedOut;
        public int ExitCode = -1;
        public long ElapsedMs;
        public int JobTotalProcesses;
        public int JobActiveProcessesAtExit;
        public int CommandLineLength;
    }

    public static class RunAsUser
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation { public IntPtr hProcess; public IntPtr hThread; public int dwProcessId; public int dwThreadId; }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimitInformation
        {
            public long PerProcessUserTimeLimit; public long PerJobUserTimeLimit; public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize; public UIntPtr MaximumWorkingSetSize; public uint ActiveProcessLimit;
            public UIntPtr Affinity; public uint PriorityClass; public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters { public ulong a, b, c, d, e, f; }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimitInformation
        {
            public BasicLimitInformation BasicLimitInformation; public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicAccountingInformation
        {
            public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
            public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
        }

        private const int LogonWithProfile = 0x1;
        private const int CreateSuspended = 0x4;
        private const int CreateNewConsole = 0x10;
        private const int CreateUnicodeEnvironment = 0x400;
        private const int StartfUseShowWindow = 0x1;
        private const uint JobObjectLimitKillOnJobClose = 0x2000;
        private const int JobObjectExtendedLimitInformationClass = 9;
        private const int JobObjectBasicAccountingInformationClass = 1;
        private const uint WaitTimeout = 0x102;

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcessWithLogonW(string username, string domain, IntPtr password, int logonFlags, string applicationName,
            StringBuilder commandLine, int creationFlags, IntPtr environment, string currentDirectory, ref StartupInfo startupInfo, out ProcessInformation processInformation);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool LogonUserW(string username, string domain, IntPtr password, int logonType, int logonProvider, out IntPtr token);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObjectW(IntPtr attributes, string name);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimitInformation info, int length);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool QueryInformationJobObject(IntPtr job, int infoClass, out BasicAccountingInformation info, int length, IntPtr returnLength);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateJobObject(IntPtr job, uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(IntPtr process, uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern int ResumeThread(IntPtr thread);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);

        public static int TestCredential(string username, string domain, SecureString password)
        {
            var secret = Marshal.SecureStringToGlobalAllocUnicode(password);
            try
            {
                IntPtr token;
                if (!LogonUserW(username, domain, secret, 2, 0, out token)) { return Marshal.GetLastWin32Error(); }
                CloseHandle(token);
                return 0;
            }
            finally { Marshal.ZeroFreeGlobalAllocUnicode(secret); }
        }

        public static LaunchResult Launch(string username, string domain, SecureString password, string commandLine, string environmentBlock, string currentDirectory, int timeoutMs)
        {
            var result = new LaunchResult { CommandLineLength = commandLine.Length };
            var job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero) { throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObject failed"); }
            try
            {
                var limits = new ExtendedLimitInformation();
                limits.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
                if (!SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ref limits, Marshal.SizeOf<ExtendedLimitInformation>()))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "SetInformationJobObject failed");
                }

                var startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>(), dwFlags = StartfUseShowWindow, wShowWindow = 0 };
                var secret = Marshal.SecureStringToGlobalAllocUnicode(password);
                var environment = environmentBlock == null ? IntPtr.Zero : Marshal.StringToHGlobalUni(environmentBlock);
                ProcessInformation process;
                var clock = Stopwatch.StartNew();
                bool created;
                try
                {
                    created = CreateProcessWithLogonW(username, domain, secret, LogonWithProfile, null, new StringBuilder(commandLine),
                        CreateSuspended | CreateNewConsole | CreateUnicodeEnvironment, environment, currentDirectory, ref startup, out process);
                    result.Win32Error = created ? 0 : Marshal.GetLastWin32Error();
                }
                finally
                {
                    Marshal.ZeroFreeGlobalAllocUnicode(secret);
                    if (environment != IntPtr.Zero) { Marshal.FreeHGlobal(environment); }
                }
                result.LogonMs = clock.ElapsedMilliseconds;
                if (!created) { return result; }

                result.Started = true;
                try
                {
                    if (!AssignProcessToJobObject(job, process.hProcess))
                    {
                        result.AssignError = Marshal.GetLastWin32Error();
                        TerminateProcess(process.hProcess, 1);
                        WaitForSingleObject(process.hProcess, 10000);
                        result.TerminatedUnassigned = true;
                        result.ElapsedMs = clock.ElapsedMilliseconds;
                        return result;
                    }

                    result.AssignedToJob = true;
                    ResumeThread(process.hThread);
                    if (WaitForSingleObject(process.hProcess, (uint)timeoutMs) == WaitTimeout)
                    {
                        result.TimedOut = true;
                        TerminateJobObject(job, 1);
                        WaitForSingleObject(process.hProcess, 10000);
                    }

                    uint exitCode;
                    if (GetExitCodeProcess(process.hProcess, out exitCode)) { result.ExitCode = (int)exitCode; }
                    BasicAccountingInformation accounting;
                    if (result.AssignedToJob && QueryInformationJobObject(job, JobObjectBasicAccountingInformationClass, out accounting, Marshal.SizeOf<BasicAccountingInformation>(), IntPtr.Zero))
                    {
                        result.JobTotalProcesses = (int)accounting.TotalProcesses;
                        result.JobActiveProcessesAtExit = (int)accounting.ActiveProcesses;
                    }
                    result.ElapsedMs = clock.ElapsedMilliseconds;
                }
                finally
                {
                    CloseHandle(process.hThread);
                    CloseHandle(process.hProcess);
                }
                return result;
            }
            finally
            {
                CloseHandle(job);
            }
        }
    }
}
'@

function Initialize-IsolationNative {
    [CmdletBinding()]
    param()
    if (-not ('AQueenIsolation.RunAsUser' -as [type])) {
        Add-Type -TypeDefinition $script:AqIsolationNativeSource -Language CSharp
    }
}
