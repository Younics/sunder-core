using Sunder.Package.Hosting;

namespace Sunder.App.Services;

internal static class AppPackageSessionDirectories
{
    private static readonly PackageSessionDirectories Sessions = new(
        Path.Combine(Path.GetTempPath(), "Sunder.App", "V1", "package-sessions"),
        AppPackageUiFaultPolicy.IsRecoverable,
        error => AppSessionLog.WriteError("Failed to clean up a stale app package session folder.", error));

    public static string CreateSessionFolder() => Sessions.Create();
    public static void CleanupStaleSessions() => Sessions.Cleanup();
    public static void ScheduleStaleSessionCleanup() => Sessions.ScheduleCleanup(CleanupStaleSessions);
    internal static void CleanupStaleSessions(string sessionRootPath) => Sessions.Cleanup(sessionRootPath);
}
