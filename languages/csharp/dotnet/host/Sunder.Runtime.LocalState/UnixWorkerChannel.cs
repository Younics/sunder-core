using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Sunder.Runtime.LocalState;

// A private socketpair inherited only by the Runtime. A request carries five
// descriptors, not a command line, executable path, package environment or PID.
// The Supervisor can only start its own adjacent, gated launcher.
internal static class UnixWorkerChannel
{
    internal const string Variable = "SUNDER_RUNTIME_WORKER_CHANNEL";
    internal const string ServeArgument = "--supervise-workers";
    internal const string LaunchArgument = "--launch-worker";
    internal const int Control = 3;
    internal const int Lifetime = 4;
    internal const int Count = Lifetime + 1;
    private const int Interrupted = 4;
    private const int SetDescriptorFlags = 2;

    internal static (SafeFileHandle Local, SafeFileHandle Remote) Pair()
    {
        var descriptors = new int[2];
        if (socketpair(1, OperatingSystem.IsLinux() ? 0x80001 : 1, 0, descriptors) != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        var local = new SafeFileHandle(descriptors[0], true);
        var remote = new SafeFileHandle(descriptors[1], true);
        try
        {
            SetInherited(descriptors[0], false);
            SetInherited(descriptors[1], false);
            return (local, remote);
        }
        catch
        {
            local.Dispose();
            remote.Dispose();
            throw;
        }
    }

    internal static void SetInherited(int fd, bool inherited)
    {
        // Darwin arm64 passes the variadic third argument on the stack.
        var flags = inherited ? 0 : 1;
        if (fcntl(fd, SetDescriptorFlags, flags, 0, 0, 0, 0, 0, flags) < 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    internal static SafeFileHandle TakeInherited()
    {
        var value = Environment.GetEnvironmentVariable(Variable);
        Environment.SetEnvironmentVariable(Variable, null);
        if (!int.TryParse(value, out var fd) || fd < 3)
            throw new InvalidDataException("Invalid inherited Worker channel.");
        SetInherited(fd, false);
        return new SafeFileHandle(fd, true);
    }

    internal static void Send(SafeFileHandle socket, int[] descriptors)
        => Transfer(socket, descriptors, sending: true);

    internal static bool Receive(SafeFileHandle socket, int[] descriptors)
        => Transfer(socket, descriptors, sending: false);

    // This socket only sends from the Supervisor. Closing it before the PID
    // reports a failed spawn; after the PID it signals child exit or owner loss.
    internal static bool ReportChild(int lifetime, int pid)
    {
        var bytes = BitConverter.GetBytes(pid);
        nint sent;
        do
        {
            sent = send(lifetime, bytes, sizeof(int), SendFlags);
        } while (sent == -1 && Marshal.GetLastPInvokeError() == Interrupted);
        return sent == sizeof(int);
    }

    private static int SendFlags => OperatingSystem.IsMacOS() ? 0x80080 : 0x4040; // MSG_DONTWAIT | MSG_NOSIGNAL

    // SCM_RIGHTS on the four supported 64-bit Unix ABIs. Darwin uses 32-bit
    // socklen_t and 4-byte control alignment. Linux uses size_t and 8 bytes.
    private static bool Transfer(SafeFileHandle socket, int[] descriptors, bool sending)
    {
        var mac = OperatingSystem.IsMacOS();
        var header = mac ? 12 : 16;
        var length = header + Count * sizeof(int);
        var space = mac ? length : (length + 7) & ~7;
        var level = mac ? 0xffff : 1;
        var data = Marshal.AllocHGlobal(64);
        try
        {
            var control = data + 24;
            Marshal.WriteByte(data, 1);
            Marshal.WriteIntPtr(data, 8, data);
            Marshal.WriteIntPtr(data, 16, 1);
            Marshal.WriteIntPtr(control, length);
            Marshal.WriteInt32(control, header - 8, level);
            Marshal.WriteInt32(control, header - 4, 1);
            if (sending) Marshal.Copy(descriptors, 0, control + header, Count);
            var message = new Message { Vector = data + 8, VectorCount = 1, Control = control, Length = sending ? length : space };
            nint result;
            do
            {
                // Do not block a Runtime startup path on an unresponsive owner.
                result = sending ? sendmsg(socket, ref message, SendFlags)
                    : recvmsg(socket, ref message, mac ? 0 : 0x40000000); // MSG_CMSG_CLOEXEC
            } while (result == -1 && Marshal.GetLastPInvokeError() == Interrupted);
            if (result == -1) throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (!sending && result == 0) return false;
            if (result != 1 || (int)message.Length < length || Marshal.ReadInt32(control) != length
                || Marshal.ReadInt32(control, header - 8) != level || Marshal.ReadInt32(control, header - 4) != 1
                || (!sending && (mac ? (message.Length >> 32 & 0x20) != 0 : (message.Flags & 8) != 0)))
            {
                if (!sending && (int)message.Length >= header && Marshal.ReadInt32(control, header - 8) == level
                    && Marshal.ReadInt32(control, header - 4) == 1)
                {
                    var end = Math.Min(Math.Min(space, (int)message.Length), Marshal.ReadInt32(control));
                    for (var offset = header; offset + sizeof(int) <= end; offset += sizeof(int))
                        new SafeFileHandle(Marshal.ReadInt32(control, offset), true).Dispose();
                }
                throw new InvalidDataException("Invalid Worker launch descriptors.");
            }
            if (!sending) Marshal.Copy(control + header, descriptors, 0, Count);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(data);
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 56)]
    private struct Message
    {
        [FieldOffset(16)] public nint Vector;
        [FieldOffset(24)] public nint VectorCount;
        [FieldOffset(32)] public nint Control;
        [FieldOffset(40)] public nint Length; // Darwin flags follow in the upper word
        [FieldOffset(48)] public int Flags;
    }

    [DllImport("libc", SetLastError = true)] private static extern int socketpair(int family, int type, int protocol, [Out] int[] descriptors);
    [DllImport("libc", SetLastError = true)] private static extern int fcntl(int fd, int command, int flags,
        nint unused1, nint unused2, nint unused3, nint unused4, nint unused5, int stackFlags);
    [DllImport("libc", SetLastError = true)] private static extern nint sendmsg(SafeFileHandle socket, ref Message message, int flags);
    [DllImport("libc", SetLastError = true)] private static extern nint send(int socket, byte[] bytes, nuint count, int flags);
    [DllImport("libc", SetLastError = true)] private static extern nint recvmsg(SafeFileHandle socket, ref Message message, int flags);
}
