using System.Diagnostics;
using System.Globalization;
using Sunder.App.Models;

namespace Sunder.App.Services;

internal static class AppRecoveryRestart
{
    private const string PreviousProcess = "SUNDER_APP_RESTART_PARENT";
    private const string HostTicket = "SUNDER_APP_RESTART_SELECTION";

    internal static Guid? ReadHostTicket()
    {
        var raw = Environment.GetEnvironmentVariable(HostTicket);
        Environment.SetEnvironmentVariable(HostTicket, null);
        return Guid.TryParseExact(raw, "N", out var ticket) ? ticket : null;
    }

    // The old process may still own its single-instance mutex after the desktop lifetime returns.
    internal static bool WaitForPreviousProcess()
    {
        var value = Environment.GetEnvironmentVariable(PreviousProcess);
        if (value is null) return true;
        Environment.SetEnvironmentVariable(PreviousProcess, null);
        if (!int.TryParse(value, CultureInfo.InvariantCulture, out var pid) || pid <= 0 || pid == Environment.ProcessId)
            return true;
        try
        {
            using var previous = Process.GetProcessById(pid);
            return previous.WaitForExit(TimeSpan.FromSeconds(30));
        }
        catch (ArgumentException) { return true; } // Already exited.
        catch (InvalidOperationException) { return true; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    internal static void Start(AppStartupOptions options, Uri runtimeUrl)
        => Start(start =>
        {
            // Preserve the active connection and development options, never replay an install link.
            start.ArgumentList.Add($"--runtime-url={RuntimeConnectionInfo.Normalize(runtimeUrl).AbsoluteUri}");
            if (options.RuntimeHostPath is { } host) start.ArgumentList.Add($"--runtime-host-path={host}");
            foreach (var folder in options.DevPackageFolders) start.ArgumentList.Add($"--dev-package={folder}");
            if (options.WatchDevPackages) start.ArgumentList.Add("--watch");
        });

    internal static void SwitchHost(bool remote, Guid? ticket)
        => Start(start =>
        {
            start.ArgumentList.Add(remote ? DesktopHostChoice.Remote : DesktopHostChoice.Local);
            if (remote && ticket is { } id) start.Environment[HostTicket] = id.ToString("N");
        });

    private static void Start(Action<ProcessStartInfo> configure)
    {
        try
        {
            var path = OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("APPIMAGE") is { } image && File.Exists(image)
                ? image : Environment.ProcessPath ?? throw new InvalidOperationException("Sunder executable unavailable.");
            var start = new ProcessStartInfo(path) { UseShellExecute = false };
            start.Environment[PreviousProcess] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
            if (string.Equals(Path.GetFileNameWithoutExtension(path), "dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(Program).Assembly.Location);
            configure(start);
            using var child = Process.Start(start);
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            AppSessionLog.WriteError("Could not restart Sunder. Reopen Desktop to continue.", error);
        }
    }
}
