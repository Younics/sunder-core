using System.Diagnostics;
using Sunder.App.Models;
using Sunder.Host.Client;
using Sunder.Host.Contracts;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using HostSession = Sunder.App.Services.RuntimeConnectionState.HostSession;

namespace Sunder.App.Services;

public sealed class RuntimeAvailabilityManager : IDisposable
{
    private const string RuntimeHostName = "Sunder.Host.Supervisor";
    internal static readonly TimeSpan DefaultStartupTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StartupPollInterval = TimeSpan.FromMilliseconds(400);
    private readonly AppStartupOptions _startupOptions;
    private readonly RuntimeConnectionState _runtimeConnectionState;
    private readonly Func<string?> _resolveRuntimeHostPath;
    private readonly Func<Uri, CancellationToken, Task<bool>> _isRuntimeHealthyAsync;
    private readonly IHostServiceManager _hostServiceManager;
    private readonly IDisposable? _ownedHostServiceManager;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly string _connectionInfoPath;
    private readonly string _runtimeResourcePolicyFilePath;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _startupTimeout;
    private readonly Func<bool> _isRuntimeLeaseAvailable;
    private readonly Func<bool> _isHostInstanceLockAvailable;
    private readonly UserHostPayloadStore? _userHostPayloadStore;
    private readonly SemaphoreSlim _startupSemaphore = new(1, 1);
    private readonly HostProbes _selected;
    private readonly Func<RuntimeConnectionState, HostProbes> _createLocalProbes;

    // Rebinding and rollback need to reach a second local address without
    // publishing its credentials to the shell, package clients or policy loop.
    private sealed record HostProbes(
        RuntimeConnectionState State,
        RuntimeHealthProbe? Client,
        Func<Uri, CancellationToken, Task<RuntimeHandshakeResponse?>> RuntimeHandshake,
        Func<Uri, CancellationToken, Task<HostHandshakeResponse?>> HostHandshake,
        Func<Uri, CancellationToken, Task<HostRuntimeStatus?>> Status,
        Func<Uri, CancellationToken, Task<bool>> Start,
        Func<Uri, CancellationToken, Task> Shutdown) : IDisposable
    {
        public void Dispose() => Client?.Dispose();
    }

    public RuntimeAvailabilityManager(AppStartupOptions startupOptions)
        : this(startupOptions, runtimeConnectionState: null, resolveRuntimeHostPath: null)
    {
    }

    public RuntimeAvailabilityManager(
        AppStartupOptions startupOptions,
        RuntimeConnectionState runtimeConnectionState)
        : this(startupOptions, runtimeConnectionState, resolveRuntimeHostPath: null)
    {
    }

    public RuntimeAvailabilityManager(
        AppStartupOptions startupOptions,
        RuntimeConnectionState runtimeConnectionState,
        RuntimeClientTransport runtimeTransport)
        : this(
            startupOptions,
            runtimeConnectionState,
            resolveRuntimeHostPath: null,
            runtimeTransport: runtimeTransport)
    {
    }

    internal RuntimeAvailabilityManager(
        AppStartupOptions startupOptions,
        RuntimeConnectionState? runtimeConnectionState = null,
        Func<string?>? resolveRuntimeHostPath = null,
        Func<Uri, CancellationToken, Task<RuntimeHandshakeResponse?>>? tryGetRuntimeHandshakeAsync = null,
        Func<Uri, CancellationToken, Task<bool>>? isRuntimeHealthyAsync = null,
        Func<Uri, CancellationToken, Task>? shutdownRuntimeAsync = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        string? connectionInfoPath = null,
        RuntimeClientTransport? runtimeTransport = null,
        TimeProvider? timeProvider = null,
        TimeSpan? startupTimeout = null,
        Func<bool>? isRuntimeLeaseAvailable = null,
        Func<Uri, CancellationToken, Task<HostHandshakeResponse?>>? tryGetHostHandshakeAsync = null,
        UserHostPayloadStore? userHostPayloadStore = null,
        Func<Uri, CancellationToken, Task<bool>>? tryEnsureSupervisedRuntimeStartedAsync = null,
        Func<bool>? isHostInstanceLockAvailable = null,
        IHostServiceManager? hostServiceManager = null,
        Func<Uri, CancellationToken, Task<HostRuntimeStatus?>>? tryGetHostStatusAsync = null,
        string? runtimeResourcePolicyFilePath = null)
    {
        _startupOptions = startupOptions;
        _runtimeConnectionState = runtimeConnectionState ?? new RuntimeConnectionState(startupOptions.RuntimeUrl);
        HostProbes CreateProbes(RuntimeConnectionState state, RuntimeClientTransport? transport)
        {
            var client = tryGetRuntimeHandshakeAsync is null || isRuntimeHealthyAsync is null || shutdownRuntimeAsync is null
                ? new RuntimeHealthProbe(state, transport) : null;
            return new(state, client,
                tryGetRuntimeHandshakeAsync ?? client!.TryGetRuntimeHandshakeAsync,
                tryGetHostHandshakeAsync ?? ((url, token) => client?.TryGetHostHandshakeAsync(url, token)
                    ?? Task.FromResult<HostHandshakeResponse?>(null)),
                tryGetHostStatusAsync ?? ((url, token) => client?.TryGetHostStatusAsync(url, token)
                    ?? Task.FromResult<HostRuntimeStatus?>(null)),
                tryEnsureSupervisedRuntimeStartedAsync ?? ((url, token) => client?.TryEnsureSupervisedRuntimeStartedAsync(url, token)
                    ?? Task.FromResult(false)),
                shutdownRuntimeAsync ?? client!.ShutdownRuntimeAsync);
        }
        _selected = CreateProbes(_runtimeConnectionState, runtimeTransport);
        _createLocalProbes = state => CreateProbes(state, null);
        _resolveRuntimeHostPath = resolveRuntimeHostPath ?? ResolveRuntimeHostPath;
        _isRuntimeHealthyAsync = isRuntimeHealthyAsync ?? _selected.Client!.IsRuntimeHealthyAsync;
        if (hostServiceManager is not null)
        {
            _hostServiceManager = hostServiceManager;
        }
        else
        {
            _hostServiceManager = RuntimePersistentLauncher.Create();
            _ownedHostServiceManager = _hostServiceManager as IDisposable;
        }
        _delayAsync = delayAsync ?? Task.Delay;
        _connectionInfoPath = connectionInfoPath ?? HostConnectionInfoStore.GetDefaultPath();
        _runtimeResourcePolicyFilePath = Path.GetFullPath(
            runtimeResourcePolicyFilePath
            ?? AppRuntimeResourcePolicySettingsService.GetDefaultSettingsFilePath());
        _timeProvider = timeProvider ?? TimeProvider.System;
        _startupTimeout = startupTimeout ?? DefaultStartupTimeout;
        _isRuntimeLeaseAvailable = isRuntimeLeaseAvailable ?? (() => RuntimeLocalState.IsLeaseAvailable());
        _userHostPayloadStore = userHostPayloadStore
            ?? (ShouldUseDefaultHostPayloadStore(
                    startupOptions,
                    resolveRuntimeHostPath,
                    tryGetRuntimeHandshakeAsync,
                    isRuntimeHealthyAsync,
                    shutdownRuntimeAsync,
                    hostServiceManager)
                ? new UserHostPayloadStore()
                : null);
        _isHostInstanceLockAvailable = isHostInstanceLockAvailable
            ?? (connectionInfoPath is null
                ? HostConnectionInfoStore.IsLifecycleLockAvailable
                : static () => true);
        if (_startupTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(startupTimeout), "Runtime startup timeout must be positive.");
        }
    }

    public void Dispose()
    {
        _selected.Dispose();
        _ownedHostServiceManager?.Dispose();
        _startupSemaphore.Dispose();
        GC.SuppressFinalize(this);
    }

    private enum ConnectionIntent { Startup, StartHost, StartRuntime }

    public async Task EnsureStartedAsync(CancellationToken cancellationToken = default)
        => await EnsureStartedAsync(_runtimeConnectionState.RuntimeUrl, cancellationToken);

    public async Task EnsureStartedAsync(Uri runtimeUrl, CancellationToken cancellationToken = default)
        => await ConnectAsync(runtimeUrl, ConnectionIntent.StartRuntime, cancellationToken).ConfigureAwait(false);

    internal Task StartHostAsync(Uri runtimeUrl, CancellationToken cancellationToken)
        => ConnectAsync(runtimeUrl, ConnectionIntent.StartHost, cancellationToken);

    internal Task<bool> ConnectForStartupAsync(Uri runtimeUrl, CancellationToken cancellationToken)
        => ConnectAsync(runtimeUrl, ConnectionIntent.Startup, cancellationToken);

    internal string? CommittedDeploymentIdentity => _userHostPayloadStore?.CommittedDeploymentIdentity;

    internal async Task<HostRuntimeStatus?> GetHostStatusAsync(CancellationToken token)
    {
        var session = _runtimeConnectionState.CurrentSession;
        if (!session.CanManageLocalHost) return null;
        var result = await _selected.Status(session.RuntimeUrl, token).ConfigureAwait(false);
        return session == _runtimeConnectionState.CurrentSession ? result : null;
    }

    internal MacOsAppManagementGuide? CreateAppManagementGuide() =>
        OperatingSystem.IsMacOSVersionAtLeast(10, 15)
        && !_startupOptions.HasExplicitRuntimeUrl
        && _runtimeConnectionState.RuntimeUrl == _startupOptions.RuntimeUrl
        && _userHostPayloadStore is { HasMacOsSupervisor: true } store
            ? new MacOsAppManagementGuide(store.GetVerifiedMacOsSupervisor)
            : null;

    internal Task<bool?> CheckSupervisorPermissionAsync(string permission, CancellationToken token)
    {
        if (_startupOptions.HasExplicitRuntimeUrl || _runtimeConnectionState.RuntimeUrl != _startupOptions.RuntimeUrl
            || _selected.Client is null || _userHostPayloadStore?.CommittedDeploymentIdentity is not { } deployment)
            throw new InvalidOperationException("No local App-managed Supervisor.");
        return _selected.Client.CheckSupervisorPermissionAsync(_startupOptions.RuntimeUrl, deployment, permission, token);
    }

    internal async Task RestartAsync(Uri runtimeUrl, CancellationToken token)
    {
        if (!runtimeUrl.IsLoopback || _selected.Client is null
            || !await _selected.Client.TryRestartSupervisedRuntimeAsync(runtimeUrl, token).ConfigureAwait(false))
            throw new InvalidOperationException("Restart requires a connected Sunder Host.");
    }

    private async Task<bool> ConnectAsync(Uri runtimeUrl, ConnectionIntent intent, CancellationToken cancellationToken)
    {
        runtimeUrl = RuntimeUrlHelper.Normalize(runtimeUrl);
        var requested = _runtimeConnectionState.CurrentSession;
        await _startupSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var session = _runtimeConnectionState.SelectForStartup(requested, runtimeUrl);
            if (!session.CanManageLocalHost)
            {
                // Explicit development connections can reuse an authenticated Runtime.
                // They must never reconcile the local Supervisor or its published address.
                if (intent != ConnectionIntent.StartHost
                    && CanReuseRunningRuntime(await _selected.RuntimeHandshake(runtimeUrl, cancellationToken).ConfigureAwait(false)))
                {
                    _runtimeConnectionState.EnsureCurrent(session);
                    return true;
                }

                throw new InvalidOperationException(
                    "This address requires an already running, authenticated Runtime. Only a local Host can be launched here.");
            }

            // Payload verification can hash local files before the first network await.
            var ready = await Task.Run(() => EnsureStartedCoreAsync(session, intent, cancellationToken), cancellationToken).ConfigureAwait(false);
            _runtimeConnectionState.EnsureCurrent(session);
            return ready;
        }
        finally
        {
            _startupSemaphore.Release();
        }
    }

    public async Task StopAsync(Uri runtimeUrl, CancellationToken cancellationToken = default)
    {
        runtimeUrl = RuntimeUrlHelper.Normalize(runtimeUrl);
        var session = _runtimeConnectionState.CurrentSession;
        if (!session.CanManageLocalHost || runtimeUrl != session.RuntimeUrl)
            throw new InvalidOperationException("Stop Runtime requires a local Sunder Host.");
        RefreshPublishedConnection(_selected, session);
        if (_selected.Client is not null)
        {
            if (!await _selected.Client.TryStopSupervisedRuntimeAsync(runtimeUrl, cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("Stop Runtime requires a connected Sunder Host.");
            return;
        }
        await _selected.Shutdown(runtimeUrl, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> EnsureStartedCoreAsync(HostSession session, ConnectionIntent intent, CancellationToken cancellationToken)
    {
        _runtimeConnectionState.EnsureCurrent(session);
        var runtimeUrl = session.RuntimeUrl;
        var startStoppedRuntime = intent == ConnectionIntent.StartRuntime;
        // A user opening the desktop during background sign-in can race its
        // deployment. Wait for that transaction, then inspect the published Host.
        using var payload = _userHostPayloadStore?.Prepare(_startupTimeout, cancellationToken);
        var runtimeHostPath = payload?.ExecutablePath ?? _resolveRuntimeHostPath();
        RefreshPublishedConnection(_selected, session);
        var hostHandshake = payload is null
            ? null
            : await _selected.HostHandshake(runtimeUrl, cancellationToken).ConfigureAwait(false);
        var runningPayloadMatches = payload is not null
                                    && !payload.ReplacesCurrent
                                    && hostHandshake is not null
                                    && _userHostPayloadStore!.Matches(payload, hostHandshake);
        var replacingPayload = payload is not null
                               && !runningPayloadMatches
                               && (payload.ReplacesCurrent
                                   || payload.Previous is not null
                                   || hostHandshake is not null);
        UserHostPayload? rollbackPayload = null;
        var rollbackRuntimeUrl = runtimeUrl;
        var previousHostStoppedForReplacement = false;
        var payloadLaunchAttempted = false;
        var payloadLaunchAccepted = false;
        HostServiceLaunchReceipt? acceptedLaunchReceipt = null;
        try
        {
            _runtimeConnectionState.EnsureCurrent(session);
            if (replacingPayload && hostHandshake is not null)
            {
                AppSessionLog.WriteInfo(
                    $"Replacing current-user Sunder Host {hostHandshake.Product.InformationalVersion} with {payload!.Version}.");
                rollbackPayload = payload.Previous;
                await _selected.Shutdown(runtimeUrl, cancellationToken).ConfigureAwait(false);
                if (!await WaitForStoppedRuntimeAsync(runtimeUrl, cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidOperationException(
                        "The previous current-user Sunder Host did not stop in time for its payload update.");
                }
                previousHostStoppedForReplacement = rollbackPayload is not null;
            }
            else if (replacingPayload)
            {
                AppSessionLog.WriteInfo($"Repairing the current-user Sunder Host with payload {payload!.Version}.");
            }

            var stoppedPublishedHostUrl = await RejectOrRemoveMismatchedPublishedRuntimeAsync(
                    session,
                    allowRebind: intent != ConnectionIntent.Startup || _startupOptions.Login == LoginMode.Disabled,
                    cancellationToken)
                .ConfigureAwait(false);
            if (stoppedPublishedHostUrl is not null && payload is not null)
            {
                rollbackPayload ??= payload.Previous ?? payload;
                rollbackRuntimeUrl = stoppedPublishedHostUrl;
                previousHostStoppedForReplacement = true;
            }
            RefreshPublishedConnection(_selected, session);
            var runningHandshake = await _selected.RuntimeHandshake(runtimeUrl, cancellationToken);
            _runtimeConnectionState.EnsureCurrent(session);
            if (CanReuseRunningRuntime(runningHandshake))
            {
                if (payload is not null && hostHandshake is null)
                {
                    throw new InvalidOperationException(
                        $"A standalone Sunder Runtime is already running at '{runtimeUrl}'. Stop it before starting the managed Host, or keep using it through an explicit development Runtime configuration.");
                }
                if (payload is not null)
                {
                    _userHostPayloadStore!.Commit(payload);
                }
                return true;
            }

            if (runningHandshake is null && (startStoppedRuntime
                ? await _selected.Start(runtimeUrl, cancellationToken).ConfigureAwait(false)
                : await _selected.Status(runtimeUrl, cancellationToken).ConfigureAwait(false) is not null))
            {
                var outcome = await WaitForAcceptableRuntimeAsync(_selected, session, cancellationToken,
                    respectStopped: !startStoppedRuntime).ConfigureAwait(false);
                if (outcome != StartupOutcome.TimedOut)
                {
                    if (payload is not null)
                    {
                        await ValidateAndCommitPayloadAsync(payload, _selected, session, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await GetCompatibleHostHandshakeAsync(_selected, session, cancellationToken).ConfigureAwait(false);
                    }
                    return outcome == StartupOutcome.Ready;
                }
                throw new InvalidOperationException(
                    $"The Sunder Host at '{runtimeUrl}' did not make its Runtime worker ready within {_startupTimeout.TotalSeconds:0} seconds.");
            }

            var replaceExistingRuntime = payload is not null;
            if (runningHandshake is not null)
            {
                throw CreateRuntimeUrlOccupiedException(runtimeUrl, runningHandshake.Product?.ProductName);
            }
            else if (await _isRuntimeHealthyAsync(runtimeUrl, cancellationToken))
            {
                throw CreateRuntimeUrlOccupiedException(runtimeUrl, serviceName: null);
            }

            if (runtimeHostPath is null)
            {
                throw new InvalidOperationException(
                    "Unable to locate an installed Sunder Host next to Sunder.App. Use --runtime-host-path or SUNDER_RUNTIME_HOST_PATH to point at the Host executable or folder."
                );
            }

            var launchingSupervisor = payload is not null || IsSupervisorExecutable(runtimeHostPath);

            if (!_isRuntimeLeaseAvailable())
            {
                var stopped = await WaitForStoppedRuntimeAsync(runtimeUrl, cancellationToken).ConfigureAwait(false);
                if (!stopped)
                {
                    throw new InvalidOperationException(
                        "The previous Sunder.Runtime.Host is still releasing local state. Retry after it finishes shutting down.");
                }
                replaceExistingRuntime = true;
            }

            var staleConnection = RuntimeConnectionInfoStore.Load(_connectionInfoPath);
            if (staleConnection is not null)
            {
                if (!staleConnection.Matches(runtimeUrl))
                    throw new InvalidOperationException("A different Sunder Host published a connection during startup.");
                RefreshPublishedConnection(_selected, session);
                var lateHostHandshake = await _selected.HostHandshake(runtimeUrl, cancellationToken)
                    .ConfigureAwait(false);
                _runtimeConnectionState.EnsureCurrent(session);
                if (lateHostHandshake is not null)
                {
                    if (payload is not null
                        && (payload.ReplacesCurrent
                            || !_userHostPayloadStore!.Matches(payload, lateHostHandshake)))
                    {
                        throw new InvalidOperationException(
                            $"A different managed Sunder Host became ready at '{runtimeUrl}' while its replacement was being prepared. Retry to reconcile that Host safely.");
                    }
                    var outcome = !startStoppedRuntime || await _selected.Start(runtimeUrl, cancellationToken).ConfigureAwait(false)
                        ? await WaitForAcceptableRuntimeAsync(_selected, session, cancellationToken, respectStopped: !startStoppedRuntime).ConfigureAwait(false)
                        : StartupOutcome.TimedOut;
                    if (outcome != StartupOutcome.TimedOut)
                    {
                        if (payload is not null)
                        {
                            await ValidateAndCommitPayloadAsync(payload, _selected, session, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        else
                        {
                            await GetCompatibleHostHandshakeAsync(_selected, session, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        return outcome == StartupOutcome.Ready;
                    }
                }
                var lateRuntimeHandshake = await _selected.RuntimeHandshake(runtimeUrl, cancellationToken)
                    .ConfigureAwait(false);
                _runtimeConnectionState.EnsureCurrent(session);
                if (CanReuseRunningRuntime(lateRuntimeHandshake))
                {
                    if (payload is null)
                    {
                        return true;
                    }
                    if (lateHostHandshake is not null
                        && _userHostPayloadStore!.Matches(payload, lateHostHandshake)
                        && !payload.ReplacesCurrent)
                    {
                        _userHostPayloadStore.Commit(payload);
                        return true;
                    }
                    throw new InvalidOperationException(
                        $"A different managed Sunder Host became ready at '{runtimeUrl}' while its replacement was being prepared. Retry to reconcile that Host safely.");
                }
                if (lateHostHandshake is not null)
                {
                    throw new InvalidOperationException(
                        $"The managed Sunder Host became available at '{runtimeUrl}', but its Runtime worker was not ready. Retry will reuse that Host.");
                }
                RuntimeConnectionInfoStore.DeleteIfMatches(staleConnection, _connectionInfoPath);
            }
            _runtimeConnectionState.RefreshConnection(session, null);
            var launchStopwatch = Stopwatch.StartNew();
            if (replacingPayload)
            {
                rollbackPayload = payload!.Previous;
            }
            if (payload is not null) runtimeHostPath = _userHostPayloadStore!.PrepareExecutableForLaunch(payload);
            _runtimeConnectionState.EnsureCurrent(session);
            payloadLaunchAttempted = payload is not null;
            var launchReceipt = await LaunchHostServiceAsync(RuntimeHostStartInfoFactory.Create(
                runtimeHostPath,
                runtimeUrl,
                _connectionInfoPath,
                managedSupervisor: launchingSupervisor,
                deploymentIdentity: payload?.DeploymentIdentity,
                runtimeResourcePolicyFilePath: _runtimeResourcePolicyFilePath), replaceExistingRuntime, cancellationToken).ConfigureAwait(false);
            acceptedLaunchReceipt = launchReceipt;
            payloadLaunchAccepted = payload is not null;
            AppSessionLog.WriteInfo(
                $"Sunder Host launch accepted ({HostServiceStartupException.DescribeReceipt(launchReceipt)}) for '{runtimeUrl}' in {launchStopwatch.ElapsedMilliseconds} ms.");

            var readinessStopwatch = Stopwatch.StartNew();
            var started = await WaitForAcceptableRuntimeAsync(
                _selected, session,
                cancellationToken,
                ensureSupervisedRuntime: launchingSupervisor && startStoppedRuntime,
                launchReceipt: launchReceipt,
                respectStopped: !startStoppedRuntime);
            if (started == StartupOutcome.TimedOut)
            {
                _runtimeConnectionState.RefreshConnection(session, null);
                throw new InvalidOperationException(
                    $"Sunder Host did not publish a compatible authenticated Runtime connection at '{runtimeUrl}' within {_startupTimeout.TotalSeconds:0} seconds."
                    + (payload is null ? " The managed Runtime may still be starting; Retry will reuse it." : string.Empty));
            }
            AppSessionLog.WriteInfo(
                $"Runtime authenticated connection became available at '{runtimeUrl}' in {readinessStopwatch.ElapsedMilliseconds} ms.");
            if (payload is not null)
            {
                await ValidateAndCommitPayloadAsync(payload, _selected, session, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (launchingSupervisor)
            {
                await GetCompatibleHostHandshakeAsync(_selected, session, cancellationToken).ConfigureAwait(false);
            }
            return started == StartupOutcome.Ready;
        }
        catch (Exception startupException)
        {
            using var compensationDeadline = new CancellationTokenSource(_startupTimeout);
            var canAbandonPayload = !payloadLaunchAttempted;
            var launchedServiceTerminationWasObserved = startupException is HostServiceStartupException
            {
                Failure: HostServiceStartupFailure.TerminalState,
                Observation.State: HostServiceState.Stopped or HostServiceState.Failed,
            };
            var candidateLaunchWasNotSubmitted = startupException is IHostServiceReplacementFailure;
            if (rollbackPayload is not null)
            {
                if (payloadLaunchAccepted)
                {
                    // An accepted candidate may have written newer durable
                    // state, even if launchd has already observed its exit.
                    if (!launchedServiceTerminationWasObserved)
                    {
                        await TryStopFailedPayloadAsync(
                                runtimeUrl,
                                payload!.DeploymentIdentity,
                                acceptedLaunchReceipt,
                                compensationDeadline.Token)
                            .ConfigureAwait(false);
                    }
                }
                else if (candidateLaunchWasNotSubmitted
                         || !payloadLaunchAttempted && previousHostStoppedForReplacement)
                {
                    await TryRestorePreviousPayloadAsync(
                            rollbackPayload,
                            rollbackRuntimeUrl,
                            compensationDeadline.Token)
                        .ConfigureAwait(false);
                }
            }
            else if (payloadLaunchAccepted)
            {
                if (!launchedServiceTerminationWasObserved)
                {
                    await TryStopFailedPayloadAsync(
                            runtimeUrl,
                            payload!.DeploymentIdentity,
                            acceptedLaunchReceipt,
                            compensationDeadline.Token)
                        .ConfigureAwait(false);
                }
            }
            if (canAbandonPayload && payload is not null)
            {
                try
                {
                    _userHostPayloadStore!.Abandon(payload);
                }
                catch (Exception exception)
                {
                    AppSessionLog.WriteError("Could not remove an abandoned current-user Host payload.", exception);
                }
            }
            throw;
        }
    }

    private async Task TryRestorePreviousPayloadAsync(
        UserHostPayload previous,
        Uri runtimeUrl,
        CancellationToken cancellationToken)
    {
        try
        {
            var published = RuntimeConnectionInfoStore.Load(_connectionInfoPath);
            if (published is not null)
            {
                if (!published.Matches(runtimeUrl))
                    throw new InvalidOperationException("Another Host owns the published connection.");
                RuntimeConnectionInfoStore.DeleteIfMatches(published, _connectionInfoPath);
            }
            using var restored = _createLocalProbes(new RuntimeConnectionState(runtimeUrl, _ => RuntimeConnectionInfoStore.Load(_connectionInfoPath)));
            var session = restored.State.CurrentSession;
            var launchReceipt = await LaunchHostServiceAsync(
                    RuntimeHostStartInfoFactory.Create(
                        _userHostPayloadStore!.PrepareExecutableForLaunch(previous),
                        runtimeUrl,
                     _connectionInfoPath,
                     managedSupervisor: true,
                     deploymentIdentity: previous.DeploymentIdentity,
                     runtimeResourcePolicyFilePath: _runtimeResourcePolicyFilePath),
                 replaceExisting: true,
                 cancellationToken)
                .ConfigureAwait(false);
            if (await WaitForAcceptableRuntimeAsync(
                    restored, session,
                    cancellationToken,
                     launchReceipt: launchReceipt, respectStopped: true).ConfigureAwait(false) != StartupOutcome.TimedOut)
            {
                await ValidateAndCommitPayloadAsync(previous, restored, session, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            AppSessionLog.WriteError("Failed to restore the previous current-user Sunder Host payload.", exception);
        }
    }

    private async Task<bool> TryStopFailedPayloadAsync(
        Uri runtimeUrl,
        string attemptedDeploymentIdentity,
        HostServiceLaunchReceipt? launchReceipt,
        CancellationToken cancellationToken)
    {
        try
        {
            using var failed = _createLocalProbes(new RuntimeConnectionState(runtimeUrl, _ => RuntimeConnectionInfoStore.Load(_connectionInfoPath)));
            var handshake = await failed.HostHandshake(runtimeUrl, cancellationToken).ConfigureAwait(false);
            if (handshake is null)
            {
                if (launchReceipt is not null
                    && await _hostServiceManager.TryStopAsync(launchReceipt, cancellationToken)
                        .ConfigureAwait(false)
                    && await WaitForStoppedRuntimeAsync(runtimeUrl, cancellationToken).ConfigureAwait(false))
                {
                    return true;
                }
                AppSessionLog.WriteInfo(
                    "Preserving an uncommitted Host payload because persistent launch was accepted but no authenticated Host was observed.");
                return false;
            }
            if (!string.Equals(
                    handshake.DeploymentIdentity,
                    attemptedDeploymentIdentity,
                    StringComparison.Ordinal))
            {
                if (launchReceipt is not null
                    && await _hostServiceManager.TryStopAsync(launchReceipt, cancellationToken)
                        .ConfigureAwait(false)
                    && await WaitForStoppedRuntimeAsync(runtimeUrl, cancellationToken).ConfigureAwait(false))
                {
                    return true;
                }
                AppSessionLog.WriteInfo(
                    "Preserving an uncommitted Host payload because a different authenticated Host owns the Runtime URL.");
                return false;
            }
            await failed.Shutdown(runtimeUrl, cancellationToken).ConfigureAwait(false);
            if (await WaitForStoppedRuntimeAsync(runtimeUrl, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
            AppSessionLog.WriteError(
                "The failed current-user Host payload did not stop before cleanup.",
                new InvalidOperationException("Host shutdown did not release the listener and lifecycle lock."));
        }
        catch (Exception exception)
        {
            AppSessionLog.WriteError("Failed to stop an uncommitted current-user Host payload.", exception);
        }
        return false;
    }

    private async Task ValidateAndCommitPayloadAsync(
        UserHostPayload payload,
        HostProbes probes,
        HostSession session,
        CancellationToken cancellationToken)
    {
        var handshake = await GetCompatibleHostHandshakeAsync(probes, session, cancellationToken).ConfigureAwait(false);
        if (!_userHostPayloadStore!.Matches(payload, handshake))
        {
            throw new InvalidOperationException(
                $"Sunder Host reported deployment identity '{handshake.DeploymentIdentity ?? "missing"}' instead of staged payload identity '{payload.DeploymentIdentity}'.");
        }
        _userHostPayloadStore.Commit(payload);
    }

    private static async Task<HostHandshakeResponse> GetCompatibleHostHandshakeAsync(
        HostProbes probes,
        HostSession session,
        CancellationToken cancellationToken)
    {
        probes.State.EnsureCurrent(session);
        var handshake = await probes.HostHandshake(session.RuntimeUrl, cancellationToken).ConfigureAwait(false);
        probes.State.EnsureCurrent(session);
        var incompatibility = HostProtocolCompatibility.GetManagedSupervisorIncompatibility(handshake);
        if (incompatibility is not null)
        {
            throw new InvalidOperationException(incompatibility);
        }
        return handshake!;
    }

    private async Task<Uri?> RejectOrRemoveMismatchedPublishedRuntimeAsync(
        HostSession session,
        bool allowRebind,
        CancellationToken cancellationToken)
    {
        _runtimeConnectionState.EnsureCurrent(session);
        var runtimeUrl = session.RuntimeUrl;
        var published = RuntimeConnectionInfoStore.Load(_connectionInfoPath);
        if (published is null || published.Matches(runtimeUrl))
        {
            return null;
        }
        if (!published.RuntimeUrl.IsLoopback)
            throw new InvalidOperationException("The published address belongs to a nonlocal Runtime and cannot be rebound.");

        using var previous = _createLocalProbes(new RuntimeConnectionState(published.RuntimeUrl, _ => published));
        var hostHandshake = await previous.HostHandshake(published.RuntimeUrl, cancellationToken).ConfigureAwait(false);
        _runtimeConnectionState.EnsureCurrent(session);
        if (hostHandshake?.ProtocolIdentity == HostProtocol.Identity)
        {
            if (!allowRebind)
                throw new InvalidOperationException($"Sunder Host is already running at '{published.RuntimeUrl}'. Sign-in startup cannot change its address.");
            if (RuntimeConnectionInfoStore.Load(_connectionInfoPath) != published)
                throw new InvalidOperationException("The published Sunder Host changed before rebinding.");
            AppSessionLog.WriteInfo(
                $"Stopping the managed Sunder Host at '{published.RuntimeUrl}' before rebinding to '{runtimeUrl}'.");
            await previous.Shutdown(published.RuntimeUrl, cancellationToken).ConfigureAwait(false);
            if (!await WaitForStoppedRuntimeAsync(published.RuntimeUrl, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    $"The managed Sunder Host at '{published.RuntimeUrl}' did not stop before rebinding to '{runtimeUrl}'.");
            }
            RuntimeConnectionInfoStore.DeleteIfMatches(published, _connectionInfoPath);
            return published.RuntimeUrl;
        }

        var handshake = await previous.RuntimeHandshake(published.RuntimeUrl, cancellationToken).ConfigureAwait(false);
        if (handshake is not null
            || await _isRuntimeHealthyAsync(published.RuntimeUrl, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                $"A Runtime published at '{published.RuntimeUrl}' is still running. Stop it before starting the managed Runtime at '{runtimeUrl}'.");
        }

        if (!_isRuntimeLeaseAvailable())
        {
            var stopped = await WaitForStoppedRuntimeAsync(published.RuntimeUrl, cancellationToken).ConfigureAwait(false);
            if (!stopped)
            {
                throw new InvalidOperationException(
                    $"The Runtime previously published at '{published.RuntimeUrl}' is still releasing local state. Retry after it finishes shutting down.");
            }
        }

        _runtimeConnectionState.EnsureCurrent(session);
        RuntimeConnectionInfoStore.DeleteIfMatches(published, _connectionInfoPath);
        return null;
    }

    private async Task<HostServiceLaunchReceipt> LaunchHostServiceAsync(
        ProcessStartInfo startInfo,
        bool replaceExisting,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _hostServiceManager
                .ReconcileAndLaunchAsync(startInfo, replaceExisting, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HostServiceReplacementException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"Failed to make the Sunder Runtime available using '{startInfo.FileName}'.",
                ex);
        }
    }

    private enum StartupOutcome { Ready, Stopped, TimedOut }

    private async Task<StartupOutcome> WaitForAcceptableRuntimeAsync(
        HostProbes probes,
        HostSession session,
        CancellationToken cancellationToken,
        bool ensureSupervisedRuntime = false,
        HostServiceLaunchReceipt? launchReceipt = null,
        bool respectStopped = false)
    {
        var runtimeUrl = session.RuntimeUrl;
        var startedAt = _timeProvider.GetTimestamp();
        var loggedProcessId = launchReceipt?.ProcessId;
        while (true)
        {
            RefreshPublishedConnection(probes, session);
            var handshake = await probes.RuntimeHandshake(runtimeUrl, cancellationToken);
            probes.State.EnsureCurrent(session);
            if (CanReuseRunningRuntime(handshake))
            {
                return StartupOutcome.Ready;
            }

            var hostStatus = await probes.Status(runtimeUrl, cancellationToken).ConfigureAwait(false);
            probes.State.EnsureCurrent(session);
            if (respectStopped && hostStatus?.DesiredState == HostRuntimeDesiredState.Stopped)
                return StartupOutcome.Stopped;
            if (hostStatus?.State is HostRuntimeState.Failed or HostRuntimeState.CrashLoop)
            {
                throw new InvalidOperationException(
                    $"Sunder Host Runtime startup failed"
                    + (string.IsNullOrWhiteSpace(hostStatus.FailureCode)
                        ? string.Empty
                        : $" ({hostStatus.FailureCode})")
                    + $": {hostStatus.FailureMessage ?? hostStatus.State.ToString()}.");
            }

            if (launchReceipt is not null)
            {
                HostServiceObservation observation;
                try
                {
                    observation = await _hostServiceManager
                        .ObserveAsync(launchReceipt, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    throw HostServiceStartupException.FromObservationError(launchReceipt, exception);
                }

                if (observation.ProcessId is { } observedProcessId
                    && observedProcessId != loggedProcessId)
                {
                    loggedProcessId = observedProcessId;
                    AppSessionLog.WriteInfo(
                        $"Sunder Host service process observed ({HostServiceStartupException.DescribeReceipt(launchReceipt, observedProcessId)}).");
                }
                if (observation.IsTerminal)
                {
                    throw HostServiceStartupException.FromTerminalObservation(launchReceipt, observation);
                }
            }

            var remaining = _startupTimeout - _timeProvider.GetElapsedTime(startedAt);
            if (remaining <= TimeSpan.Zero)
            {
                return StartupOutcome.TimedOut;
            }

            if (ensureSupervisedRuntime)
            {
                using var startDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                startDeadline.CancelAfter(remaining);
                try
                {
                    probes.State.EnsureCurrent(session);
                    if (await probes.Start(runtimeUrl, startDeadline.Token)
                        .ConfigureAwait(false))
                    {
                        ensureSupervisedRuntime = false;
                        continue;
                    }
                }
                catch (OperationCanceledException) when (
                    !cancellationToken.IsCancellationRequested && startDeadline.IsCancellationRequested)
                {
                    return StartupOutcome.TimedOut;
                }
            }

            await _delayAsync(
                remaining < StartupPollInterval ? remaining : StartupPollInterval,
                cancellationToken);
        }
    }

    private async Task<bool> WaitForStoppedRuntimeAsync(Uri runtimeUrl, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 120; attempt++)
        {
            if (!await _isRuntimeHealthyAsync(runtimeUrl, cancellationToken)
                && _isRuntimeLeaseAvailable()
                && _isHostInstanceLockAvailable())
            {
                return true;
            }

            if (attempt < 119)
            {
                await _delayAsync(TimeSpan.FromMilliseconds(250), cancellationToken);
            }
        }

        return false;
    }

    private string? ResolveRuntimeHostPath()
        => ResolveRuntimeHostPath(_startupOptions.RuntimeHostPath, AppContext.BaseDirectory);

    internal static string? ResolveRuntimeHostPath(string? configuredPath, string baseDirectory)
        => ResolveFromPath(configuredPath)
           ?? ResolveFromPath(Path.Combine(baseDirectory, "RuntimeHost"))
           ?? ResolveFromPath(baseDirectory);

    internal static bool CanReuseRunningRuntime(
        RuntimeHandshakeResponse? handshake)
        => RuntimeProtocolCompatibility.IsCompatible(handshake);

    private static bool ShouldUseDefaultHostPayloadStore(
        AppStartupOptions startupOptions,
        Func<string?>? resolveRuntimeHostPath,
        Func<Uri, CancellationToken, Task<RuntimeHandshakeResponse?>>? tryGetRuntimeHandshakeAsync,
        Func<Uri, CancellationToken, Task<bool>>? isRuntimeHealthyAsync,
        Func<Uri, CancellationToken, Task>? shutdownRuntimeAsync,
        IHostServiceManager? hostServiceManager)
    {
        return string.IsNullOrWhiteSpace(startupOptions.RuntimeHostPath)
               && resolveRuntimeHostPath is null
               && tryGetRuntimeHandshakeAsync is null
               && isRuntimeHealthyAsync is null
               && shutdownRuntimeAsync is null
               && hostServiceManager is null;
    }

    private void RefreshPublishedConnection(HostProbes probes, HostSession session)
    {
        var published = RuntimeConnectionInfoStore.Load(_connectionInfoPath);
        if (published?.Matches(session.RuntimeUrl) == true)
            probes.State.RefreshConnection(session, published);
        else
            probes.State.EnsureCurrent(session);
    }

    private static InvalidOperationException CreateRuntimeUrlOccupiedException(Uri runtimeUrl, string? serviceName)
    {
        var serviceDescription = string.IsNullOrWhiteSpace(serviceName)
            ? "a service that does not identify as Sunder.Runtime.Host"
            : $"'{serviceName}'";

        return new InvalidOperationException(
            $"Runtime URL '{runtimeUrl}' is already occupied by {serviceDescription}. Stop that service or choose a different runtime URL.");
    }

    private static string? ResolveFromPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath))
        {
            return fullPath;
        }

        if (!Directory.Exists(fullPath))
        {
            return null;
        }

        foreach (var candidate in GetRuntimeFileCandidates(fullPath))
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static IEnumerable<string> GetRuntimeFileCandidates(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            yield return Path.Combine(directory, "Sunder.Host.Supervisor.exe");
        }
        else
        {
            if (OperatingSystem.IsMacOS()) yield return MacOsSupervisorBundle.ExecutablePath(directory);
            yield return Path.Combine(directory, "Sunder.Host.Supervisor");
        }

        yield return Path.Combine(directory, "Sunder.Host.Supervisor.dll");
    }

    private static bool IsSupervisorExecutable(string path)
    {
        var fileName = Path.GetFileName(path);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(fileName, RuntimeHostName, comparison)
               || string.Equals(fileName, $"{RuntimeHostName}.exe", comparison)
               || string.Equals(fileName, $"{RuntimeHostName}.dll", comparison);
    }

}
