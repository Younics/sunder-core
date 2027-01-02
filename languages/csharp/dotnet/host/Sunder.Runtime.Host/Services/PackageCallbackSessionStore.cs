using Sunder.Runtime.Contracts;
using Sunder.Sdk.Abstractions;
using PackageCallbackCancellationReason = Sunder.Sdk.Callbacks.PackageCallbackCancellationReason;

namespace Sunder.Runtime.Host.Services;

internal sealed class PackageCallbackSessionStore
{
    private readonly object _syncRoot = new();
    private readonly Dictionary<string, ActivePackageCallbackSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<PackageCallbackStartKey, ActivePackageCallbackSession> _starts = [];
    private bool _stopping;

    public PackageCallbackStartReservation BeginStart(
        PackageCallbackStartKey key,
        int maximumSessions,
        Func<ActivePackageCallbackSession> createSession)
    {
        lock (_syncRoot)
        {
            if (_stopping)
            {
                throw new RuntimeUnavailableException("Package callback sessions are shutting down.");
            }
            key.Presentation.ThrowIfCancellationRequested();
            if (key.Presentation.CanBeCanceled && _starts.Keys.Any(k => k.Presentation == key.Presentation))
                throw new RuntimeConflictException("Finish or cancel the current sign-in first.");
            if (_starts.TryGetValue(key, out var existing))
            {
                return new(existing, IsOwner: false);
            }
            if (_sessions.Count >= maximumSessions)
            {
                throw new RuntimeConflictException("Too many package callback sessions are active. Wait for an existing session to finish and retry.");
            }

            var session = createSession();
            _sessions.Add(session.SessionId, session);
            _starts.Add(key, session);
            return new(session, IsOwner: true);
        }
    }

    public bool TryPublishPending(ActivePackageCallbackSession session, PackageCallbackSessionResponse status, Uri callbackUri)
    {
        lock (_syncRoot)
        {
            if (_stopping || session.StartKey.Presentation.IsCancellationRequested
                || !_sessions.TryGetValue(session.SessionId, out var current)
                || !ReferenceEquals(current, session)
                || session.State != PackageCallbackLifecycleState.Starting)
            {
                return false;
            }

            session.CallbackServer.RegisterHandler(session.SessionId, callbackUri, session.CompleteAsync);
            session.Status = status;
            session.State = PackageCallbackLifecycleState.Pending;
            return true;
        }
    }

    public bool TryFinishStart(ActivePackageCallbackSession session, PackageCallbackLifecycleState terminalState)
    {
        lock (_syncRoot)
        {
            if (!_sessions.TryGetValue(session.SessionId, out var current)
                || !ReferenceEquals(current, session)
                || session.State != PackageCallbackLifecycleState.Starting)
            {
                return false;
            }

            session.State = terminalState;
            RemoveLocked(session);
            return true;
        }
    }

    // The local callback path/state and the presentation's ticket are separate.
    // A re-opened document has a new lifetime, even when it reuses a surface ID.
    private ActivePackageCallbackSession? FindCallerLocked(string packageId, string sessionId, Guid activationId,
        CancellationToken presentation)
    {
        var session = presentation.CanBeCanceled
            ? _sessions.Values.FirstOrDefault(s => s.StartKey.Presentation == presentation && s.CallerSessionId == sessionId)
            : _sessions.GetValueOrDefault(sessionId);
        return session is not null && session.StartKey.Presentation == presentation && !presentation.IsCancellationRequested
            && session.ActivationId == activationId && string.Equals(session.PackageId, packageId, StringComparison.OrdinalIgnoreCase)
            ? session : null;
    }

    public PackageCallbackSessionResponse? GetStatus(string packageId, string sessionId, Guid activationId,
        bool claimLaunch, CancellationToken presentation)
    {
        lock (_syncRoot)
        {
            var session = FindCallerLocked(packageId, sessionId, activationId, presentation);
            if (claimLaunch)
            {
                if (!presentation.CanBeCanceled || session is not { State: PackageCallbackLifecycleState.Pending, LaunchClaimed: false })
                    return null;
                session.LaunchClaimed = true;
            }
            return session?.Status;
        }
    }

    public PackageCallbackCancellationWork? TryCancel(
        string packageId,
        string sessionId,
        Guid activationId,
        DateTimeOffset removeAtUtc,
        CancellationToken presentation)
    {
        lock (_syncRoot)
        {
            var session = FindCallerLocked(packageId, sessionId, activationId, presentation);
            if (session is null) return null;

            if (session.State == PackageCallbackLifecycleState.Completing)
            {
                if (session.CompletionCancellation is null || session.CompletionCancellationRequested)
                {
                    return null;
                }

                session.CompletionCancellationRequested = true;
                return new PackageCallbackCancellationWork(
                    session,
                    PackageCallbackCancellationReason.CallerRequested,
                    CancelCompletion: true);
            }
            if (session.State != PackageCallbackLifecycleState.Pending)
            {
                return null;
            }

            session.CallbackServer.UnregisterHandler(session.SessionId);
            session.State = PackageCallbackLifecycleState.Cancelled;
            session.ExpiresAtUtc = removeAtUtc;
            session.Status = session.Status! with
            {
                State = PackageCallbackSessionState.Cancelled,
                Message = "The callback session was cancelled.",
            };
            RemoveStartLocked(session);
            return new PackageCallbackCancellationWork(
                session,
                PackageCallbackCancellationReason.CallerRequested,
                CancelCompletion: false);
        }
    }

    public string? GetPackageId(string sessionId)
    {
        lock (_syncRoot) return _sessions.GetValueOrDefault(sessionId)?.PackageId;
    }

    public ActivePackageCallbackSession? TryClaimCompletion(string sessionId, Guid activationId)
    {
        lock (_syncRoot)
        {
            if (!_sessions.TryGetValue(sessionId, out var session)
                || session.ActivationId != activationId
                || session.StartKey.Presentation.IsCancellationRequested
                || session.StartKey.Presentation.CanBeCanceled && !session.LaunchClaimed
                || session.State != PackageCallbackLifecycleState.Pending)
            {
                return null;
            }

            session.State = PackageCallbackLifecycleState.Completing;
            session.CompletionCancellation = new CancellationTokenSource();
            session.CompletionWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.CallbackServer.UnregisterHandler(sessionId);
            return session;
        }
    }

    public PackageCallbackSessionResponse Complete(
        ActivePackageCallbackSession session,
        PackageCallbackSessionResponse status,
        DateTimeOffset removeAtUtc)
    {
        lock (_syncRoot)
        {
            if (!_sessions.TryGetValue(session.SessionId, out var current)
                || !ReferenceEquals(current, session)
                || session.State != PackageCallbackLifecycleState.Completing)
            {
                return session.Status ?? status;
            }
            if (session.CompletionCancellationRequested)
            {
                status = status with
                {
                    State = PackageCallbackSessionState.Cancelled,
                    Message = "The callback session was cancelled.",
                };
            }

            session.Status = status;
            session.ExpiresAtUtc = removeAtUtc;
            RemoveStartLocked(session);
            session.State = status.State switch
            {
                PackageCallbackSessionState.Completed => PackageCallbackLifecycleState.Completed,
                PackageCallbackSessionState.Cancelled => PackageCallbackLifecycleState.Cancelled,
                PackageCallbackSessionState.Expired => PackageCallbackLifecycleState.Expired,
                _ => PackageCallbackLifecycleState.Failed,
            };
            return status;
        }
    }

    public IReadOnlyList<PackageCallbackCancellationWork> Sweep(DateTimeOffset now, TimeSpan terminalRetention)
    {
        lock (_syncRoot)
        {
            var cancellations = new List<PackageCallbackCancellationWork>();
            foreach (var session in _sessions.Values.ToArray())
            {
                if (session.ExpiresAtUtc > now || session.State == PackageCallbackLifecycleState.Completing)
                {
                    continue;
                }

                if (session.State == PackageCallbackLifecycleState.Starting)
                {
                    session.State = PackageCallbackLifecycleState.Expired;
                    RemoveLocked(session);
                    cancellations.Add(new(session, PackageCallbackCancellationReason.Expired, CancelCompletion: false));
                }
                else if (session.State == PackageCallbackLifecycleState.Pending)
                {
                    session.CallbackServer.UnregisterHandler(session.SessionId);
                    session.State = PackageCallbackLifecycleState.Expired;
                    session.ExpiresAtUtc = now + terminalRetention;
                    session.Status = session.Status! with
                    {
                        State = PackageCallbackSessionState.Expired,
                        Message = "The callback session expired.",
                    };
                    RemoveStartLocked(session);
                    cancellations.Add(new(session, PackageCallbackCancellationReason.Expired, CancelCompletion: false));
                }
                else
                {
                    RemoveLocked(session);
                }
            }
            return cancellations;
        }
    }

    public IReadOnlyList<PackageCallbackCancellationWork> RemovePackage(string packageId)
        => CancelWhere(
            session => string.Equals(session.PackageId, packageId, StringComparison.OrdinalIgnoreCase),
            PackageCallbackCancellationReason.PackageUnloaded,
            beginShutdown: false);

    internal IReadOnlyList<PackageCallbackCancellationWork> RemovePresentation(CancellationToken presentation, int? startCall)
        => CancelWhere(session => presentation.CanBeCanceled && session.StartKey.Presentation == presentation
                && (startCall is null || session.StartKey.PresentationCall == startCall),
            PackageCallbackCancellationReason.CallerRequested, beginShutdown: false);

    public IReadOnlyList<PackageCallbackCancellationWork> Clear()
        => CancelWhere(
            static _ => true,
            PackageCallbackCancellationReason.PackageUnloaded,
            beginShutdown: false);

    internal IReadOnlyList<PackageCallbackCancellationWork> Reconcile(IReadOnlyDictionary<string, Guid> activations)
        => CancelWhere(session => !activations.TryGetValue(session.PackageId, out var activationId)
            || activationId != session.ActivationId, PackageCallbackCancellationReason.PackageUnloaded, beginShutdown: false);

    public PackageCallbackShutdownWork BeginShutdown()
    {
        var cancellations = CancelWhere(
            static _ => true,
            PackageCallbackCancellationReason.HostShutdown,
            beginShutdown: true);
        lock (_syncRoot)
        {
            return new PackageCallbackShutdownWork(
                cancellations,
                _sessions.Values
                    .Where(static session => session.State == PackageCallbackLifecycleState.Completing)
                    .Select(static session => session.CompletionWork!.Task)
                    .ToArray());
        }
    }

    private IReadOnlyList<PackageCallbackCancellationWork> CancelWhere(
        Func<ActivePackageCallbackSession, bool> predicate,
        PackageCallbackCancellationReason reason,
        bool beginShutdown)
    {
        lock (_syncRoot)
        {
            if (beginShutdown)
            {
                _stopping = true;
            }

            var cancellations = new List<PackageCallbackCancellationWork>();
            foreach (var session in _sessions.Values.Where(predicate).ToArray())
            {
                if (session.State == PackageCallbackLifecycleState.Completing)
                {
                    if (reason == PackageCallbackCancellationReason.CallerRequested && !session.CompletionCancellationRequested)
                    {
                        session.CompletionCancellationRequested = true;
                        cancellations.Add(new(session, reason, CancelCompletion: true));
                    }
                    continue;
                }
                if (session.State is PackageCallbackLifecycleState.Starting or PackageCallbackLifecycleState.Pending)
                {
                    session.CallbackServer.UnregisterHandler(session.SessionId);
                    session.State = PackageCallbackLifecycleState.Cancelled;
                    RemoveLocked(session);
                    cancellations.Add(new(session, reason, CancelCompletion: false));
                }
                else
                {
                    RemoveLocked(session);
                }
            }
            return cancellations;
        }
    }

    private void RemoveLocked(ActivePackageCallbackSession session)
    {
        _sessions.Remove(session.SessionId);
        RemoveStartLocked(session);
    }

    private void RemoveStartLocked(ActivePackageCallbackSession session)
    {
        if (_starts.TryGetValue(session.StartKey, out var current) && ReferenceEquals(current, session))
        {
            _starts.Remove(session.StartKey);
        }
    }
}

internal enum PackageCallbackLifecycleState
{
    Starting,
    Pending,
    Completing,
    Completed,
    Failed,
    Cancelled,
    Expired,
}

internal readonly record struct PackageCallbackStartKey(
    string PackageId,
    Guid ActivationId,
    string CallbackHandlerId,
    string ParametersKey,
    CancellationToken Presentation,
    int PresentationCall);

internal readonly record struct PackageCallbackStartReservation(
    ActivePackageCallbackSession Session,
    bool IsOwner);

internal readonly record struct PackageCallbackCancellationWork(
    ActivePackageCallbackSession Session,
    PackageCallbackCancellationReason Reason,
    bool CancelCompletion);

internal readonly record struct PackageCallbackShutdownWork(
    IReadOnlyList<PackageCallbackCancellationWork> Cancellations,
    IReadOnlyList<Task> CompletingTasks);

internal sealed class ActivePackageCallbackSession(
    string packageId,
    Guid activationId,
    PackageCallbackStartKey startKey,
    string sessionId,
    IPackageCallbackHandler handler,
    PackageCallbackServer callbackServer,
    DateTimeOffset expiresAtUtc,
    CancellationTokenSource pendingCancellation,
    Func<IReadOnlyDictionary<string, string?>, CancellationToken, Task<bool>> completeAsync)
{
    public string PackageId { get; } = packageId;
    public Guid ActivationId { get; } = activationId;
    public PackageCallbackStartKey StartKey { get; } = startKey;
    public string SessionId { get; } = sessionId;
    public string CallerSessionId { get; } = startKey.Presentation.CanBeCanceled ? Guid.NewGuid().ToString("N") : sessionId;
    public bool LaunchClaimed { get; set; }
    public IPackageCallbackHandler Handler { get; } = handler;
    public PackageCallbackServer CallbackServer { get; } = callbackServer;
    public DateTimeOffset ExpiresAtUtc { get; set; } = expiresAtUtc;
    public CancellationTokenSource PendingCancellation { get; } = pendingCancellation;
    public Func<IReadOnlyDictionary<string, string?>, CancellationToken, Task<bool>> CompleteAsync { get; } = completeAsync;
    public PackageCallbackLifecycleState State { get; set; } = PackageCallbackLifecycleState.Starting;
    public PackageCallbackSessionResponse? Status { get; set; }
    public TaskCompletionSource<PackageCallbackSessionResponse?> StartCompletion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationTokenSource? CompletionCancellation { get; set; }
    public bool CompletionCancellationRequested { get; set; }
    public TaskCompletionSource? CompletionWork { get; set; }
}
