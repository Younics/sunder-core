namespace Sunder;

internal static class MacOsSupervisorBundle
{
    public const string Identifier = "dev.sunder.supervisor";
    private const string Name = "Sunder Supervisor.app";

    public static string ExecutablePath(string payloadDirectory)
        => Path.Combine(payloadDirectory, Name, "Contents", "MacOS", "Sunder.Host.Supervisor");

    public static string PayloadDirectory(string directory)
    {
        // launchd sees the native apphost; AppContext sees the managed entry point.
        var folder = new DirectoryInfo(Path.GetFullPath(directory));
        return folder.Name is "MacOS" or "Resources"
            && folder.Parent is { Name: "Contents", Parent: { Name: Name, Parent: { } payload } }
            ? payload.FullName : directory;
    }
}
