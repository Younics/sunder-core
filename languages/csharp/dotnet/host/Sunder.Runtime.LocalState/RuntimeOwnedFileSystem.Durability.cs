using System.Runtime.InteropServices;

namespace Sunder.Runtime.LocalState;

internal static partial class RuntimeOwnedFileSystem
{
    // After atomic replacement the directory entry itself needs to be flushed.
    internal static bool TrySyncDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) return false;
        var descriptor = OpenDirectory(path, 0);
        if (descriptor < 0) return false;
        try { return SyncDirectory(descriptor) == 0; }
        finally { CloseDirectory(descriptor); }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenDirectory(string path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int SyncDirectory(int descriptor);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int CloseDirectory(int descriptor);
}
