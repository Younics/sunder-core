using System.Runtime.InteropServices;

namespace Sunder;

internal static class LinuxProcessDisplayName
{
    // Linux exposes this main-thread name in process views that show comm.
    private const int SetName = 15;

    internal static void Set(string name)
    {
        if (OperatingSystem.IsLinux()) _ = ProcessControl(SetName, name, 0, 0, 0);
    }

    [DllImport("libc", EntryPoint = "prctl")]
    private static extern int ProcessControl(int option, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        nuint unused1, nuint unused2, nuint unused3);
}
