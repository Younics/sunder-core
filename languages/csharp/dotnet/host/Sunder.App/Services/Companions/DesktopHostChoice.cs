using Sunder.App.Models;
using Sunder.Companions;

namespace Sunder.App.Services;

// Remember the chooser independently of the local layout. Opening the chooser
// does not contact any Host or unlock any credentials.
internal static class DesktopHostChoice
{
    internal const string Remote = "--remote";
    internal const string Local = "--local";

    internal static bool UseRemote(string root, AppStartupOptions options)
    {
        if (options.RemoteHosts is { } selected) return selected;
        // Explicit development launches and the independent background service
        // take priority. Inherited environment variables cannot change modes.
        if (options.Login == LoginMode.Background || options.HasLocalLaunchArguments) return false;
        try
        {
            // Don't create a companion directory or lease for local-only use.
            if (!Path.Exists(Path.Combine(root, "companions"))) return false;
            using var file = new CompanionStateFile(root, "desktop");
            return file.Read<Choice>() is { RemoteHosts: true } or { Version: not 1 };
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            // An unreadable preference must not silently launch a local Host.
            return true;
        }
    }

    internal static void Save(string root, bool remote)
    {
        using var file = new CompanionStateFile(root, "desktop");
        file.Commit(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Choice(1, remote), CompanionStateFile.Options));
    }

    private sealed record Choice(int Version, bool RemoteHosts);
}
