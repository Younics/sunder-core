namespace Sunder;

internal static class MacOsSupervisorBundle
{
    public const string Identifier = "dev.sunder.supervisor";
    private const string Name = "Sunder Supervisor.app";
    private const string RuntimeName = "Sunder Runtime.app";

    public static string BundlePath(string payloadDirectory) => Path.Combine(payloadDirectory, Name);

    public static string ExecutablePath(string payloadDirectory)
        => Path.Combine(BundlePath(payloadDirectory), "Contents", "MacOS", "Sunder.Host.Supervisor");

    internal static string RuntimeExecutablePath(string runtimeDirectory)
        => Path.Combine(runtimeDirectory, RuntimeName, "Contents", "MacOS", "Sunder.Runtime.Host");

    internal static string RuntimeWorkingDirectory(string executable)
    {
        // Keep the Runtime content root beside appsettings.json and the managed
        // entry point, including when the apphost lives in Contents/MacOS.
        var directory = new FileInfo(executable).Directory!;
        return directory is { Name: "MacOS", Parent: { Name: "Contents", Parent.Name: RuntimeName } contents }
            && Path.GetFileName(executable) == "Sunder.Runtime.Host"
            ? Path.Combine(contents.FullName, "Resources")
            : directory.FullName;
    }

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
    {
        if (Path.GetDirectoryName(assemblyPath) is not { } directory) return null;
        var folder = new DirectoryInfo(directory);
        if (folder is { Name: "Resources", Parent: { Name: "Contents", Parent: { Name: RuntimeName } runtime } }
            && runtime.Parent is { Name: "RuntimeHost", Parent: { Name: "Resources" } outer }
            && ContainingBundle(outer) is not null)
            return runtime.FullName;
        // Older desktop payloads used the Supervisor's icon directly.
        return folder is { Name: "RuntimeHost", Parent: { Name: "Resources" } resources }
            ? ContainingBundle(resources)?.FullName : null;
    }

    private static DirectoryInfo? ContainingBundle(DirectoryInfo folder)
        => folder.Name is "MacOS" or "Resources"
           && folder.Parent is { Name: "Contents", Parent: { Name: Name } bundle }
            ? bundle : null;
}
