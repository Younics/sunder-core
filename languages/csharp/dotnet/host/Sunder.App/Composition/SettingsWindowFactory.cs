using Sunder.App.Models;
using Sunder.App.Services;
using Sunder.App.ViewModels;
using Sunder.App.Views;
using Sunder.Runtime.Contracts;

namespace Sunder.App.Composition;

public sealed class SettingsWindowFactory(
    IRuntimeApiClientFactory runtimeApiClientFactory,
    CliInstallationService cliInstallationService,
    SunderUpdateService updateService,
    BackgroundTaskQueueService backgroundTaskQueue,
    ShellStateService shellStateService,
    ShellState shellState,
    AppRuntimeResourcePolicySettingsService runtimeResourcePolicySettingsService,
    IRuntimeResourcePolicyStatusSource runtimeResourcePolicyStatusSource,
    IThemeManager themeManager,
    NotificationCenterService notificationCenter)
{
    internal SettingsWindow Create(
        PackageViewHostService packageViewHostService,
        Action<double, double>? persistBackgroundTaskPopoverSize,
        Func<RuntimePackageStamp, CancellationToken, Task<PackagePresentationResult>>? waitForPresentation = null,
        IRuntimeExecutionRuntimeStatusSource? runtimeStatusSource = null)
    {
        var window = new SettingsWindow(shellStateService, shellState);
        var runtimes = new SettingsPackageRuntimesViewModel(
            runtimeApiClientFactory.CreateClient<IRuntimeExecutionRuntimeManagementClient>(),
            (review, token) => RuntimeManagementDialogs.ShowAsync(window, review, token),
            backgroundTaskQueue,
            () => runtimeApiClientFactory.CreateClient<IRuntimeExecutionRuntimeManagementClient>(),
            waitForPresentation: waitForPresentation,
            changes: runtimeStatusSource);
        window.DataContext = new SettingsWindowViewModel(
                runtimeApiClientFactory.CreateClient<IRuntimePackageSettingsClient>(),
                packageViewHostService,
                cliInstallationService,
                updateService,
                backgroundTaskQueue,
                shellState.BackgroundTaskPopoverWidth,
                shellState.BackgroundTaskPopoverHeight,
                persistBackgroundTaskPopoverSize,
                runtimeResourcePolicySettingsService,
                runtimeResourcePolicyStatusSource,
                runtimes,
                new SettingsAppearanceViewModel(themeManager, id => shellStateService.Update(shellState, state => state.ThemeId = id)),
                new SettingsNotificationsViewModel(notificationCenter),
                shellState.KeepPackageWorkersRunningAfterQuit,
                keep => shellStateService.Update(shellState, state => state.KeepPackageWorkersRunningAfterQuit = keep));
        return window;
    }
}
