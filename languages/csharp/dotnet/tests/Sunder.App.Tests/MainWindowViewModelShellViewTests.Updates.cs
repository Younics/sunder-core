using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Sunder.App.Services;
using Sunder.App.Tests.TestSupport;
using Sunder.App.ViewModels;
using Sunder.App.Views;
using Sunder.App.Views.Controls;
using Sunder.Companions;
using Sunder.Core.TestSupport;
using Velopack;
using Velopack.Locators;
using Xunit;

namespace Sunder.App.Tests;

public sealed partial class MainWindowViewModelShellViewTests
{
    [Fact]
    public Task WelcomeOpensStacksAndDismissedAppUpdatesRemainInTheToolbar() =>
        HeadlessAppCollection.DispatchAsync(async () =>
        {
            using var temp = TemporaryDirectoryScope.Create("sunder-update-prompt");
            var manager = new TestUpdateManager(temp.RootPath) { Version = "2.0.0-beta.1+first" };
            var service = CreateUpdateService(temp, manager);
            var launcher = new TestWindowLauncher();
            using var shell = CreateHarness(temp.RootPath, new EmptyRuntimeApiClientFactory(), PackageViewHostService.Empty,
                initialViews: [], initialState: new(), updateService: service, windowLauncher: launcher, preserveStateForRestart: true);
            var window = new MainWindow { DataContext = shell.ViewModel };
            window.Show();
            try
            {
                Button ButtonWithLabel(string label) =>
                    window.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, label));
                ManagementWindowAssert.Click(window, ButtonWithLabel("Browse Stacks"));
                Assert.Equal(1, launcher.StacksOpened);
                ManagementWindowAssert.Click(window, ButtonWithLabel("Browse Packages"));
                Assert.Equal(1, launcher.PackagesOpened);
                var runtime = Assert.Single(window.GetVisualDescendants().OfType<RuntimeStatusButton>());
                runtime.Connections = new CompanionConnections(new NativeCompanionProfiles(temp.RootPath));
                var devices = Assert.IsType<Flyout>(Assert.IsType<Button>(runtime.Content).Flyout);
                ManagementWindowAssert.Click(window, ButtonWithLabel("Pair a device"));
                Assert.True(devices.IsOpen);
                var picker = Assert.IsType<DevicePickerViewModel>(Assert.IsType<DevicePicker>(devices.Content).DataContext);
                Assert.True(Assert.Single(picker.Rows).Selected);
                devices.Hide();

                var reminder = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                    button => button.Command == shell.ViewModel.ReopenAppUpdatePromptCommand);
                Assert.False(reminder.IsEffectivelyVisible);
                await service.CheckForUpdatesAsync();
                var later = ButtonWithLabel("Not yet");
                ManagementWindowAssert.Click(window, later);
                Assert.True(reminder.IsEffectivelyVisible);
                Assert.False(later.IsEffectivelyVisible);
                Assert.InRange(runtime.TranslatePoint(default, window)!.Value.X
                    - reminder.TranslatePoint(new Point(reminder.Bounds.Width, 0), window)!.Value.X, 0, 10);

                manager.Offline = true;
                await service.CheckForUpdatesAsync();
                Assert.True(reminder.IsEffectivelyVisible);
                manager.Offline = false;
                await service.CheckForUpdatesAsync();
                Assert.False(later.IsEffectivelyVisible);
                ManagementWindowAssert.Click(window, reminder);
                Assert.True(later.IsEffectivelyVisible);
                Assert.False(reminder.IsEffectivelyVisible);
                ManagementWindowAssert.Click(window, later);

                // Same release and prerelease numbers, distinct full version.
                manager.Version = "2.0.0-beta.1+second";
                await service.CheckForUpdatesAsync();
                Assert.Contains(manager.Version, shell.ViewModel.UpdatePromptMessage);
                Assert.True(later.IsEffectivelyVisible);
            }
            finally { window.CloseForShutdown(); }

            var restartedService = CreateUpdateService(temp, manager);
            using var restarted = new AppUpdatePromptViewModel(restartedService, action => action());
            await restartedService.CheckForUpdatesAsync();
            Assert.True(restarted.ShowAppUpdateButton); // The second prompt was shown but never dismissed.
            manager.Version = "2.0.0-beta.1+first";
            await restartedService.CheckForUpdatesAsync();
            Assert.False(restarted.ShowUpdatePrompt);
            Assert.True(restarted.ShowAppUpdateButton);
            manager.Version = null;
            await restartedService.CheckForUpdatesAsync();
            Assert.False(restarted.ShowAppUpdateButton);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticAppChecksUseTheSavedIntervalAndStageEachOptedInDownloadOnce(bool fromDesktop)
    {
        using var temp = TemporaryDirectoryScope.Create("sunder-update-schedule");
        var manager = new TestUpdateManager(temp.RootPath);
        var service = CreateUpdateService(temp, manager);
        var settings = new SettingsUpdateViewModel(new SettingsUpdateCoordinator(service));
        settings.LoadSettings();
        Assert.Equal("60", settings.CheckIntervalMinutesText);
        using var prompt = new AppUpdatePromptViewModel(service, action => action());
        var clock = new ManualTimeProvider();
        using var stop = new CancellationTokenSource();
        var checks = service.RunAutomaticChecksAsync(stop.Token, clock, deferFirstCheck: fromDesktop);
        try
        {
            if (fromDesktop)
            {
                clock.Advance(TimeSpan.FromMinutes(59));
                Assert.Equal(0, manager.Checks);
                clock.Advance(TimeSpan.FromMinutes(1));
                await AsyncAssert.WaitForConditionAsync(() => manager.Checks == 1);
            }
            Assert.Equal(1, manager.Checks);
            manager.Version = "2.0.0";
            clock.Advance(TimeSpan.FromMinutes(59));
            Assert.Equal(1, manager.Checks);
            clock.Advance(TimeSpan.FromMinutes(1));
            await AsyncAssert.WaitForConditionAsync(() => prompt.ShowUpdatePrompt);
            Assert.Equal(2, manager.Checks);
            prompt.DismissPrompt();

            settings.CheckIntervalMinutesText = "5";
            settings.DownloadUpdatesAutomatically = true;
            Assert.True((await settings.SaveSettingsAsync()).Success);
            clock.Advance(TimeSpan.FromMinutes(4));
            Assert.Equal(2, manager.Checks);
            clock.Advance(TimeSpan.FromMinutes(1));
            await AsyncAssert.WaitForConditionAsync(() => manager.Downloads == 1);
            Assert.False(prompt.ShowUpdatePrompt);
            Assert.False(prompt.ShowAppUpdateButton);
            clock.Advance(TimeSpan.FromMinutes(5));
            await AsyncAssert.WaitForConditionAsync(() => manager.Checks == 4);
            Assert.Equal(1, manager.Downloads);
            manager.Version = "2.1.0";
            clock.Advance(TimeSpan.FromMinutes(5));
            await AsyncAssert.WaitForConditionAsync(() => manager.Downloads == 2);
            Assert.False(prompt.ShowUpdatePrompt);
        }
        finally
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checks);
        }
        Assert.Equal(0, clock.PendingTimerCount);
    }

    [Fact]
    public async Task CheckingAgainDoesNotInterruptAnInstallOrHideItsFailure()
    {
        using var temp = TemporaryDirectoryScope.Create("sunder-update-install");
        var download = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new TestUpdateManager(temp.RootPath) { Version = "2.0.0", DownloadInProgress = download.Task };
        var service = CreateUpdateService(temp, manager);
        using var prompt = new AppUpdatePromptViewModel(service, action => action());
        await service.CheckForUpdatesAsync();
        var install = prompt.InstallAvailableUpdateAsync(default);
        var check = service.CheckForUpdatesAsync();
        Assert.False(check.IsCompleted);
        Assert.Equal(1, manager.Checks);
        prompt.DismissPrompt();
        Assert.True(prompt.IsUpdateActionBusy && prompt.ShowUpdatePrompt);
        download.SetException(new IOException("Download interrupted"));
        await Task.WhenAll(install, check);
        Assert.Equal(2, manager.Checks);
        Assert.Contains("Download interrupted", prompt.UpdatePromptStatus);
        Assert.True(prompt.CanInstallAppUpdate);
    }

    private static SunderUpdateService CreateUpdateService(TemporaryDirectoryScope temp, UpdateManager manager) =>
        new(new SunderAppSettings(null, "https://github.com/Younics/sunder-core", true),
            new AppUpdateSettingsService(temp.GetPath("update-settings.json")), manager);

    private sealed class TestUpdateManager(string directory) : UpdateManager(directory,
        locator: new TestVelopackLocator("Sunder", "1.0.0", directory))
    {
        private VelopackAsset? _downloaded;
        public string? Version { get; set; }
        public bool Offline { get; set; }
        public Task DownloadInProgress { get; init; } = Task.CompletedTask;
        public int Checks { get; private set; }
        public int Downloads { get; private set; }
        public override VelopackAsset? UpdatePendingRestart => _downloaded;

        public override Task<UpdateInfo?> CheckForUpdatesAsync()
        {
            Checks++;
            if (Offline) throw new HttpRequestException("Release feed unavailable");
            return Task.FromResult(Version is null ? null : new UpdateInfo(new VelopackAsset { Version = SemanticVersion.Parse(Version) }, false));
        }

        public override async Task DownloadUpdatesAsync(UpdateInfo updates, Action<int>? progress = null, CancellationToken cancelToken = default)
        {
            Downloads++;
            await DownloadInProgress.WaitAsync(cancelToken);
            _downloaded = updates.TargetFullRelease;
        }
    }
}
