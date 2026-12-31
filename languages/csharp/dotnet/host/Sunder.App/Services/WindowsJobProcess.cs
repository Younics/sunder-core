using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Sunder.Runtime.LocalState;

namespace Sunder.App.Services;

// Assign at process creation. Assigning a running process leaves a window in
// which an early child can escape the job. Callers own the job's lifetime.
[SupportedOSPlatform("windows")]
internal static class WindowsJobProcess
{
    private const uint CreateSuspended = 0x00000004;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateNoWindow = 0x08000000;
    private const uint KillOnJobClose = 0x00002000;
    private static readonly IntPtr ProcThreadAttributeJobList = new(0x0002000D);

    // An unnamed, non-inheritable job for a single window. Closing its only
    // handle retires helpers even when the original browser has already exited.
    internal static SafeFileHandle CreateTemporaryJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var limits = new ExtendedLimits { BasicLimitInformation = new() { LimitFlags = KillOnJobClose } };
        if (SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>())) return job;
        var error = Marshal.GetLastWin32Error();
        job.Dispose();
        throw new Win32Exception(error);
    }

    internal static Process StartTemporary(ProcessStartInfo start, SafeFileHandle job)
    {
        // Use the caller's private environment. No standard handles (in
        // particular the owner's anonymous pipe) are inherited by the child.
        var environment = start.Environment.Where(p => p.Value is not null)
            .Select(p => new KeyValuePair<string, string>(p.Key, p.Value!));
        var executable = RuntimeLauncherProcess.ResolveExecutable(start.FileName);
        var info = Create(executable, start, environment, CreateNoWindow, job.DangerousGetHandle());
        try
        {
            var process = Process.GetProcessById(info.ProcessId);
            try
            {
                // Acquire a stable handle before the child can exit.
                _ = process.SafeHandle;
                if (ResumeThread(info.Thread) == uint.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
                return process;
            }
            catch { process.Dispose(); throw; }
        }
        finally
        {
            CloseHandle(info.Thread);
            CloseHandle(info.Process);
            GC.KeepAlive(job);
        }
    }

    internal static ProcessInformation Create(string executable, ProcessStartInfo start,
        IEnumerable<KeyValuePair<string, string>> environment, uint flags, IntPtr jobHandle)
    {
        if (!Path.IsPathFullyQualified(executable)) throw new InvalidOperationException("An absolute executable path is required.");
        var commandLine = new StringBuilder(string.Join(' ',
            new[] { executable }.Concat(start.ArgumentList).Select(WindowsCommandLine.Quote)));
        var block = string.Join('\0', environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => $"{pair.Key}={pair.Value}")) + "\0\0";
        nuint size = 0;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        if (size == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        var attributes = Marshal.AllocHGlobal(checked((nint)size));
        var initialized = false;
        IntPtr value = IntPtr.Zero, variables = IntPtr.Zero;
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            initialized = true;
            value = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(value, jobHandle);
            if (!UpdateProcThreadAttribute(attributes, 0, ProcThreadAttributeJobList, value, (nuint)IntPtr.Size,
                    IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var startup = new StartupInfoEx { Size = Marshal.SizeOf<StartupInfoEx>(), AttributeList = attributes };
            variables = Marshal.StringToHGlobalUni(block);
            if (!CreateProcessExtended(executable, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                    flags | CreateSuspended | CreateUnicodeEnvironment | ExtendedStartupInfoPresent,
                    variables, start.WorkingDirectory, ref startup, out var info))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return info;
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(value);
            Marshal.FreeHGlobal(attributes);
            Marshal.FreeHGlobal(variables);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2;
        public IntPtr ReservedPointer, StandardInput, StandardOutput, StandardError, AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BasicLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ExtendedLimits
    {
        public BasicLimits BasicLimitInformation;
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref ExtendedLimits limits, uint length);

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessExtended(string application, StringBuilder command, IntPtr processAttributes,
        IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment, string? directory,
        ref StartupInfoEx startup, out ProcessInformation info);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr attributes, int count, uint flags, ref nuint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr attributes, uint flags, IntPtr attribute, IntPtr value,
        nuint size, IntPtr previousValue, IntPtr returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr attributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern uint ResumeThread(IntPtr thread);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
