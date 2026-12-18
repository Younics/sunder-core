namespace Sunder.Host.Contracts;

public static class MacOsSupervisorBundle
{
    public const string Identifier = "dev.sunder.supervisor";
    private const string Name = "Sunder Supervisor.app";

    public static string ExecutablePath(string payloadDirectory)
        => Path.Combine(payloadDirectory, Name, "Contents", "MacOS", "Sunder.Host.Supervisor");

    public static string PayloadDirectory(string executableDirectory)
    {
        var macOs = new DirectoryInfo(Path.GetFullPath(executableDirectory));
        return macOs.Name == "MacOS" && macOs.Parent is { Name: "Contents", Parent: { Name: Name, Parent: { } payload } }
            ? payload.FullName : executableDirectory;
    }
}
