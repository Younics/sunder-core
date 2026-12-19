using System.Diagnostics;
using System.Reflection;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.LocalState;
using Sunder.Sdk.Compatibility;

namespace Sunder.App.Services;

internal interface IAppPackagePolicy
{
    Task RequireLoadAsync(PackageUiSnapshotDescriptor snapshot, CancellationToken token);
    Task RequireRetainedLoadAsync(PackageUiSnapshotDescriptor snapshot, AppPackageLoadAdmission admission, CancellationToken token)
        => admission.PermitId is null ? RequireLoadAsync(snapshot, token)
            : Task.FromException(new InvalidOperationException("Tracked App activation revalidation is unavailable."));
    bool OwnsRetirement(RuntimeAppActivationRetirementRequirement requirement) => false;
    bool HasRetiredActivation(RuntimeAppActivationRetirementRequirement requirement) => false;
    void SetRetirementHandler(Func<IReadOnlyList<RuntimeAppActivationRetirementRequirement>, CancellationToken, Task> handler) { }

    async Task<AppPackageLoadAdmission> AcquireLoadAsync(PackageUiSnapshotDescriptor snapshot, Guid activationId, CancellationToken token)
    {
        await RequireLoadAsync(snapshot, token).ConfigureAwait(false);
        return new(activationId, permitId: null);
    }
}

internal sealed class UnavailableAppPackagePolicy : IAppPackagePolicy
{
    internal static UnavailableAppPackagePolicy Instance { get; } = new();
    public Task RequireLoadAsync(PackageUiSnapshotDescriptor snapshot, CancellationToken token)
        => Task.FromException(new InvalidOperationException(PackagePolicyErrorCodes.AppProcessSupervisionRequired));
}

internal interface IAppPolicyConnection
{
    string? DiagnosticPhase => null;
    Task<RuntimeHandshakeResponse> HandshakeAsync(CancellationToken token);
    Task<RuntimeAppPolicySessionDescriptor> OpenAsync(RuntimeAppPolicySessionOpenRequest request, CancellationToken token);
    RuntimeHandshakeResponse HeartbeatHandshake(CancellationToken token, Action<Guid> observeGateway);
    RuntimeAppPolicySessionStatus Heartbeat(RuntimeAppPolicySessionRequest request, CancellationToken token);
    Task<RuntimeAppPackageLoadPermitResult> PermitAsync(RuntimeAppPackageLoadPermitRequest request, CancellationToken token);
    Task<RuntimeAppActivationRetirementResult> RetireAsync(RuntimeAppActivationRetirementRequest request, CancellationToken token)
        => Task.FromException<RuntimeAppActivationRetirementResult>(new NotSupportedException("App activation retirement is unavailable."));
    Task<RuntimeAppPolicySessionStatus> ShutdownAsync(RuntimeAppPolicySessionRequest request, CancellationToken token);
}

internal sealed partial class AppProcessPolicySupervisor : IAppPackagePolicy, IAsyncDisposable
{
    private readonly IAppPolicyConnection _connection;
    private readonly Func<Guid, RuntimeAppProcessIdentity> _identity;
    private readonly Action _shutdownApp;
    private readonly Action<string>? _onConnectionLost;
    private readonly Action<string>? _forceExit;
    internal event Action<Guid>? Reconnected;
    private readonly Func<RuntimeContinuousClockReading> _clock;
    private readonly TimeProvider _time;
    private readonly Action<string> _writeDiagnostic;
    private readonly SemaphoreSlim _openGate = new(1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationTokenSource _quit = new();
    internal CancellationToken QuitToken => _quit.Token;
    private readonly object _proofGate = new();
    private volatile RuntimeAppPolicySessionRequest? _session;
    private RuntimeAppProcessIdentity? _process;
    private string? _processRecordId;
    private long _proofGeneration;
    private long _sessionGeneration;
    private TaskCompletionSource? _reconnecting;
    private RuntimeContinuousClockReading? _lastProof;
    private Task _heartbeats = Task.CompletedTask;
    private Thread? _watchdog;
    private bool _armed;
    private int _shutdownRequested;
    private bool _admissionClosed;
    private readonly object _disposeGate = new();
    private Task? _disposeTask;
    private readonly object _retirementGate = new();
    private Func<IReadOnlyList<RuntimeAppActivationRetirementRequirement>, CancellationToken, Task>? _retirementHandler;
    private Task _retirements = Task.CompletedTask;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string> _retiredActivations = new();
    private sealed record TrackedActivation(string FirstSession, string FirstPermit, RuntimeAppPackageLoadPermitResult RetirementPermit);
    private readonly Dictionary<Guid, TrackedActivation> _activations = [];
    private readonly HashSet<Guid> _retiring = [];

    public bool OwnsRetirement(RuntimeAppActivationRetirementRequirement requirement)
        => _session is { } session && requirement.PolicySessionId == session.SessionId;

    public bool HasRetiredActivation(RuntimeAppActivationRetirementRequirement requirement)
        => OwnsRetirement(requirement) && _retiredActivations.TryGetValue(requirement.AppActivationId, out var packageId)
            && packageId == requirement.Package.PackageId;

    public void SetRetirementHandler(Func<IReadOnlyList<RuntimeAppActivationRetirementRequirement>, CancellationToken, Task> handler)
    {
        lock (_retirementGate) _retirementHandler = handler;
    }

    internal AppProcessPolicySupervisor(AppRuntimeProcessTransport transport, Action shutdownApp)
        : this(new Connection(new RuntimeManagementClient(transport.PolicyTransport), transport), runtimeId =>
        {
            using var process = Process.GetCurrentProcess();
            return new(process.Id, RuntimeProcessIdentity.Birth(process), RuntimeProcessIdentity.ExecutableHash(process),
                RuntimeProcessIdentity.BuildIdentity(typeof(AppProcessPolicySupervisor).Assembly), Guid.NewGuid(), runtimeId);
        }, shutdownApp, null, RuntimeContinuousClock.Read, TimeProvider.System, forceExit: Environment.FailFast) { }

    internal AppProcessPolicySupervisor(IAppPolicyConnection connection, Func<Guid, RuntimeAppProcessIdentity> identity,
        Action shutdownApp, Action<string>? onConnectionLost, Func<RuntimeContinuousClockReading> clock, TimeProvider time,
        Action<string>? writeDiagnostic = null, Action<string>? forceExit = null)
    {
        _connection = connection; _identity = identity; _shutdownApp = shutdownApp; _onConnectionLost = onConnectionLost; _clock = clock; _time = time;
        _writeDiagnostic = writeDiagnostic ?? AppSessionLog.WritePolicySupervisionDiagnostic;
        _forceExit = forceExit;
    }

    public async Task RequireLoadAsync(PackageUiSnapshotDescriptor snapshot, CancellationToken token)
        => _ = await GetPermitAsync(snapshot, null, token).ConfigureAwait(false);

    public async Task RequireRetainedLoadAsync(PackageUiSnapshotDescriptor snapshot, AppPackageLoadAdmission admission, CancellationToken token)
    {
        // Revalidate the exact existing activation. An untracked permit loses the
        // selected target/capability proof and can downgrade its retirement authority.
        if (admission.ActivationId == Guid.Empty || string.IsNullOrWhiteSpace(admission.PermitId))
            throw new InvalidOperationException("A tracked App activation admission is required for revalidation.");
        lock (_proofGate)
        {
            if (!_activations.TryGetValue(admission.ActivationId, out var tracked) || tracked.FirstSession != admission.PolicySessionId
                || tracked.FirstPermit != admission.PermitId || _retiring.Contains(admission.ActivationId))
                throw new InvalidOperationException("The retained App activation permit no longer matches its load admission.");
        }
        await AcquireLoadAsync(snapshot, admission.ActivationId, token).ConfigureAwait(false);
    }

    public async Task<AppPackageLoadAdmission> AcquireLoadAsync(PackageUiSnapshotDescriptor snapshot, Guid activationId, CancellationToken token)
    {
        if (activationId == Guid.Empty) throw new ArgumentException("An actual activation identity is required.", nameof(activationId));
        // Installed UI needs the same exact retirement authority as development
        // UI. Retiring an activation never removes its durable security subjects.
        var (permit, generation) = await GetPermitAsync(snapshot, activationId, token).ConfigureAwait(false);
        lock (_proofGate)
        {
            ThrowIfAdmissionClosed();
            if (generation != _proofGeneration || permit.Session != _session || _retiring.Contains(activationId) || _retiredActivations.ContainsKey(activationId)) throw LostConnection();
            if (!_activations.TryGetValue(activationId, out var tracked))
                _activations.Add(activationId, new(permit.Session.SessionId, permit.PermitId!, permit));
            else if (tracked.RetirementPermit.Session != permit.Session)
                _activations[activationId] = tracked with { RetirementPermit = permit };
        }
        return new(activationId, permit.PermitId, cancel => RetireAsync(activationId, cancel))
            { PolicySessionId = permit.Session.SessionId, ConnectionGeneration = generation };
    }

    private async Task RetireAsync(Guid activationId, CancellationToken token)
    {
        RuntimeAppPackageLoadPermitResult permit;
        lock (_proofGate)
        {
            if (!_activations.TryGetValue(activationId, out var tracked)) return;
            _retiring.Add(activationId);
            permit = tracked.RetirementPermit;
            // An authenticated replacement has no authority for an activation
            // it never readmitted. Its predecessor's callers can no longer run.
            if (_session is { } current && current != permit.Session)
            {
                _activations.Remove(activationId);
                _retiring.Remove(activationId);
                _retiredActivations.TryAdd(activationId, permit.Package.PackageId);
                return;
            }
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(AppShutdownBudgets.GenerationRetirement);
        var retired = await _connection.RetireAsync(new(permit.Session, activationId, permit.PermitId!), timeout.Token).ConfigureAwait(false);
        if (retired.Session != permit.Session || retired.AppActivationId != activationId
            || retired.LoadPermitId != permit.PermitId || retired.State != "retired")
            throw new InvalidDataException("The Host did not acknowledge the exact App activation retirement.");
        lock (_proofGate)
        {
            if (_activations.TryGetValue(activationId, out var tracked) && tracked.RetirementPermit.Session != permit.Session) throw LostConnection();
            _activations.Remove(activationId);
            _retiring.Remove(activationId);
            _retiredActivations.TryAdd(activationId, permit.Package.PackageId);
        }
    }

    private async Task<(RuntimeAppPackageLoadPermitResult Permit, long Generation)> GetPermitAsync(PackageUiSnapshotDescriptor snapshot, Guid? activationId, CancellationToken token)
    {
        if (snapshot.PolicySubject is null || snapshot.SnapshotId is not { Length: 32 }) throw new InvalidOperationException(PackagePolicyErrorCodes.AppProcessSupervisionRequired);
        var implementedCapabilities = GetImplementedObservationCapabilities(snapshot.Target);
        await _openGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            SetLoadPhase("checking", snapshot.SessionGeneration);
            long generation;
            lock (_proofGate)
            {
                ThrowIfAdmissionClosed();
                if (_reconnecting is not null) throw LostConnection();
                generation = _proofGeneration;
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            if (_session is null)
            {
                SetLoadPhase("handshake", snapshot.SessionGeneration);
                var handshake = await _connection.HandshakeAsync(timeout.Token).ConfigureAwait(false);
                if (handshake.RuntimeInstanceId == Guid.Empty) throw new InvalidDataException("App supervision Runtime identity is missing.");
                SetLoadPhase("opening", snapshot.SessionGeneration);
                await OpenSessionAsync(handshake, generation, timeout.Token).ConfigureAwait(false);
                lock (_proofGate)
                {
                    ThrowIfAdmissionClosed();
                    if (_watchdog is null) StartSupervision();
                }
            }
            SetLoadPhase("permit", snapshot.SessionGeneration);
            var request = new RuntimeAppPackageLoadPermitRequest(_session!, snapshot.PolicySubject)
            {
                SnapshotId = snapshot.SnapshotId, AppActivationId = activationId,
                AppTarget = activationId is null ? null : snapshot.Target,
                AppImplementedCapabilities = implementedCapabilities,
            };
            var permit = await _connection.PermitAsync(request, timeout.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested && !_stopping.IsCancellationRequested) throw LostConnection();
            // A publication fence grants nothing. Wait before loading package code,
            // repeating only this exact permit request while the presentation is current.
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping.Token);
            while (!permit.Allowed && permit.ErrorCode == RuntimeAppPackageLoadPermitResult.PublicationPending
                && permit.PermitId is null && permit.Session == request.Session && permit.Package == request.Package
                && permit.AppActivationId == activationId)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(350), waiting.Token).ConfigureAwait(false);
                lock (_proofGate)
                {
                    ThrowIfAdmissionClosed();
                    if (_proofGeneration != generation || _session != request.Session) throw LostConnection();
                }
                using var exchange = CancellationTokenSource.CreateLinkedTokenSource(waiting.Token);
                exchange.CancelAfter(TimeSpan.FromSeconds(5));
                permit = await _connection.PermitAsync(request, exchange.Token).ConfigureAwait(false);
                exchange.Token.ThrowIfCancellationRequested();
            }
            if (!permit.Allowed || permit.Session != _session || permit.Package != snapshot.PolicySubject || string.IsNullOrWhiteSpace(permit.PermitId)
                || permit.AppActivationId != activationId
                || snapshot.SourceKind == PackageSourceKind.Installed && permit.Development
                || snapshot.SourceKind == PackageSourceKind.Dev && !permit.Development)
                throw new InvalidOperationException(permit.ErrorCode ?? PackagePolicyErrorCodes.AppProcessSupervisionRequired);
            if (permit.Lease is not null) ValidateLease(permit.Lease);
            lock (_proofGate)
            {
                ThrowIfAdmissionClosed();
                if (generation != _proofGeneration || _session != request.Session) throw LostConnection();
                UpdateProof();
                _armed = true;
            }
            return (permit, generation);
        }
        finally
        {
            SetLoadPhase("idle", snapshot.SessionGeneration);
            _openGate.Release();
        }
    }

    private async Task<RuntimeAppPolicySessionRequest> OpenSessionAsync(RuntimeHandshakeResponse handshake, long generation, CancellationToken token)
    {
        RuntimeAppProcessIdentity identity;
        string? reconnectRecord;
        string? previousSession;
        lock (_proofGate)
        {
            ThrowIfAdmissionClosed();
            _process ??= _identity(handshake.RuntimeInstanceId);
            identity = _process with { RuntimeInstanceId = handshake.RuntimeInstanceId };
            reconnectRecord = _processRecordId;
            previousSession = _session?.SessionId;
        }
        if (reconnectRecord is not null && !handshake.SupportedFeatures.Contains(RuntimeProtocolFeatures.AppSessionReconnectV1))
            throw new InvalidOperationException("This Runtime does not support reconnecting open package views.");
        var opened = await _connection.OpenAsync(new(identity) { ReconnectRecordId = reconnectRecord, PreviousSessionId = previousSession }, token).ConfigureAwait(false);
        if (opened.Process != identity || opened.State != RuntimeAppPolicySessionStates.Active
            || opened.SessionId == previousSession || !Guid.TryParseExact(opened.SessionId, "N", out _))
            throw new InvalidDataException("App supervision identity differs.");
        lock (_proofGate)
        {
            ThrowIfAdmissionClosed();
            token.ThrowIfCancellationRequested();
            if (_proofGeneration != generation) throw LostConnection();
            _processRecordId ??= opened.SessionId;
            _sessionGeneration = generation;
            return _session = new(opened.SessionId, identity.AppGenerationId, identity.RuntimeInstanceId);
        }
    }

    internal void BeginShutdown()
    {
        lock (_proofGate)
        {
            if (_admissionClosed) return;
            _admissionClosed = true;
            _reconnecting?.TrySetCanceled();
        }
        _ = _quit.CancelAsync();
        // Closing admission is not policy denial: ordinary cleanup may continue
        // renewing valid proof. Actual policy shutdown still fixes the deadline.
        WriteDiagnostic("cleanup-started");
    }

    private void ThrowIfAdmissionClosed()
    {
        if (_admissionClosed || _shutdownRequested != 0 || _stopping.IsCancellationRequested)
            throw new InvalidOperationException(PackagePolicyErrorCodes.AppProcessTerminationRequired);
    }

    internal static IReadOnlyList<string>? GetImplementedObservationCapabilities(PackageTargetDescriptor target)
    {
        // This allow-list describes this App implementation, not just types found
        // in its SDK or a declaration supplied by the package. Older targets send
        // no new JSON member to older strict Hosts.
        var required = target.RequiredHostCapabilities.Where(capability => capability is
            SunderSdkCapabilities.WorkerExecutionObservationsV1 or SunderSdkCapabilities.PackageDevelopmentRevisionsV1 or SunderSdkCapabilities.PackageDevelopmentReloadV1 or SunderSdkCapabilities.PackageDevelopmentLogsV1 or SunderSdkCapabilities.PackageDevelopmentLogQueriesV1 or SunderSdkCapabilities.PackageDevelopmentViewsV1 or SunderSdkCapabilities.PackageDevelopmentFeedbackV1 or SunderSdkCapabilities.AppActivationServicesV1
            or SunderSdkCapabilities.NativeBrowserTabsV1 or SunderSdkCapabilities.SystemPermissionsV1)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (required.Length == 0) return null;
        if (target.Role != "app" || target.Kind != "avalonia"
            && !(target.Kind == "web" && required is [SunderSdkCapabilities.SystemPermissionsV1]))
            throw new InvalidDataException("The selected App target cannot implement these capabilities.");
        return required;
    }

    private void StartSupervision()
    {
        SetHeartbeatPhase("scheduled");
        WriteDiagnostic("started");
        // Even synchronously completed open/permit calls can originate on the UI
        // dispatcher or inside a package RPC. Neither context owns supervision.
        if (ExecutionContext.IsFlowSuppressed()) Start();
        else
        {
            using var suppressed = ExecutionContext.SuppressFlow();
            Start();
        }

        void Start()
        {
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _heartbeats = completed.Task;
            var heartbeat = new Thread(() =>
            {
                try { HeartbeatLoop(_stopping.Token); completed.TrySetResult(); }
                catch (Exception error) { RecordHeartbeatFailure(error); completed.TrySetException(error); }
            }) { IsBackground = true, Name = "Sunder App policy heartbeat" };
            heartbeat.Start();
            _watchdog = new Thread(WatchdogLoop) { IsBackground = true, Name = "Sunder App policy watchdog" };
            _watchdog.Start();
        }
    }

    private void HeartbeatLoop(CancellationToken token)
    {
        using var activity = AppPolicySchedulingActivity.Begin();
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                RuntimeAppPolicySessionRequest session;
                long generation;
                lock (_proofGate) { session = _session!; generation = _proofGeneration; }
                SetHeartbeatPhase("handshake");
                var started = _clock();
                var handshake = _connection.HeartbeatHandshake(deadline.Token, observed =>
                {
                    ObserveRuntimeIdentity(observed);
                    if (observed != session.RuntimeInstanceId)
                        InvalidateConnection("runtime-instance-changed", generation);
                });
                deadline.Token.ThrowIfCancellationRequested();
                bool needsReadmission;
                lock (_proofGate)
                {
                    if (_proofGeneration != generation || !IsFreshAttempt(started, _clock())) throw LostConnection();
                    needsReadmission = _sessionGeneration != _proofGeneration || handshake.RuntimeInstanceId != session.RuntimeInstanceId;
                }
                Exception? openFailure = null;
                if (needsReadmission)
                {
                    try { session = OpenSessionAsync(handshake, generation, deadline.Token).GetAwaiter().GetResult(); }
                    catch (Exception error) when (handshake.RuntimeInstanceId == session.RuntimeInstanceId)
                    {
                        // A still-current session may require retirement or actual
                        // policy shutdown before it will allow a new connection.
                        openFailure = error;
                    }
                }
                SetHeartbeatPhase("status");
                var status = _connection.Heartbeat(session, deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                ObserveSessionStatus(status);
                if (status.SessionId != session.SessionId)
                    throw InvalidateConnection("session-identity-changed", generation);
                bool requestShutdown;
                bool recovered = false;
                lock (_proofGate)
                {
                    if (_session != session || _proofGeneration != generation || !IsFreshAttempt(started, _clock()))
                        throw LostConnection();
                    requestShutdown = status.ShutdownRequired && Interlocked.Exchange(ref _shutdownRequested, 1) == 0;
                    if (requestShutdown && !_armed)
                    {
                        _lastProof = _clock();
                        _armed = true;
                    }
                    if (openFailure is null && !status.ShutdownRequired && _shutdownRequested == 0)
                    {
                        if (status.State != RuntimeAppPolicySessionStates.Active)
                            throw InvalidateConnection("session-inactive", generation);
                        UpdateProof();
                        _armed = true;
                        recovered = _reconnecting is not null;
                        CompleteReconnect();
                    }
                }
                if (requestShutdown)
                {
                    WriteDiagnostic("shutdown-requested");
                    _shutdownApp();
                }
                else if (!status.ShutdownRequired)
                {
                    ObserveRetirements(status.Retirements);
                    if (openFailure is not null) throw LostConnection();
                    RecordHeartbeatSuccess();
                    if (recovered) Reconnected?.Invoke(session.RuntimeInstanceId);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                // Failed attempts never renew proof. Record only bounded metadata;
                // the independent native-clock watchdog still owns the fixed grace.
                RecordHeartbeatFailure(error);
            }
            SetHeartbeatPhase("delay");
            if (WaitForNextHeartbeat(token)) return;
        }
    }

    private bool WaitForNextHeartbeat(CancellationToken token)
    {
        // The system path does not use a managed timer or a ThreadPool continuation.
        if (ReferenceEquals(_time, TimeProvider.System)) return token.WaitHandle.WaitOne(TimeSpan.FromSeconds(1));
        using var elapsed = new ManualResetEvent(false);
        using var timer = _time.CreateTimer(static state => ((EventWaitHandle)state!).Set(),
            elapsed, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        return WaitHandle.WaitAny([elapsed, token.WaitHandle]) == 1;
    }

    private void WatchdogLoop()
    {
        while (true)
        {
            lock (_proofGate) if (_stopping.IsCancellationRequested && !_armed) return;
            CheckWatchdog();
            Thread.Sleep(100);
        }
    }

    private void ObserveRetirements(IReadOnlyList<RuntimeAppActivationRetirementRequirement> requirements)
    {
        var owned = requirements.Where(OwnsRetirement).ToArray();
        if (owned.Length == 0 || _stopping.IsCancellationRequested) return;
        lock (_retirementGate)
        {
            if (!_retirements.IsCompleted || _retirementHandler is not { } handler) return;
            // Cleanup may block on package code; it must never occupy heartbeat proof.
            if (ExecutionContext.IsFlowSuppressed()) _retirements = Task.Run(RetireAsync);
            else { using (ExecutionContext.SuppressFlow()) _retirements = Task.Run(RetireAsync); }
            async Task RetireAsync()
            {
                try { await handler(owned, _stopping.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
                catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
                {
                    AppSessionLog.WriteError("An App activation retirement request could not be acknowledged.", error);
                }
            }
        }
    }

    internal void CheckWatchdog()
    {
        var reason = "heartbeat-grace-expired";
        lock (_proofGate)
        {
            if (!_armed) return;
            try
            {
                var now = _clock();
                if (_lastProof is not null && now.SameEpoch(_lastProof) && now.Ticks >= _lastProof.Ticks
                    && (Int128)now.Ticks - _lastProof.Ticks < (Int128)now.Frequency * RuntimePolicyTiming.AppHeartbeatGraceSeconds) return;
                if (_lastProof is null) reason = "missing-proof";
                else if (!now.SameEpoch(_lastProof)) reason = "clock-epoch-changed";
                else if (now.Ticks < _lastProof.Ticks) reason = "clock-regressed";
            }
            catch (Exception) { reason = "clock-read-failed"; }
            if (_shutdownRequested != 0)
            {
                _armed = false;
                var diagnostic = DescribeSupervision("shutdown-grace-expired");
                TryWriteDiagnostic(diagnostic);
                _forceExit?.Invoke(diagnostic);
            }
            else InvalidateConnection(reason, _proofGeneration);
        }
    }

    private static InvalidOperationException LostConnection() => new(PackagePolicyErrorCodes.AppProcessSupervisionRequired);

    private static bool IsFreshAttempt(RuntimeContinuousClockReading start, RuntimeContinuousClockReading end)
        => end.SameEpoch(start) && end.Ticks >= start.Ticks
            && (Int128)end.Ticks - start.Ticks < (Int128)end.Frequency * RuntimePolicyTiming.AppHeartbeatGraceSeconds;

    private Exception InvalidateConnection(string reason, long generation)
    {
        lock (_proofGate)
        {
            if (_shutdownRequested == 0 && _proofGeneration == generation && _reconnecting is null)
            {
                var diagnostic = DescribeSupervision(reason);
                _proofGeneration++;
                _armed = false;
                _lastProof = null;
                _reconnecting = new(TaskCreationOptions.RunContinuationsAsynchronously);
                TryWriteDiagnostic(diagnostic);
                _onConnectionLost?.Invoke(diagnostic);
            }
        }
        return LostConnection();
    }

    internal Task? PendingConnection
    {
        get { lock (_proofGate) return _reconnecting?.Task; }
    }

    internal long ConnectionGeneration { get { lock (_proofGate) return _proofGeneration; } }

    internal void ReportTransportLoss(long generation) => InvalidateConnection("package-transport-lost", generation);

    internal bool HasProof(long generation)
    {
        CheckWatchdog();
        lock (_proofGate) return _shutdownRequested == 0 && _armed && _reconnecting is null && generation == _proofGeneration;
    }

    private void CompleteReconnect()
    {
        _reconnecting?.TrySetResult();
        _reconnecting = null;
    }

    private void UpdateProof()
    {
        var now = _clock();
        // A response racing the watchdog after resume must not revive an expired grace.
        if (_armed && (_lastProof is not { } previous || !now.SameEpoch(previous) || now.Ticks < previous.Ticks
            || (Int128)now.Ticks - previous.Ticks >= (Int128)now.Frequency * RuntimePolicyTiming.AppHeartbeatGraceSeconds))
        {
            throw InvalidateConnection("late-proof", _proofGeneration);
        }
        _lastProof = now;
    }

    private void ValidateLease(RuntimePolicyLeaseStatus lease)
    {
        var now = _clock();
        var evidence = lease.Clock;
        if (lease.Watermark is not { PackagePolicyRevision: > 0 }
            || lease.ResponseNonce is not { Length: 32 } || lease.ResponseSha256 is not { Length: 64 }
            || lease.ObservedAtUtc is null || lease.ValidUntilUtc - lease.ObservedAtUtc != TimeSpan.FromSeconds(RuntimePolicyTiming.LeaseSeconds)
            || evidence is null || evidence.BootSessionId != now.BootSessionId || evidence.ClockSource != now.Source || evidence.TicksPerSecond != now.Frequency
            || (Int128)evidence.DeadlineTicks - evidence.RequestStartedTicks != (Int128)now.Frequency * RuntimePolicyTiming.LeaseSeconds
            || now.Ticks < evidence.RequestStartedTicks || now.Ticks < evidence.HighWaterTicks || now.Ticks >= evidence.DeadlineTicks)
            throw new InvalidOperationException(PackagePolicyErrorCodes.AppProcessSupervisionRequired);
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate) return new(_disposeTask ??= StopForExitAsync());
    }

    private async Task StopForExitAsync()
    {
        BeginShutdown();
        // Only the final exit handoff stops proof. Never let a racing active reply
        // restart its grace after Runtime has been told the process is exiting.
        lock (_proofGate) Interlocked.Exchange(ref _shutdownRequested, 1);
        WriteDiagnostic("exit-handoff");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        if (_session is not null)
        {
            try { await _connection.ShutdownAsync(_session, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false); }
            catch (Exception error) { RecordHeartbeatFailure(error, "shutdown", "shutdown-request-failed"); }
        }
        _stopping.Cancel();
        try { await _heartbeats.WaitAsync(timeout.Token).ConfigureAwait(false); }
        catch (Exception error) { RecordHeartbeatFailure(error, "shutdown", "heartbeat-stop-failed"); }
        SetHeartbeatPhase(_heartbeats.IsCompleted ? "stopped" : "stop-pending");
        lock (_proofGate)
        {
            _reconnecting?.TrySetCanceled(_stopping.Token);
        }
    }

    private sealed class Connection(RuntimeManagementClient client, AppRuntimeProcessTransport transport) : IAppPolicyConnection
    {
        public string? DiagnosticPhase => transport.DiagnosticPhase;
        public Task<RuntimeHandshakeResponse> HandshakeAsync(CancellationToken token) => transport.HandshakeAsync(token);
        public RuntimeHandshakeResponse HeartbeatHandshake(CancellationToken token, Action<Guid> observeGateway)
            => transport.HeartbeatHandshake(token, observeGateway);
        public Task<RuntimeAppPolicySessionDescriptor> OpenAsync(RuntimeAppPolicySessionOpenRequest request, CancellationToken token) => client.OpenAppPolicySessionAsync(request, token);
        public RuntimeAppPolicySessionStatus Heartbeat(RuntimeAppPolicySessionRequest request, CancellationToken token) => transport.Heartbeat(request, token);
        public Task<RuntimeAppPackageLoadPermitResult> PermitAsync(RuntimeAppPackageLoadPermitRequest request, CancellationToken token) => client.GetAppPackageLoadPermitAsync(request, token);
        public Task<RuntimeAppActivationRetirementResult> RetireAsync(RuntimeAppActivationRetirementRequest request, CancellationToken token) => client.RetireAppActivationAsync(request, token);
        public Task<RuntimeAppPolicySessionStatus> ShutdownAsync(RuntimeAppPolicySessionRequest request, CancellationToken token) => client.ShutdownAppPolicySessionAsync(request, token);
    }
}
