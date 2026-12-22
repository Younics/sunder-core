using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Sunder.Runtime.LocalState;

// Guardian and Runtime observe the same process independently before attachment.
internal sealed record ExecutionRuntimeProcessObservation(
    int ProcessId,
    string BirthIdentity,
    DateTimeOffset StartedAtUtc,
    string ExecutablePath)
{
    internal static ExecutionRuntimeProcessObservation Capture(Process process)
    {
        try
        {
            if (process.HasExited)
            {
                throw new InvalidOperationException($"Worker process {process.Id} exited before identity capture.");
            }
            var executablePath = GetExecutablePath(process);
            if (string.IsNullOrWhiteSpace(executablePath))
            {
                throw new InvalidDataException($"Worker process {process.Id} executable identity is unavailable.");
            }
            return new ExecutionRuntimeProcessObservation(
                process.Id,
                RuntimeLeaseProcessIdentity.Capture(process),
                new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero),
                Path.GetFullPath(executablePath));
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception
                                           or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            throw new IOException("The started Worker process identity could not be captured.", exception);
        }
    }

    internal static string? GetExecutablePath(Process process)
    {
        if (!OperatingSystem.IsWindows()) return process.MainModule?.FileName;
        // MainModule depends on loader/module enumeration and can be empty before
        // the new process initializes. Query the image on its exact kernel handle.
        var path = new StringBuilder(32768);
        var length = (uint)path.Capacity;
        if (!QueryFullProcessImageNameW(process.SafeHandle, 0, path, ref length))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        return path.ToString();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(
        SafeProcessHandle process, uint flags, StringBuilder executablePath, ref uint size);
}
