using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Microsoft.Extensions.DependencyInjection;
using Sunder.App.ViewModels;
using Sunder.App.Views;
using Sunder.Runtime.Contracts;

namespace Sunder.App.Services;

public sealed class ShellSession : IAsyncDisposable
{
    private readonly AppPackageSettingsNavigationService _settingsNavigationService;
    private readonly SunderUpdateService _updateService;
    private readonly PackageUpdateStartupCheckService _packageUpdateStartupCheckService;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly InitialWindowReveal _initialWindowReveal;
    private readonly InitialShellRenderWaiter _initialShellRenderWaiter;
    private readonly ShellUiWorkScheduler _shellUiWorkScheduler;
    private readonly DeveloperLogService? _developerLog;
    private readonly DevPackageOwnerSession? _devPackageOwnerSession;
    private readonly OwnedTaskObserver _tasks = new(nameof(ShellSession));
    private readonly AppPackageUiRecoveryCoordinator? _packageUiRecoveryCoordinator;
    private ServiceProvider? _serviceProvider;
    private AppSingleInstanceCoordinator? _singleInstanceCoordinator;
    private AboutSunderWindow? _aboutSunderWindow;
    private MacOsAppManagementGuide? _appManagementGuide;
    private MacOsAppManagementWindow? _appManagementWindow;
    private int _disposed;

    internal ShellSession(
        MainWindow mainWindow,
        MainWindowViewModel mainWindowViewModel,
        WindowLauncher windowLauncher,
        RuntimeEventSubscriptionService? runtimeEventSubscription,
        AppPackageSettingsNavigationService settingsNavigationService,
        PackageViewHostService packageViewHostService,
        SunderUpdateService updateService,
        PackageUpdateStartupCheckService packageUpdateStartupCheckService,
        IUiDispatcher uiDispatcher,
        InitialWindowReveal? initialWindowReveal = null,
        InitialShellRenderWaiter? initialShellRenderWaiter = null,
        DeveloperLogService? developerLog = null,
        DevPackageOwnerSession? devPackageOwnerSession = null
    )
    {
        MainWindow = mainWindow;
        MainWindowViewModel = mainWindowViewModel;
        WindowLauncher = windowLauncher;
        RuntimeEventSubscription = runtimeEventSubscription;
        _settingsNavigationService = settingsNavigationService;
        PackageViewHostService = packageViewHostService;
        _updateService = updateService;
        _packageUpdateStartupCheckService = packageUpdateStartupCheckService;
        _uiDispatcher = uiDispatcher;
        _initialWindowReveal = initialWindowReveal ?? new InitialWindowReveal();
        _initialShellRenderWaiter =
            initialShellRenderWaiter ?? new InitialShellRenderWaiter(uiDispatcher);
        _shellUiWorkScheduler = new ShellUiWorkScheduler();
        _developerLog = developerLog;
        _devPackageOwnerSession = devPackageOwnerSession;
        _packageUiRecoveryCoordinator = runtimeEventSubscription is null
            ? null
            : new AppPackageUiRecoveryCoordinator(
                packageViewHostService,
                runtimeEventSubscription,
                _tasks);
        MainWindow.HidingForClose += MainWindow_OnHidingForClose;
    }

    internal MainWindow MainWindow { get; }

    internal MainWindowViewModel MainWindowViewModel { get; }

    internal WindowLauncher WindowLauncher { get; }

    internal RuntimeEventSubscriptionService? RuntimeEventSubscription { get; }

    internal PackageViewHostService PackageViewHostService { get; }

    internal void AcceptServiceProvider(ServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.CompareExchange(ref _serviceProvider, serviceProvider, null) is not null)
        {
            throw new InvalidOperationException(
                "The shell session already owns an application service provider."
            );
        }
    }

    internal void AcceptSingleInstanceCoordinator(AppSingleInstanceCoordinator? coordinator)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _singleInstanceCoordinator = coordinator;
        coordinator?.SetLaunchRequestHandler(HandleForwardedLaunchRequestAsync);
    }

    internal Task StartRuntimeSubscriptionAsync(
        RuntimePackageSnapshot? initialSnapshot,
        IReadOnlyList<PackageUiSnapshotDescriptor> initialPackageSources,
        CancellationToken cancellationToken
    ) =>
        RuntimeEventSubscription?.StartAsync(
            WindowLauncher,
            initialSnapshot,
            initialPackageSources,
            cancellationToken
        ) ?? Task.CompletedTask;

    internal async Task PrepareForRevealAsync(
        LoadingWindow loadingWindow,
        CancellationToken cancellationToken
    )
    {
        await MainWindowViewModel
            .ActivateDeferredInitialHostedViewsAsync(
                async () =>
                {
                    // The native window can become visible during Show on platforms
                    // without concealment. Attach the saved selection before that call.
                    await _uiDispatcher.InvokeAsync(
                        () => _initialWindowReveal.ShowConcealed(MainWindow, loadingWindow),
                        cancellationToken).ConfigureAwait(false);
                    await _initialShellRenderWaiter.WaitForInitialViewsReadyAsync(
                        MainWindow, cancellationToken).ConfigureAwait(false);
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        await _initialShellRenderWaiter
            .WaitForRenderedAsync(MainWindow, cancellationToken)
            .ConfigureAwait(false);
    }

    internal async Task RevealAsync(
        IClassicDesktopStyleApplicationLifetime desktop,
        LoadingWindow loadingWindow,
        Action commitStartup,
        CancellationToken cancellationToken
    )
    {
        await _uiDispatcher
            .InvokeAsync(
                () =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    MainWindowViewModel.CompleteInitialReveal();
                    MainWindow.EnableStatePersistence();
                    _initialWindowReveal.Reveal(
                        MainWindow,
                        loadingWindow,
                        commitStartup,
                        () => desktop.MainWindow = MainWindow,
                        ReleaseRuntimePresentation
                    );
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        LogStartupVisibleTiming();
    }

    private void ReleaseRuntimePresentation()
    {
        try
        {
            RuntimeEventSubscription?.ReleasePresentation();
        }
        catch (Exception ex)
        {
            AppSessionLog.WriteError("Failed to release Runtime presentation after shell reveal.", ex);
        }
    }

    private static void LogStartupVisibleTiming()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            var processElapsed = DateTimeOffset.Now - process.StartTime;
            var startupElapsed = Stopwatch.GetElapsedTime(Program.StartupTimestamp);
            AppSessionLog.WriteInfo(
                $"Sunder main window became visible after {processElapsed.TotalMilliseconds:0} ms process time and {startupElapsed.TotalMilliseconds:0} ms startup time."
            );
        }
        catch (Exception ex)
        {
            AppSessionLog.WriteError("Failed to record shell visible timing.", ex);
        }
    }

    internal void StartPostRevealWork(bool openCoreShell, AppLaunchRequest initialLaunchRequest)
    {
        _tasks.Run(async token =>
        {
            do
            {
                var reconnecting = RuntimeEventSubscription?.ProcessPolicy?.PendingConnection is not null;
                await _uiDispatcher.InvokeAsync(() => MainWindowViewModel.ObserveConnectionAsync(reconnecting, token)).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
            } while (!token.IsCancellationRequested);
        }, "observing Host and Runtime status");
        MainWindowViewModel.StartPackageViewPreloading(
            _shellUiWorkScheduler.RunBelowInputPriorityAsync,
            _shellUiWorkScheduler.RunBelowInputPriorityAsync);
        var developerLog = _developerLog;
        if (developerLog is not null
            && ShouldStreamPackageLogs(openCoreShell, developerLog.IsEnabled))
        {
            developerLog.StartPackageLogStreaming();
        }
        _tasks.Run(
            cancellationToken => PackageViewHostService.CollectContentCacheGarbageAsync(cancellationToken),
            "cleaning the App package content cache"
        );
        _tasks.Run(token => _updateService.RunAutomaticChecksAsync(token), "checking for app updates");
        if (!openCoreShell)
        {
            try
            {
                _packageUpdateStartupCheckService.EnqueueStartupCheck();
            }
            catch (Exception ex)
            {
                AppSessionLog.WriteError("Failed to enqueue the startup package update check.", ex);
            }
        }

        if (OperatingSystem.IsMacOS() && !openCoreShell && _devPackageOwnerSession is null)
        {
            _appManagementGuide = _serviceProvider?.GetService<RuntimeAvailabilityManager>()?.CreateAppManagementGuide();
        }
        if (initialLaunchRequest.Kind != AppLaunchRequestKind.None)
        {
            _tasks.Run(
                cancellationToken =>
                    WindowLauncher.HandleLaunchRequestAsync(
                        initialLaunchRequest,
                        cancellationToken
                    ),
                "handling the initial launch request"
            );
        }
        else if (!openCoreShell && PackageViewHostService.RecoveringPackageIds.Count > 0)
        {
            WindowLauncher.ShowPackages();
        }
        else if (_appManagementGuide is { ShouldOffer: true } && MainWindow.IsVisible)
        {
            ShowAppManagementGuide();
        }
    }

    internal static bool ShouldStreamPackageLogs(bool openCoreShell, bool developerLogEnabled)
        => !openCoreShell && developerLogEnabled;

    internal bool TryHandleUnhandledException(Exception exception) =>
        Volatile.Read(ref _disposed) == 0
        && PackageViewHostService.TryHandleUnhandledException(exception);

    internal bool TryHandleUnobservedTaskException(Exception exception) =>
        Volatile.Read(ref _disposed) == 0
        && PackageViewHostService.TryHandleUnobservedTaskException(exception);

    internal void ShowSettings() => WindowLauncher.ShowSettings();

    internal void ShowStacks() => WindowLauncher.ShowStacks();

    internal void ShowPackages() => WindowLauncher.ShowPackages();

    internal bool HasAppManagementGuide => _appManagementGuide is not null;

    internal void ShowAppManagementGuide()
    {
        if (_appManagementGuide is null || Volatile.Read(ref _disposed) != 0) return;
        if (_appManagementWindow is not null)
        {
            _appManagementWindow.Activate();
            return;
        }
        var window = new MacOsAppManagementWindow(_appManagementGuide);
        _appManagementWindow = window;
        window.Closed += (_, _) => _appManagementWindow = null;
        // Keep the helper independent so dragging from it doesn't raise the
        // entire shell over System Settings.
        window.Show();
    }

    internal void ShowAboutSunderWindow()
    {
        if (_aboutSunderWindow is not null)
        {
            _aboutSunderWindow.Activate();
            return;
        }

        _aboutSunderWindow = new AboutSunderWindow();
        _aboutSunderWindow.Closed += AboutSunderWindow_OnClosed;
        if (MainWindow.IsVisible)
        {
            _aboutSunderWindow.Show(MainWindow);
        }
        else
        {
            _aboutSunderWindow.Show();
        }
    }

    internal void BeginShutdown() => MainWindowViewModel.StopPackageViewPreloading();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        BeginShutdown();
        // Persist the last visible arrangement before unrelated task/package
        // cleanup can consume shutdown budgets or tear down view selections.
        await BoundedCleanup.RunAsync(
            "saving the shell arrangement",
            () => _uiDispatcher.InvokeAsync(MainWindow.FlushShellStateAsync),
            AppShutdownBudgets.UiCleanup).ConfigureAwait(false);
        _packageUiRecoveryCoordinator?.Dispose();
        var ownedTasks = StartCleanup(_tasks.StopAsync);
        if (
            !await BoundedCleanup
                .RunAsync(
                    "stopping shell-owned tasks",
                    () => ownedTasks,
                    AppShutdownBudgets.OwnedTasks
                )
                .ConfigureAwait(false)
        )
        {
            DeferRemainingCleanup(ownedTasks, DisposeRuntimeSubscriptionAsync);
            return;
        }

        await DisposeRuntimeSubscriptionAsync().ConfigureAwait(false);
    }

    private async Task DisposeRuntimeSubscriptionAsync()
    {
        if (RuntimeEventSubscription is not null)
        {
            var subscription = StartCleanup(() => RuntimeEventSubscription.DisposeAsync().AsTask());
            if (
                !await BoundedCleanup
                    .RunAsync(
                        "stopping the Runtime event subscription",
                        () => subscription,
                        AppShutdownBudgets.RuntimeSubscription
                    )
                    .ConfigureAwait(false)
            )
            {
                DeferRemainingCleanup(subscription, DisposeBackgroundTasksAsync);
                return;
            }
        }

        await DisposeBackgroundTasksAsync().ConfigureAwait(false);
    }

    private async Task DisposeBackgroundTasksAsync()
    {
        var backgroundTasks = StartCleanup(() =>
            WindowLauncher.CancelBackgroundTasksAsync()
        );
        if (
            !await BoundedCleanup
                .RunAsync(
                    "cancelling shell background tasks",
                    () => backgroundTasks,
                    AppShutdownBudgets.BackgroundTasks
                )
                .ConfigureAwait(false)
        )
        {
            DeferRemainingCleanup(backgroundTasks, DisposePresentationAsync);
            return;
        }

        await DisposePresentationAsync().ConfigureAwait(false);
    }

    private async Task DisposePresentationAsync()
    {
        var presentation = StartCleanup(() => _uiDispatcher.InvokeAsync(ClosePresentation));
        if (
            !await BoundedCleanup
                .RunAsync(
                    "closing shell windows and detaching presentation",
                    () => presentation,
                    AppShutdownBudgets.UiCleanup
                )
                .ConfigureAwait(false)
        )
        {
            DeferRemainingCleanup(presentation, DisposePackageHostAsync);
            return;
        }

        await DisposePackageHostAsync().ConfigureAwait(false);
    }

    private async Task DisposePackageHostAsync()
    {
        var packageHost = StartCleanup(() => PackageViewHostService.DisposeAsync().AsTask());
        if (
            !await BoundedCleanup
                .RunAsync(
                    "disposing the App package host",
                    () => packageHost,
                    AppShutdownBudgets.PackageHost
                )
                .ConfigureAwait(false)
        )
        {
            DeferRemainingCleanup(packageHost, ReleaseDevPackageOwnerAsync);
            return;
        }

        await ReleaseDevPackageOwnerAsync().ConfigureAwait(false);
    }

    private async Task ReleaseDevPackageOwnerAsync()
    {
        if (_devPackageOwnerSession is not null)
        {
            var release = StartCleanup(() => _devPackageOwnerSession.ReleaseAsync());
            if (!await BoundedCleanup.RunAsync(
                "releasing the App dev package owner", () => release,
                AppShutdownBudgets.DevPackageOwnerRelease).ConfigureAwait(false))
            {
                DeferRemainingCleanup(release, DisposeServiceProviderAsync);
                return;
            }
        }

        await DisposeServiceProviderAsync().ConfigureAwait(false);
    }

    private async Task DisposeServiceProviderAsync()
    {
        var serviceProvider = Interlocked.Exchange(ref _serviceProvider, null);
        if (serviceProvider is not null)
        {
            await BoundedCleanup
                .RunAsync(
                    "disposing application services",
                    async () => await serviceProvider.DisposeAsync().ConfigureAwait(false),
                    AppShutdownBudgets.ServiceProvider
                )
                .ConfigureAwait(false);
        }

        CompleteCleanup();
    }

    private void CompleteCleanup()
    {
        try
        {
            _singleInstanceCoordinator?.Dispose();
        }
        catch (Exception ex)
        {
            AppSessionLog.WriteError(
                "Failed to dispose single-instance coordination during shutdown.",
                ex
            );
        }
        _singleInstanceCoordinator = null;
        _tasks.Dispose();
        GC.SuppressFinalize(this);
    }

    private void DeferRemainingCleanup(Task blockedCleanup, Func<Task> continueCleanup)
    {
        var deferredCleanup = ContinueCleanupAsync(blockedCleanup, continueCleanup);
        AppCleanupQuarantine.Retain(
            deferredCleanup,
            "completing ordered shell cleanup after an earlier budget expired"
        );
    }

    private static async Task ContinueCleanupAsync(Task blockedCleanup, Func<Task> continueCleanup)
    {
        try
        {
            await blockedCleanup.ConfigureAwait(false);
        }
        catch
        {
            // The bounded step already logged the failure; ordering can continue once it is terminal.
        }

        await continueCleanup().ConfigureAwait(false);
    }

    private static Task StartCleanup(Func<Task> cleanup)
    {
        try
        {
            return cleanup();
        }
        catch (Exception ex)
        {
            return Task.FromException(ex);
        }
    }

    private Task HandleForwardedLaunchRequestAsync(
        AppLaunchRequest request,
        CancellationToken cancellationToken
    )
    {
        if (_uiDispatcher.CheckAccess())
        {
            return WindowLauncher.HandleLaunchRequestAsync(request, cancellationToken);
        }

        return _uiDispatcher.InvokeAsync(async () =>
        {
            await WindowLauncher.HandleLaunchRequestAsync(request, cancellationToken);
            return true;
        });
    }

    private void ClosePresentation()
    {
        _settingsNavigationService.Detach(WindowLauncher);
        MainWindowViewModel.Dispose();
        MainWindow.HidingForClose -= MainWindow_OnHidingForClose;
        try
        {
            // Detach native package hosts while their original HWND/NSView/X11
            // parent still exists. Closing the top-level first lets the OS destroy
            // child handles before the browser session can park or retire them.
            MainWindow.Content = null;
            MainWindow.CloseForShutdown();
        }
        finally
        {
            MainWindow.DataContext = null;
        }

        WindowLauncher.CloseForShutdown();
        _appManagementWindow?.Close();
        CloseAboutSunderWindow();
    }

    private void MainWindow_OnHidingForClose(object? sender, EventArgs e)
    {
        _appManagementWindow?.Close();
        CloseAboutSunderWindow();
    }

    private void CloseAboutSunderWindow()
    {
        var window = _aboutSunderWindow;
        if (window is null)
        {
            return;
        }

        _aboutSunderWindow = null;
        window.Closed -= AboutSunderWindow_OnClosed;
        window.Close();
    }

    private void AboutSunderWindow_OnClosed(object? sender, EventArgs e)
    {
        if (_aboutSunderWindow is not null)
        {
            _aboutSunderWindow.Closed -= AboutSunderWindow_OnClosed;
            _aboutSunderWindow = null;
        }
    }
}
