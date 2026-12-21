namespace Sunder;

internal static class MacOsSupervisorBundle
{
    public const string Identifier = "dev.sunder.supervisor";
    private const string Name = "Sunder Supervisor.app";

    public static string BundlePath(string payloadDirectory) => Path.Combine(payloadDirectory, Name);

    public static string ExecutablePath(string payloadDirectory)
        => Path.Combine(BundlePath(payloadDirectory), "Contents", "MacOS", "Sunder.Host.Supervisor");

    // Revealing the Supervisor in Finder can create this file between staging
    // and launch. Never exclude metadata inside the signed bundle.
    public static bool IsFinderMetadata(string payloadDirectory, string file)
        => OperatingSystem.IsMacOS()
            && string.Equals(file, Path.Combine(payloadDirectory, ".DS_Store"), StringComparison.Ordinal);

    public static string PayloadDirectory(string directory)
    {
        // launchd sees the native apphost; AppContext sees the managed entry point.
        return ContainingBundle(new DirectoryInfo(directory))?.Parent?.FullName ?? directory;
    }

    internal static string? RuntimeBundlePath(string assemblyPath)
        => Path.GetDirectoryName(assemblyPath) is { } directory
            && new DirectoryInfo(directory) is { Name: "RuntimeHost", Parent: { Name: "Resources" } resources }
                ? ContainingBundle(resources)?.FullName : null;

    private static DirectoryInfo? ContainingBundle(DirectoryInfo folder)
        => folder.Name is "MacOS" or "Resources"
           && folder.Parent is { Name: "Contents", Parent: { Name: Name } bundle }
            ? bundle : null;
}
