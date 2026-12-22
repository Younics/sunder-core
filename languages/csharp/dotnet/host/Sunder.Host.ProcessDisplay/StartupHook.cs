using System.Runtime.InteropServices;
using Sunder;

// The runtime looks for this exact type in the global namespace. This runs
// inside the verified dotnet launcher, including for already installed Workers.
internal static class StartupHook
{
    internal const string StartupHooks = "DOTNET_STARTUP_HOOKS";
    internal static string WorkerName(string packageId) => $"Sunder Worker ({packageId})";

    public static void Initialize()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        // Clear both environment views before package code or native children run.
        _ = unsetenv(StartupHooks);
        Environment.SetEnvironmentVariable(StartupHooks, null);
        AppContext.SetData("STARTUP_HOOKS", null);
        if (Environment.GetEnvironmentVariable("SUNDER_PACKAGE_ID") is not { } packageId) return;
        if (OperatingSystem.IsLinux()) LinuxProcessDisplayName.Set("Sunder Worker");
        else MacOsProcessDisplay.Register(WorkerName(packageId));
    }

    [DllImport("libc")]
    private static extern int unsetenv(string name);
}
