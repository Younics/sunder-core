using System.Runtime.InteropServices;
using Sunder;

// The runtime looks for this exact type in the global namespace. This runs
// inside the verified dotnet launcher, including for already installed Workers.
internal static class StartupHook
{
    public static void Initialize()
    {
        if (!OperatingSystem.IsMacOS()) return;
        // .NET and libc keep separate environment views on macOS. Neither
        // managed code nor a native child should inherit our bootstrap hook.
        _ = unsetenv(MacOsProcessDisplay.StartupHooks);
        Environment.SetEnvironmentVariable(MacOsProcessDisplay.StartupHooks, null);
        AppContext.SetData("STARTUP_HOOKS", null);
        if (Environment.GetEnvironmentVariable("SUNDER_PACKAGE_ID") is { } packageId)
            MacOsProcessDisplay.Register(MacOsProcessDisplay.WorkerName(packageId));
    }

    [DllImport("/usr/lib/libSystem.B.dylib")]
    private static extern int unsetenv(string name);
}
