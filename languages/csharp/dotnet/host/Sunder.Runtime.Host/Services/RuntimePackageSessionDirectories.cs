using Sunder.Package.Hosting;

namespace Sunder.Runtime.Host.Services;

internal static class RuntimePackageSessionDirectories
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "Sunder.Runtime.Host", "V1");
    private static readonly PackageSessionDirectories Sessions = new(
        Path.Combine(Root, "installed-sessions"), static error => error is not OutOfMemoryException);

    public static string CreateInstalledSessionFolder() => Sessions.Create();
    public static void ScheduleStaleSessionCleanup() => Sessions.ScheduleCleanup(CleanupStaleSessions);
    internal static void CleanupStaleSessions(string sessionKindRootPath) => Sessions.Cleanup(sessionKindRootPath);

    public static void CleanupStaleSessions()
    {
        Sessions.Cleanup(Path.Combine(Root, "dev-sessions"));
        Sessions.Cleanup();
    }
}
