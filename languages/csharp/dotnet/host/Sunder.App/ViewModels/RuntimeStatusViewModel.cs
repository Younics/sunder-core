using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Sunder.App.Services;
using Sunder.Host.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Avalonia.Theming;

namespace Sunder.App.ViewModels;

public sealed partial class RuntimeStatusViewModel : ViewModelBase
{
    private static IBrush? RuntimeReadyBrush => ResolveThemeBrush(SunderThemeKeys.SuccessBrush);
    private static IBrush? RuntimeWarningBrush => ResolveThemeBrush(SunderThemeKeys.WarningBrush);
    private static IBrush? RuntimeErrorBrush => ResolveThemeBrush(SunderThemeKeys.DangerBrush);
    private static IBrush? RuntimeUnavailableBrush => ResolveThemeBrush(SunderThemeKeys.ForegroundMutedBrush);
    private static IBrush? RuntimeBusyBrush => ResolveThemeBrush(SunderThemeKeys.AccentBrush);

    private readonly RuntimeConnectionState _runtimeConnectionState;
    private readonly IRuntimeApiClientFactory _runtimeApiClientFactory;
    private readonly RuntimeAvailabilityManager _runtimeAvailabilityManager;
    private readonly Action<Uri> _persistPreferredRuntimeUrl;
    private readonly Func<Uri, CancellationToken, Task> _startRuntimeAsync;
    private readonly SemaphoreSlim _operationSemaphore = new(1, 1);
    private int _failedObservations;
    private long? _observedGeneration;
    private int _healthyObservations;

    public RuntimeStatusViewModel(
        RuntimeConnectionState runtimeConnectionState,
        IRuntimeApiClientFactory runtimeApiClientFactory,
        RuntimeAvailabilityManager runtimeAvailabilityManager,
        string initialSystemStatusText,
        SystemStatusResponse? initialSystemStatus,
        IReadOnlyList<string> startupErrors,
        Action<Uri> persistPreferredRuntimeUrl,
        Func<Uri, CancellationToken, Task>? startRuntimeAsync = null)
    {
        _runtimeConnectionState = runtimeConnectionState;
        _runtimeApiClientFactory = runtimeApiClientFactory;
        _runtimeAvailabilityManager = runtimeAvailabilityManager;
        _persistPreferredRuntimeUrl = persistPreferredRuntimeUrl;
        _startRuntimeAsync = startRuntimeAsync ?? _runtimeAvailabilityManager.EnsureStartedAsync;
        SystemStatusText = initialSystemStatusText;
        RuntimeAddressText = _runtimeConnectionState.RuntimeUrl.AbsoluteUri;
        ApplyInitialRuntimeState(initialSystemStatus, startupErrors);
    }

    public bool CanManageRuntime => !IsRuntimeBusy;

    public string ConnectedRuntimeAddress => _runtimeConnectionState.RuntimeUrl.AbsoluteUri;

    public bool ShowRuntimeAddressEditor => !IsRuntimeRunning;

    public bool ShowApplyRuntimeButton => !IsRuntimeRunning;

    public bool ShowStartRuntimeButton => IsHostOnline && !IsRuntimeRunning;

    public bool ShowStopRuntimeButton => IsHostOnline && IsRuntimeRunning;
    public bool ShowStartHostButton => !IsHostOnline && !IsRuntimeRunning && _runtimeConnectionState.RuntimeUrl.IsLoopback;
    public bool ShowRestartRuntimeButton => IsHostOnline && IsRuntimeRunning;

    [ObservableProperty]
    private bool _isHostOnline;

    [ObservableProperty]
    private string _hostStatusText = "Checking...";

    public bool ShowRuntimeError => !string.IsNullOrWhiteSpace(RuntimeLastError);

    [ObservableProperty]
    private string _systemStatusText = "System Ready";

    [ObservableProperty]
    private string _runtimeAddressText = string.Empty;

    [ObservableProperty]
    private string _runtimeName = "Sunder Server";

    [ObservableProperty]
    private string _runtimeVersion = "Unknown";

    [ObservableProperty]
    private string _runtimeStatusText = "Runtime unavailable";

    [ObservableProperty]
    private string _runtimeLastError = string.Empty;

    [ObservableProperty]
    private bool _isRuntimeRunning;

    [ObservableProperty]
    private bool _isRuntimeReady;

    [ObservableProperty]
    private bool _isRuntimeBusy;

    [ObservableProperty]
    private IBrush? _runtimeStatusBrush = RuntimeUnavailableBrush;

    partial void OnIsRuntimeBusyChanged(bool value) => OnPropertyChanged(nameof(CanManageRuntime));

    partial void OnIsRuntimeRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowRuntimeAddressEditor));
        OnPropertyChanged(nameof(ShowApplyRuntimeButton));
        NotifyLifecycleControls();
    }

    partial void OnIsHostOnlineChanged(bool value) => NotifyLifecycleControls();

    private void NotifyLifecycleControls()
    {
        OnPropertyChanged(nameof(ShowStartRuntimeButton));
        OnPropertyChanged(nameof(ShowStopRuntimeButton));
        OnPropertyChanged(nameof(ShowStartHostButton));
        OnPropertyChanged(nameof(ShowRestartRuntimeButton));
    }

    partial void OnRuntimeLastErrorChanged(string value) => OnPropertyChanged(nameof(ShowRuntimeError));

    public async Task RefreshRuntimeAsync(CancellationToken cancellationToken = default)
    {
        await _operationSemaphore.WaitAsync(cancellationToken);
        try
        {
            if (ShowRuntimeAddressEditor && !TrySyncRuntimeAddressFromText(persistPreference: false))
            {
                return;
            }

            await RefreshRuntimeStateAsync(cancellationToken);
        }
        finally
        {
            _operationSemaphore.Release();
        }
    }

    public async Task ApplyRuntimeAddressAsync(CancellationToken cancellationToken = default)
    {
        await _operationSemaphore.WaitAsync(cancellationToken);
        try
        {
            if (!TrySyncRuntimeAddressFromText(persistPreference: true))
            {
                return;
            }

            await RefreshRuntimeStateAsync(cancellationToken);
        }
        finally
        {
            _operationSemaphore.Release();
        }
    }

    public Task StartRuntimeAsync(CancellationToken cancellationToken = default)
        => RunLifecycleAsync("Starting runtime...", _startRuntimeAsync, cancellationToken, useAddressEditor: true);

    public Task StartHostAsync(CancellationToken cancellationToken)
        => RunLifecycleAsync("Starting Host...", _runtimeAvailabilityManager.ConnectForStartupAsync, cancellationToken, useAddressEditor: true);

    public Task RestartRuntimeAsync(CancellationToken cancellationToken)
        => RunLifecycleAsync("Restarting runtime...", _runtimeAvailabilityManager.RestartAsync, cancellationToken);

    public Task StopRuntimeAsync(CancellationToken cancellationToken = default)
        => RunLifecycleAsync("Stopping runtime...", _runtimeAvailabilityManager.StopAsync, cancellationToken);

    private async Task RunLifecycleAsync(string status, Func<Uri, CancellationToken, Task> operation,
        CancellationToken cancellationToken, bool useAddressEditor = false)
    {
        await _operationSemaphore.WaitAsync(cancellationToken);
        try
        {
            if (useAddressEditor && ShowRuntimeAddressEditor && !TrySyncRuntimeAddressFromText(persistPreference: true))
            {
                return;
            }

            var runtimeUrl = _runtimeConnectionState.RuntimeUrl;
            SetBusyState(status);
            try
            {
                await operation(runtimeUrl, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                SetRuntimeState(
                    isRunning: false,
                    isReady: false,
                    name: "Sunder Server",
                    version: "Unknown",
                    statusText: "Runtime unavailable",
                    lastError: ex.Message);
                return;
            }
            finally
            {
                IsRuntimeBusy = false;
            }

            await RefreshRuntimeStateAsync(cancellationToken);
        }
        finally
        {
            _operationSemaphore.Release();
        }
    }

    internal async Task ObserveConnectionAsync(bool policyUnavailable, CancellationToken cancellationToken, long? provenGeneration = null)
    {
        if (!await _operationSemaphore.WaitAsync(0, cancellationToken)) return;
        try
        {
            // Supervision already checks the gateway and private Runtime every
            // second. Refresh display metadata every fifth two-second tick while
            // that proof is current. Loss, replacement and manual actions never wait.
            if (!policyUnavailable && provenGeneration is not null && provenGeneration == _observedGeneration
                && IsRuntimeReady && _failedObservations == 0 && ++_healthyObservations < 5) return;
            _healthyObservations = 0;
            _observedGeneration = null;
            // Never apply or overwrite an address being edited in the flyout.
            await RefreshRuntimeStateAsync(cancellationToken, passive: true, policyUnavailable);
            if (!policyUnavailable && IsRuntimeReady) _observedGeneration = provenGeneration;
        }
        finally
        {
            _operationSemaphore.Release();
        }
    }

    private void ApplyInitialRuntimeState(SystemStatusResponse? initialSystemStatus, IReadOnlyList<string> startupErrors)
    {
        if (initialSystemStatus is not null)
        {
            SetRuntimeState(
                isRunning: true,
                isReady: initialSystemStatus.IsReady,
                name: initialSystemStatus.Name,
                version: initialSystemStatus.Version,
                statusText: initialSystemStatus.IsReady ? "Runtime ready" : "Runtime running",
                lastError: string.Empty);
            return;
        }

        SetRuntimeState(
            isRunning: false,
            isReady: false,
            name: "Sunder Server",
            version: "Unknown",
            statusText: "Runtime unavailable",
            lastError: startupErrors.FirstOrDefault() ?? string.Empty);
    }

    private async Task RefreshRuntimeStateAsync(CancellationToken cancellationToken, bool passive = false, bool policyUnavailable = false)
    {
        if (!passive) SetBusyState("Checking runtime...");
        try
        {
            var host = await _runtimeAvailabilityManager.GetHostStatusAsync(cancellationToken);
            IsHostOnline = host is not null;
            HostStatusText = IsHostOnline ? "Online" : "Offline";
            if (host is not null && host.State != HostRuntimeState.Ready)
            {
                var stopped = host.DesiredState == HostRuntimeDesiredState.Stopped;
                var detail = $"Runtime {host.State.ToString().ToLowerInvariant()}";
                SetRuntimeState(false, false, "Sunder Server", RuntimeVersion, detail, host.FailureMessage ?? string.Empty);
                if (stopped) _failedObservations = 0;
                else ObserveFailure(policyUnavailable);
                return;
            }
            using var runtimeApiClient = _runtimeApiClientFactory.CreateClient<IRuntimeConnectionClient>();
            Exception? statusException = null;
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probe.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                var systemStatus = await runtimeApiClient.GetSystemStatusAsync(probe.Token);
                if (systemStatus is not null)
                {
                    SetRuntimeState(
                        isRunning: true,
                        isReady: systemStatus.IsReady,
                        name: systemStatus.Name,
                        version: systemStatus.Version,
                        statusText: systemStatus.IsReady ? "Runtime ready" : "Runtime running",
                        lastError: string.Empty);
                    if (!IsHostOnline) HostStatusText = "Standalone Runtime";
                    if (policyUnavailable) ObserveFailure(true);
                    else _failedObservations = 0;
                    return;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                statusException = ex;
            }

            var isRuntimeHealthy = false;
            try
            {
                if (!passive && host is null) isRuntimeHealthy = await runtimeApiClient.IsRuntimeHealthyAsync(probe.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                statusException ??= ex;
            }

            SetRuntimeState(
                isRunning: isRuntimeHealthy,
                isReady: false,
                name: "Sunder Server",
                version: "Unknown",
                statusText: statusException is not null
                    ? isRuntimeHealthy ? "Runtime API error" : "Runtime unavailable"
                    : isRuntimeHealthy ? "Runtime running" : "Runtime unavailable",
                lastError: statusException?.Message ?? string.Empty);
            ObserveFailure(policyUnavailable);
        }
        finally
        {
            IsRuntimeBusy = false;
        }
    }

    private void ObserveFailure(bool policyUnavailable)
    {
        _failedObservations = Math.Min(2, _failedObservations + 1);
        if (!policyUnavailable && _failedObservations < 2) return;
        SystemStatusText = "Runtime reconnecting...";
        RuntimeStatusBrush = RuntimeWarningBrush;
        IsRuntimeReady = false;
    }

    private bool TrySyncRuntimeAddressFromText(bool persistPreference)
    {
        if (!RuntimeUrlHelper.TryParse(RuntimeAddressText, out var runtimeUrl) || runtimeUrl is null)
        {
            RuntimeLastError = $"'{RuntimeAddressText}' is not a valid HTTP runtime URL.";
            SystemStatusText = "Runtime address invalid";
            RuntimeStatusBrush = RuntimeErrorBrush;
            return false;
        }

        _runtimeConnectionState.RuntimeUrl = runtimeUrl;
        OnPropertyChanged(nameof(ConnectedRuntimeAddress));
        RuntimeAddressText = runtimeUrl.AbsoluteUri;
        NotifyLifecycleControls();

        if (persistPreference)
        {
            _persistPreferredRuntimeUrl(runtimeUrl);
        }

        return true;
    }

    private void SetBusyState(string statusText)
    {
        IsRuntimeBusy = true;
        RuntimeLastError = string.Empty;
        RuntimeStatusText = statusText;
        SystemStatusText = statusText;
        RuntimeStatusBrush = RuntimeBusyBrush;
    }

    private void SetRuntimeState(bool isRunning, bool isReady, string name, string version, string statusText, string lastError)
    {
        IsRuntimeRunning = isRunning;
        IsRuntimeReady = isReady;
        RuntimeName = name;
        RuntimeVersion = version;
        RuntimeStatusText = statusText;
        RuntimeLastError = lastError;
        SystemStatusText = statusText;
        RuntimeStatusBrush = ResolveRuntimeStatusBrush(isRunning, isReady, lastError);
        IsRuntimeBusy = false;
    }

    private static IBrush? ResolveRuntimeStatusBrush(bool isRunning, bool isReady, string lastError)
    {
        if (!string.IsNullOrWhiteSpace(lastError))
        {
            return isRunning ? RuntimeWarningBrush : RuntimeErrorBrush;
        }

        if (isReady)
        {
            return RuntimeReadyBrush;
        }

        return isRunning ? RuntimeWarningBrush : RuntimeUnavailableBrush;
    }

    private static IBrush? ResolveThemeBrush(string resourceKey)
    {
        var application = Application.Current;
        // Host-neutral status models can be constructed without a UI dispatcher
        // (including after a headless session). Avalonia 12 property reads are
        // thread-affine too; do not inspect a foreign application's theme.
        if (application is null || !application.CheckAccess()) return null;
        if (application?.Resources.TryGetResource(resourceKey, application.ActualThemeVariant, out var resource) == true
            && resource is IBrush brush)
        {
            return brush;
        }

        return null;
    }
}
