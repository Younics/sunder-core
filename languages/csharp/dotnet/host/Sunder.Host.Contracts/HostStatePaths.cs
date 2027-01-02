namespace Sunder.Host.Contracts;

public static class HostStatePaths
{
    public static string GetDefaultRootPath()
    {
        var configured = Environment.GetEnvironmentVariable("SUNDER_HOST_STATE_ROOT");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        // A fresh Linux profile may have no XDG data directory yet. Never
        // resolve Host state relative to the process working directory.
        var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            OperatingSystem.IsLinux() ? Environment.SpecialFolderOption.DoNotVerify : Environment.SpecialFolderOption.None);
        if (!Path.IsPathFullyQualified(data))
        {
            throw new InvalidOperationException("The current user's local application data directory is unavailable.");
        }
        return Path.Combine(data, "Sunder", "host", "v1");
    }
}
