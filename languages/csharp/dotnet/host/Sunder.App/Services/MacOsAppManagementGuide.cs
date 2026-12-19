namespace Sunder.App.Services;

internal sealed class MacOsAppManagementGuide(Func<string?> getVerifiedBundle, string stateRoot)
{
    internal static readonly Uri SettingsUri =
        new("x-apple.systempreferences:com.apple.settings.PrivacySecurity.extension?Privacy_AppBundles");

    // macOS has no public, non-prompting App Management preflight for another
    // process. This records only the user's choice about the guide. Never use
    // it to authorize an operation or infer the result of a drop.
    private readonly string _acknowledgement =
        Path.Combine(stateRoot, $"{MacOsSupervisorBundle.Identifier}.app-management-guide");

    internal bool ShouldOffer => !File.Exists(_acknowledgement);

    internal void Acknowledge()
    {
        AppLocalState.EnsureInitialized(stateRoot);
        if (ShouldOffer)
            File.Open(_acknowledgement, FileMode.CreateNew, FileAccess.Write, FileShare.None).Dispose();
    }

    internal async Task<string> VerifyBundleAsync(CancellationToken token)
    {
        var path = await Task.Run(getVerifiedBundle, token).ConfigureAwait(false);
        if (path is null)
            throw new InvalidDataException("The active Sunder Supervisor has changed since startup.");

        var runner = new HostServiceCommandRunner();
        var app = await runner.RunAsync("/usr/bin/codesign", ["-dr-", Environment.ProcessPath!], token)
            .ConfigureAwait(false);
        var requirement = SupervisorRequirement(app.StandardOutput);
        if (app.ExitCode != 0 || app.StandardOutputTruncated || requirement is null
            || (await runner.RunAsync("/usr/bin/codesign",
                ["--verify", "--deep", "--strict", "-R=" + requirement, path], token).ConfigureAwait(false)).ExitCode != 0)
            throw new InvalidDataException("The active Supervisor does not match Sunder's signing identity.");
        return path;
    }

    internal static string? SupervisorRequirement(string display)
    {
        const string prefix = "designated => identifier \"com.younics.sunder\" and anchor apple generic and ";
        var line = display.Split('\n', StringSplitOptions.TrimEntries)
            .FirstOrDefault(value => value.StartsWith(prefix, StringComparison.Ordinal));
        if (line is null || !line.Contains("certificate leaf[subject.OU] = ", StringComparison.Ordinal)
            || line.Contains("cdhash", StringComparison.Ordinal))
            return null;
        return $"identifier \"{MacOsSupervisorBundle.Identifier}\" and anchor apple generic and {line[prefix.Length..]}";
    }
}
