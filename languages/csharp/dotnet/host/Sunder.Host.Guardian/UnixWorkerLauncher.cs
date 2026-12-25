using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Sunder.Runtime.LocalState;

namespace Sunder.Host.Guardian;

// One short-lived launch gate. execve preserves the PID, session and group, and
// replaces the launcher completely. No shell, extra process or RPC forwarding.
internal static class UnixWorkerLauncher
{
    internal sealed record Recipe(string Path, string Directory, string[] Arguments, string[] Environment);
    internal const int MaximumRecipeBytes = 2 * 1024 * 1024;

    internal static int Run()
    {
        try
        {
            return RunCore();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException
                                       or Win32Exception or UnauthorizedAccessException or ArgumentException)
        {
            // Cancellation can close the control socket midway through a
            // recipe. Fail the launch without dumping its data to stderr.
            return 70;
        }
    }

    private static int RunCore()
    {
        UnixWorkerChannel.SetInherited(3, false);
        using var control = new FileStream(new SafeFileHandle(3, true), FileAccess.ReadWrite, 1);
        if (UnixProcessGroups.CreateSession() != Environment.ProcessId) return 70;
        control.Write(BitConverter.GetBytes(Environment.ProcessId));
        // Only the Runtime has the other end. It sends the recipe after durable
        // attachment; EOF before that point must never start package code.
        Span<byte> header = stackalloc byte[4];
        if (control.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length) return 0;
        var size = BitConverter.ToInt32(header);
        if (size is <= 0 or > MaximumRecipeBytes) return 64;
        var bytes = new byte[size];
        control.ReadExactly(bytes);
        var recipe = JsonSerializer.Deserialize<Recipe>(bytes);
        if (recipe is not { Path: not null, Directory: not null, Arguments: not null, Environment: not null }
            || !Path.IsPathFullyQualified(recipe.Path) || !Path.IsPathFullyQualified(recipe.Directory)
            || recipe.Path.Contains('\0') || recipe.Directory.Contains('\0')
            || recipe.Arguments.Any(value => value is null || value.Contains('\0'))
            || recipe.Environment.Any(value => value is null || value.Contains('\0'))) return 64;
        Directory.SetCurrentDirectory(recipe.Directory);
        control.WriteByte(1);
        // fd 3 is close-on-exec. An extra byte distinguishes exec errors from
        // success, which the Runtime also verifies against the native image.
        execve(recipe.Path, [recipe.Path, .. recipe.Arguments, null], [.. recipe.Environment, null]);
        control.WriteByte(0);
        return 71;
    }

    [DllImport("libc")]
    private static extern int execve(string path, [In] string?[] arguments, [In] string?[] environment);
}
