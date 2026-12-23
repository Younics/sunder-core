using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Sunder.Host.Guardian;

// Both the Guardian's parent and the Runtime's grandchild are non-children.
// A normal .NET wait on either one starts a polling timer on Unix.
internal static class UnixProcessExitMonitor
{
    private const int Interrupted = 4;

    internal static void StartParentWatch(int parent)
    {
        if (UnixProcessGroups.GetParentProcessId() != parent)
        {
            TerminateGroup();
            return;
        }

        // A native wait must not occupy a pool thread. The process owns this
        // background thread and its descriptor until the Guardian itself exits.
        new Thread(() => WatchParent(parent)) { IsBackground = true, Name = "Sunder parent monitor" }.Start();
    }

    private static void WatchParent(int parent)
    {
        if (!TryWait(parent, () => UnixProcessGroups.GetParentProcessId() != parent))
        {
            // Older kernels and restricted environments may reject observation.
            // Preserve the previous detection bound on that exceptional path.
            while (UnixProcessGroups.GetParentProcessId() == parent) Thread.Sleep(50);
        }
        TerminateGroup();
    }

    private static void TerminateGroup()
    {
        UnixProcessGroups.Signal(Environment.ProcessId, UnixProcessGroups.SignalKill);
        Environment.FailFast("The execution-runtime guardian lost its parent.");
    }

    // Recheck identity *after* the kernel pins the process. A PID reused
    // between attachment and registration must never extend the original wait.
    // False requests the caller's normal fallback for unavailable native watches.
    internal static bool TryWait(int pid, Func<bool> originalExited)
    {
        try
        {
            return OperatingSystem.IsMacOS() ? WaitMac(pid, originalExited)
                : OperatingSystem.IsLinux() && WaitLinux(pid, originalExited);
        }
        catch (EntryPointNotFoundException) { return false; }
    }

    private static bool WaitMac(int pid, Func<bool> originalExited)
    {
        using var queue = new SafeFileHandle(kqueue(), ownsHandle: true);
        if (queue.IsInvalid) return false;
        const short process = -5; // EVFILT_PROC
        const ushort addOnce = 0x01 | 0x10; // EV_ADD | EV_ONESHOT
        const uint exit = 0x80000000; // NOTE_EXIT
        var change = new Event { Ident = (uint)pid, Filter = process, Flags = addOnce, Notes = exit };
        if (Register(queue, in change, 1, 0, 0, 0, 0) != 0) return false;
        if (originalExited()) return true;
        int count;
        Event result;
        do { count = Receive(queue, 0, 0, out result, 1, 0, 0); }
        while (count < 0 && Marshal.GetLastPInvokeError() == Interrupted);
        return count == 1 && result.Filter == process && result.Ident == (uint)pid
            && (result.Flags & 0x4000) == 0 && (result.Notes & exit) != 0;
    }

    private static bool WaitLinux(int pid, Func<bool> originalExited)
    {
        // pidfd_open (syscall 434 on both supported Linux architectures)
        // pins this process even after its numeric PID becomes reusable.
        using var handle = new SafeFileHandle(OpenProcess(434, pid, 0), ownsHandle: true);
        if (handle.IsInvalid) return false;
        if (originalExited()) return true;
        var descriptor = new PollDescriptor { File = (int)handle.DangerousGetHandle(), Events = 1 }; // POLLIN
        int count;
        do { count = poll(ref descriptor, 1, -1); }
        while (count < 0 && Marshal.GetLastPInvokeError() == Interrupted);
        return count == 1 && (descriptor.Returned & 1) != 0;
    }

    [StructLayout(LayoutKind.Sequential, Size = 48)] // Darwin kevent64_s
    private struct Event
    {
        public ulong Ident;
        public short Filter;
        public ushort Flags;
        public uint Notes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor
    {
        public int File;
        public short Events;
        public short Returned;
    }

    [DllImport("libc")] private static extern int kqueue();
    [DllImport("libc", EntryPoint = "kevent64", SetLastError = true)]
    private static extern int Register(SafeFileHandle queue, in Event change, int changes, nint events, int count, uint flags, nint timeout);
    [DllImport("libc", EntryPoint = "kevent64", SetLastError = true)]
    private static extern int Receive(SafeFileHandle queue, nint changes, int changeCount, out Event result, int count, uint flags, nint timeout);
    [DllImport("libc", EntryPoint = "syscall")]
    private static extern nint OpenProcess(nint number, int pid, uint flags);
    [DllImport("libc", SetLastError = true)]
    private static extern int poll(ref PollDescriptor descriptor, nuint count, int timeout);
}
