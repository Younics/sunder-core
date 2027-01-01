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
    private const int AutomaticAttempts = 3;
    private int _failedObservations;
    private bool _policyUnavailable;
    private RuntimeConnectionState.HostSession _observedSession;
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
        _observedSession = _runtimeConnectionState.CurrentSession;
        RuntimeAddressText = _observedSession.RuntimeUrl.AbsoluteUri;
        ApplyInitialRuntimeState(initialSystemStatus, startupErrors);
    }

    public bool CanManageRuntime => !IsRuntimeBusy;

    public string ConnectedRuntimeAddress => _runtimeConnectionState.RuntimeUrl.AbsoluteUri;

    public bool ShowRuntimeAddressEditor => !IsRuntimeRunning;

    public bool ShowApplyRuntimeButton => !IsRuntimeRunning;

    private bool CanManageLocalHost => _runtimeConnectionState.CurrentSession.CanManageLocalHost;

    public bool ShowStartRuntimeButton => CanManageLocalHost && IsHostOnline && !IsRuntimeRunning;

    public bool ShowStopRuntimeButton => CanManageLocalHost && IsHostOnline && IsRuntimeRunning;
    public bool ShowStartHostButton => CanManageLocalHost && !IsHostOnline && !IsRuntimeRunning;
    public bool ShowRestartRuntimeButton => CanManageLocalHost && IsHostOnline && IsRuntimeRunning;
    public bool ShowRemoteAccessButton => IsHostOnline && _observedSession == _runtimeConnectionState.CurrentSession
        && _observedSession.RuntimeUrl is { IsLoopback: true, Scheme: "http", AbsolutePath: "/", UserInfo.Length: 0,
            Query.Length: 0, Fragment.Length: 0 };

    internal RuntimeConnectionState.LocalHostOperation? BindCompanionOwner()
    {
        if (!ShowRemoteAccessButton || IsRuntimeBusy) return null;
        var selected = _observedSession;
        var operation = _runtimeConnectionState.BindLocalOperation(selected.RuntimeUrl);
        return selected == _runtimeConnectionState.CurrentSession ? operation : null;
    }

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
    private bool _canReconnect;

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
        OnPropertyChanged(nameof(ShowRemoteAccessButton));
    }

    partial void OnRuntimeLastErrorChanged(string value) => OnPropertyChanged(nameof(ShowRuntimeError));

    public Task RefreshRuntimeAsync(CancellationToken cancellationToken = default)
        => RefreshAddressAsync(persistPreference: false, cancellationToken);

    // The status bar only retries the observed connection. In particular it
    // must not apply an address draft or undo an intentional Runtime stop.
    internal async Task ReconnectAsync(CancellationToken token)
    {
        if (!CanReconnect) return;
        var requested = _observedSession;
        await _operationSemaphore.WaitAsync(token);
        try
        {
            if (!CanReconnect || requested != _runtimeConnectionState.CurrentSession) return;
            _failedObservations = 0;
            _observedGeneration = null;
            SetBusyState("Reconnecting…");
            await RefreshRuntimeStateAsync(token, passive: true, _policyUnavailable);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (requested == _runtimeConnectionState.CurrentSession)
            {
                _failedObservations = AutomaticAttempts;
                ObserveFailure(passive: true);
            }
            throw;
        }
        finally { _operationSemaphore.Release(); }
    }

    public Task ApplyRuntimeAddressAsync(CancellationToken cancellationToken = default)
        => RefreshAddressAsync(persistPreference: true, cancellationToken);

    private async Task RefreshAddressAsync(bool persistPreference, CancellationToken cancellationToken)
    {
        var requested = _runtimeConnectionState.CurrentSession;
        await _operationSemaphore.WaitAsync(cancellationToken);
        try
        {
            if (requested != _runtimeConnectionState.CurrentSession) return;
            ObserveSelection(requested);
            if ((persistPreference || ShowRuntimeAddressEditor) && !TrySyncRuntimeAddressFromText(persistPreference))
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
        => RunLifecycleAsync("Starting Host...", _runtimeAvailabilityManager.StartHostAsync, cancellationToken, useAddressEditor: true);

    public Task RestartRuntimeAsync(CancellationToken cancellationToken)
        => RunLifecycleAsync("Restarting runtime...", _runtimeAvailabilityManager.RestartAsync, cancellationToken);

    public Task StopRuntimeAsync(CancellationToken cancellationToken = default)
        => RunLifecycleAsync("Stopping runtime...", _runtimeAvailabilityManager.StopAsync, cancellationToken);

    private async Task RunLifecycleAsync(string status, Func<Uri, CancellationToken, Task> operation,
        CancellationToken cancellationToken, bool useAddressEditor = false)
    {
        var requested = _runtimeConnectionState.CurrentSession;
        await _operationSemaphore.WaitAsync(cancellationToken);
        try
        {
            if (requested != _runtimeConnectionState.CurrentSession) return;
            ObserveSelection(requested);
            if (useAddressEditor && ShowRuntimeAddressEditor && !TrySyncRuntimeAddressFromText(persistPreference: true))
            {
                return;
            }

            var session = _runtimeConnectionState.CurrentSession;
            if (!session.CanManageLocalHost)
            {
                RuntimeLastError = "Host controls require a local connection.";
                return;
            }
            SetBusyState(status);
            try
            {
                await operation(session.RuntimeUrl, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (session != _runtimeConnectionState.CurrentSession) return;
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
                ObserveSelection(_runtimeConnectionState.CurrentSession);
            }

            if (session == _runtimeConnectionState.CurrentSession)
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
            var session = _runtimeConnectionState.CurrentSession;
            ObserveSelection(session);
            _policyUnavailable = policyUnavailable;
            // Supervision already checks the gateway and private Runtime every
            // second. Refresh display metadata every fifth two-second tick while
            // that proof is current. Loss, replacement and manual actions never wait.
            if (!policyUnavailable && provenGeneration is not null && provenGeneration == _observedGeneration
                && IsRuntimeReady && _failedObservations == 0 && ++_healthyObservations < 5) return;
            _healthyObservations = 0;
            _observedGeneration = null;
            // Never apply or overwrite an address being edited in the flyout.
            await RefreshRuntimeStateAsync(cancellationToken, passive: true, policyUnavailable);
            if (!policyUnavailable && IsRuntimeReady && session == _runtimeConnectionState.CurrentSession)
                _observedGeneration = provenGeneration;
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
        var session = _runtimeConnectionState.CurrentSession;
        if (!passive) SetBusyState("Checking runtime...");
        try
        {
            var host = await _runtimeAvailabilityManager.GetHostStatusAsync(cancellationToken);
            if (session != _runtimeConnectionState.CurrentSession) return;
            IsHostOnline = host is not null;
            HostStatusText = IsHostOnline ? "Online" : "Offline";
            if (host is not null && host.State != HostRuntimeState.Ready)
            {
                var stopped = host.DesiredState == HostRuntimeDesiredState.Stopped;
                var detail = $"Runtime {host.State.ToString().ToLowerInvariant()}";
                SetRuntimeState(false, false, "Sunder Server", RuntimeVersion, detail, host.FailureMessage ?? string.Empty);
                if (stopped)
                {
                    _failedObservations = 0;
                    CanReconnect = true;
                }
                else ObserveFailure(passive);
                return;
            }
            using var runtimeApiClient = _runtimeApiClientFactory.CreateClient<IRuntimeConnectionClient>();
            Exception? statusException = null;
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probe.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                var systemStatus = await runtimeApiClient.GetSystemStatusAsync(probe.Token);
                if (session != _runtimeConnectionState.CurrentSession) return;
                if (systemStatus is not null)
                {
                    SetRuntimeState(
                        isRunning: true,
                        isReady: systemStatus.IsReady && !policyUnavailable,
                        name: systemStatus.Name,
                        version: systemStatus.Version,
                        statusText: systemStatus.IsReady ? "Runtime ready" : "Runtime running",
                        lastError: string.Empty);
                    if (!IsHostOnline) HostStatusText = "Standalone Runtime";
                    if (policyUnavailable) ObserveFailure(true);
                    else
                    {
                        _failedObservations = 0;
                        CanReconnect = false;
                    }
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
            if (session != _runtimeConnectionState.CurrentSession) return;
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

            if (session != _runtimeConnectionState.CurrentSession) return;
            SetRuntimeState(
                isRunning: isRuntimeHealthy,
                isReady: false,
                name: "Sunder Server",
                version: "Unknown",
                statusText: statusException is not null
                    ? isRuntimeHealthy ? "Runtime API error" : "Runtime unavailable"
                    : isRuntimeHealthy ? "Runtime running" : "Runtime unavailable",
                lastError: statusException?.Message ?? string.Empty);
            ObserveFailure(passive);
        }
        catch (Exception error) when (passive && !cancellationToken.IsCancellationRequested
            && AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            // A discovery or client creation error must not terminate the
            // observation loop or leave the manual action permanently busy.
            if (session != _runtimeConnectionState.CurrentSession) return;
            SetRuntimeState(false, false, "Sunder Server", RuntimeVersion, "Runtime unavailable", string.Empty);
            ObserveFailure(passive: true);
        }
        finally
        {
            IsRuntimeBusy = false;
            ObserveSelection(_runtimeConnectionState.CurrentSession);
        }
    }

    private void ObserveFailure(bool passive)
    {
        _failedObservations = Math.Min(AutomaticAttempts, _failedObservations + 1);
        CanReconnect = _failedObservations == AutomaticAttempts;
        if (!passive && _failedObservations < 2) return;
        SystemStatusText = CanReconnect ? "Reconnect" : "Reconnecting…";
        RuntimeStatusBrush = RuntimeWarningBrush;
        IsRuntimeReady = false;
    }

    private bool TrySyncRuntimeAddressFromText(bool persistPreference)
    {
        if (!RuntimeUrlHelper.TryParse(RuntimeAddressText, out var runtimeUrl) || runtimeUrl is null)
        {
            if (RuntimeUrlHelper.ContainsInvitation(RuntimeAddressText))
            {
                RuntimeAddressText = ConnectedRuntimeAddress;
                RuntimeLastError = "Paste the pairing link in Remote Hosts.";
            }
            else RuntimeLastError = $"'{RuntimeAddressText}' is not a valid HTTP runtime URL.";
            SystemStatusText = "Runtime address invalid";
            RuntimeStatusBrush = RuntimeErrorBrush;
            return false;
        }

        _runtimeConnectionState.RuntimeUrl = runtimeUrl;
        ObserveSelection(_runtimeConnectionState.CurrentSession);
        RuntimeAddressText = runtimeUrl.AbsoluteUri;
        NotifyLifecycleControls();

        if (persistPreference)
        {
            _persistPreferredRuntimeUrl(runtimeUrl);
        }

        return true;
    }

    private void ObserveSelection(RuntimeConnectionState.HostSession session)
    {
        if (_observedSession == session) return;
        var previous = _observedSession;
        _observedSession = session;
        _observedGeneration = null;
        _policyUnavailable = CanReconnect = false;
        _failedObservations = 0;
        _healthyObservations = 0;
        if (RuntimeAddressText == previous.RuntimeUrl.AbsoluteUri)
            RuntimeAddressText = session.RuntimeUrl.AbsoluteUri;
        OnPropertyChanged(nameof(ConnectedRuntimeAddress));
        IsHostOnline = false;
        HostStatusText = "Checking...";
        SetRuntimeState(false, false, "Sunder Server", "Unknown", "Runtime unavailable", string.Empty);
        NotifyLifecycleControls();
    }

    private void SetBusyState(string statusText)
    {
        CanReconnect = false;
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
