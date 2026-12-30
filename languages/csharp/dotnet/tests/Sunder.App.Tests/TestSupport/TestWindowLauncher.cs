using Sunder.App.Services;

namespace Sunder.App.Tests.TestSupport;

internal sealed class TestWindowLauncher : IWindowLauncher
{
    public int StacksOpened { get; private set; }
    public int PackagesOpened { get; private set; }

    public void ShowSettings(IReadOnlyDictionary<string, string?>? parameters = null) { }

    public Task<bool> ShowPackageSettingsAsync(
        string packageId,
        IReadOnlyDictionary<string, string?>? parameters = null,
        CancellationToken cancellationToken = default
    ) => Task.FromResult(false);

    public void ShowPackages() => PackagesOpened++;

    public void ShowStacks() => StacksOpened++;

    public void ShowDeveloperLogs() { }

    public void CloseForShutdown() { }
}
