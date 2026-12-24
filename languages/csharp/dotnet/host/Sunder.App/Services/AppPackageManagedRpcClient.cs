using System.Runtime.CompilerServices;
using System.Text.Json;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Rpc;

namespace Sunder.App.Services;

// The shell cancels its own admission waits on shutdown. The package bridge
// must distinguish this from cancellation requested by the package itself.
internal sealed class AppRpcAdmissionClosedException(CancellationToken token)
    : OperationCanceledException("The App is no longer accepting package calls.", token);

// Stable App activation, replaceable Host connection. Ordinary scopes/streams
// capture the inner client; cleanup additionally binds them to its bounded authority.
internal sealed partial class AppPackageManagedRpcClient(ISunderRpcClient initial,
    Func<PackageUiSnapshotDescriptor, CancellationToken, Task<ISunderRpcClient>> open,
    AppPackageGenerationPublication publication, CancellationToken quit = default) : ISunderRpcClient, IAppWebRpcClient
{
    private ISunderRpcClient _current = initial;
    private readonly List<Task> _retirements = [];
    private readonly CancellationTokenSource _closing = new();
    private readonly AsyncLocal<AppPackageRpcCleanupAuthority?> _cleanup = new();
    private AppPackageRpcCleanupAuthority? _cleanupObservation;
    private bool _disposed;
    private TaskCompletionSource _replacementChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool NeedsReconnect
    {
        get
        {
            lock (_retirements) return _current is RuntimeAppWebRpcClient client && !client.HasCurrentProof;
        }
    }

    RuntimeClientResourceLimits IAppWebRpcClient.ResourceLimits
    {
        get { lock (_retirements) return (_current as IAppWebRpcClient)?.ResourceLimits ?? RuntimeClientResourceLimits.Standard; }
    }
    ValueTask<JsonElement> IAppWebRpcClient.InvokeAsync(string endpoint, string service, string method, JsonElement request,
        DateTimeOffset? deadlineUtc, CancellationToken token) => InvokeAsync(new(endpoint), service, method, request, new() { DeadlineUtc = deadlineUtc }, token);
    IAsyncEnumerable<JsonElement> IAppWebRpcClient.SubscribeAsync(string endpoint, string service, string method, JsonElement request,
        DateTimeOffset? deadlineUtc, CancellationToken token) => SubscribeAsync(new(endpoint), service, method, request, new() { DeadlineUtc = deadlineUtc }, token);
    public SunderRpcResourceProfile? ResourceProfile
    {
        get
        {
            lock (_retirements)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _current.ResourceProfile; // Negotiated metadata is safe during composition.
            }
        }
    }
    private ISunderRpcClient Current
        => GetClient(catalogObservation: false);

    private ISunderRpcClient GetClient(bool catalogObservation) => CaptureClient(catalogObservation, allowWait: false).Client;

    private (ISunderRpcClient Client, Task? Wait) CaptureClient(bool catalogObservation, bool allowWait)
    {
        lock (_retirements)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_cleanup.Value is { IsActive: true } cleanup) return (cleanup.Client, null);
            // Generated bindings have a pre-existing, flow-suppressed catalog observer.
            // It may refresh metadata for this exact retiring client, never dispatch
            // business work or borrow another activation's cleanup authority.
            if (catalogObservation && _cleanupObservation is { IsActive: true } observation) return (observation.Client, null);
            if (quit.IsCancellationRequested) throw new AppRpcAdmissionClosedException(quit);
            // Candidate navigation uses the same SDK observer. Only catalog reads can
            // accompany preparation without inheriting the selected view's call context.
            var wait = publication.RequireRuntimeAccess("rpc", catalogObservation, allowWait);
            if (wait is null && NeedsReconnect)
            {
                if (!allowWait) throw RuntimeAppWebRpcClient.Interrupted();
                wait = _replacementChanged.Task;
            }
            return (_current, wait);
        }
    }
    internal async Task<AppPackageRpcReplacement> PrepareAsync(PackageUiSnapshotDescriptor source, CancellationToken token)
        => new(this, await open(source, token).ConfigureAwait(false));
    internal void Commit(ISunderRpcClient replacement)
    {
        lock (_retirements)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var previous = _current;
            _current = replacement;
            _replacementChanged.TrySetResult();
            _replacementChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _retirements.RemoveAll(task => task.IsCompletedSuccessfully);
            _retirements.Add(DisposeClientAsync(previous));
        }
    }
    internal static async Task DisposeClientAsync(ISunderRpcClient client)
    {
        if (client is IAsyncDisposable disposable) await disposable.DisposeAsync().ConfigureAwait(false);
    }

    // Only the host's exact-owner disposal path may acknowledge outstanding work
    // after ordinary access is fenced. This captures the existing session; it cannot
    // reopen/retarget it or override Runtime generation/policy authorization.
    internal IDisposable BeginCleanup(TimeSpan? budget = null)
    {
        var limit = budget ?? AppShutdownBudgets.GenerationRetirement;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(limit, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, AppShutdownBudgets.GenerationRetirement);
        lock (_retirements)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var previous = _cleanup.Value;
            var authority = new AppPackageRpcCleanupAuthority(_current, limit, _cleanup);
            _cleanup.Value = authority;
            _cleanupObservation = authority;
            return new CleanupScope(this, authority, previous);
        }
    }

    private sealed class CleanupScope(AppPackageManagedRpcClient owner, AppPackageRpcCleanupAuthority authority,
        AppPackageRpcCleanupAuthority? previous) : IDisposable
    {
        public void Dispose()
        {
            // Captured ExecutionContexts retain this object, never a reusable permit.
            authority.Complete();
            lock (owner._retirements)
            {
                if (ReferenceEquals(owner._cleanupObservation, authority))
                    owner._cleanupObservation = previous is { IsActive: true } ? previous : null;
            }
            if (ReferenceEquals(owner._cleanup.Value, authority)) owner._cleanup.Value = previous;
        }
    }
    public ValueTask<ISunderRpcCallScope> CreateCallScopeAsync(SunderRpcCallOptions? options = null, CancellationToken cancellationToken = default)
        => StartSetupAsync(false, (client, token) => client.CreateCallScopeAsync(options, token), cancellationToken, options);
    public ValueTask<SunderRpcProviderSnapshot?> GetProviderAsync(SunderRpcEndpointReference endpoint, CancellationToken cancellationToken = default)
        => ReadMetadataAsync((client, token) => client.GetProviderAsync(endpoint, token), cancellationToken);
    public ValueTask<bool> TryReportInvariantViolationAsync(SunderRpcEndpointReference endpoint, Exception exception, CancellationToken cancellationToken = default)
        => Current.TryReportInvariantViolationAsync(endpoint, exception, cancellationToken);
    public ValueTask<SunderRpcCatalogSnapshot> DiscoverAsync(string contractId, CancellationToken cancellationToken = default)
        => ReadMetadataAsync((client, token) => client.DiscoverAsync(contractId, token), cancellationToken);

    private ValueTask<T> ReadMetadataAsync<T>(Func<ISunderRpcClient, CancellationToken, ValueTask<T>> read, CancellationToken cancellationToken)
    {
        return StartSetupAsync(true, Read, cancellationToken);

        async ValueTask<T> Read(ISunderRpcClient client, CancellationToken token)
        {
            try { return await read(client, token).ConfigureAwait(false); }
            catch (Exception error) when (IsMetadataHandoffFailure(error) || client is RuntimeAppWebRpcClient { HasCurrentProof: false }
                && error is SunderRpcException { Error.Code: "rpc.connection.interrupted" or "host.runtime-unavailable" })
            {
                token.ThrowIfCancellationRequested();
                if (client is AppPackageCleanupRpcClient) throw;
                // Discover/GetProvider never dispatch a package method. A socket can
                // disappear during discovery before the heartbeat grace expires.
                var (replacement, wait) = CaptureClient(catalogObservation: true, allowWait: publication.IsPublished);
                if (wait is not null)
                    replacement = await WaitForAccessAsync(wait, true, null, token).ConfigureAwait(false);
                if (ReferenceEquals(client, replacement) || replacement is AppPackageCleanupRpcClient) throw;
                return await read(replacement, token).ConfigureAwait(false);
            }
        }
    }

    private static bool IsMetadataHandoffFailure(Exception error)
        => error is ObjectDisposedException or SunderRpcException
        {
            Error:
            {
                DispatchState: SunderRpcDispatchState.NotDispatched,
                RetrySafety: SunderRpcRetrySafety.Safe,
            } and ({ Kind: SunderRpcErrorKind.StaleEndpoint, Code: "rpc.caller-retired" }
                or { Kind: SunderRpcErrorKind.Unavailable, Code: "rpc.app-session.retired" }),
        };
    public IAsyncEnumerable<SunderRpcCatalogEvent> WatchAsync(long afterRevision, long afterSequence, CancellationToken cancellationToken = default)
        => StartStream(true, (client, token) => client.WatchAsync(afterRevision, afterSequence, token), cancellationToken);
    public ValueTask<JsonElement> InvokeAsync(SunderRpcEndpointReference endpoint, string serviceId, string methodId, JsonElement request, SunderRpcCallOptions? options = null, CancellationToken cancellationToken = default)
    {
        // Publication preparation authorizes only the exact navigation call.
        // Ordinary calls may wait only after this activation has been published.
        if (!publication.IsPublished)
            return Current.InvokeAsync(endpoint, serviceId, methodId, request, options, cancellationToken);
        return StartSetupAsync(false, (client, token) => client.InvokeAsync(endpoint, serviceId, methodId, request, options, token), cancellationToken, options);
    }
    public IAsyncEnumerable<JsonElement> SubscribeAsync(SunderRpcEndpointReference endpoint, string serviceId, string methodId, JsonElement request, SunderRpcCallOptions? options = null, CancellationToken cancellationToken = default)
        => StartStream(false, (client, token) => client.SubscribeAsync(endpoint, serviceId, methodId, request, options, token), cancellationToken, options);

    private ValueTask<T> StartSetupAsync<T>(bool catalogObservation, Func<ISunderRpcClient, CancellationToken, ValueTask<T>> start,
        CancellationToken token, SunderRpcCallOptions? options = null)
    {
        var (client, wait) = CaptureClient(catalogObservation, allowWait: true);
        return wait is null ? start(client, token) : AfterWaitAsync(wait);

        async ValueTask<T> AfterWaitAsync(Task pending)
        {
            var current = await WaitForAccessAsync(pending, catalogObservation, options, token).ConfigureAwait(false);
            return await start(current, token).ConfigureAwait(false);
        }
    }

    private IAsyncEnumerable<T> StartStream<T>(bool catalogObservation, Func<ISunderRpcClient, CancellationToken, IAsyncEnumerable<T>> start,
        CancellationToken token, SunderRpcCallOptions? options = null)
    {
        var (client, wait) = CaptureClient(catalogObservation, allowWait: true);
        if (wait is null && (client is AppPackageCleanupRpcClient || publication.IsPublished))
            return start(client, token);
        return OpenCandidateStreamAsync(token);

        async IAsyncEnumerable<T> OpenCandidateStreamAsync([EnumeratorCancellation] CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (quit.IsCancellationRequested) throw new AppRpcAdmissionClosedException(quit);
            // A stream created during navigation may first be enumerated after preparation ends.
            var pending = wait ?? publication.RequireRuntimeAccess("rpc", catalogObservation, allowWait: true);
            var current = pending is null ? client : await WaitForAccessAsync(pending, catalogObservation, options, cancellation).ConfigureAwait(false);
            await foreach (var item in start(current, cancellation).WithCancellation(cancellation).ConfigureAwait(false))
                yield return item;
        }
    }

    private async ValueTask<ISunderRpcClient> WaitForAccessAsync(Task pending, bool catalogObservation, SunderRpcCallOptions? options, CancellationToken token)
    {
        CancellationToken closing;
        lock (_retirements)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            closing = _closing.Token;
        }
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token, closing, quit, publication.RevocationToken);
        void RequireAdmission()
        {
            token.ThrowIfCancellationRequested();
            // Quit uses CancelAsync. Its own token can precede the linked callback.
            if (quit.IsCancellationRequested) throw new AppRpcAdmissionClosedException(quit);
            if (stopping.IsCancellationRequested) throw new AppRpcAdmissionClosedException(stopping.Token);
        }
        while (true)
        {
            RequireAdmission();
            var timeout = Timeout.InfiniteTimeSpan;
            if (options?.DeadlineUtc is { } deadline)
            {
                var remaining = RemainingTime(deadline);
                timeout = TimeSpan.FromMilliseconds(Math.Min(Math.Ceiling(remaining.TotalMilliseconds), uint.MaxValue - 1));
            }
            try { await pending.WaitAsync(timeout, stopping.Token).ConfigureAwait(false); }
            catch (TimeoutException) { continue; }
            // Revocation can cancel the publication task before the linked wait.
            catch (OperationCanceledException error) when (error.CancellationToken == stopping.Token
                || error.CancellationToken == publication.RevocationToken)
            {
                token.ThrowIfCancellationRequested();
                throw new AppRpcAdmissionClosedException(error.CancellationToken);
            }
            lock (_retirements)
            {
                RequireAdmission();
                if (options?.DeadlineUtc is { } dispatchDeadline) RemainingTime(dispatchDeadline);
                ObjectDisposedException.ThrowIf(_disposed, this);
                var wait = publication.RequireRuntimeAccess("rpc", catalogObservation, allowWait: true);
                if (wait is null && !NeedsReconnect) return _current;
                pending = wait ?? _replacementChanged.Task;
            }
        }
    }

    private static TimeSpan RemainingTime(DateTimeOffset deadline)
    {
        var remaining = deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
            throw new SunderRpcException(new(SunderRpcErrorKind.DeadlineExceeded,
                "rpc.call.deadline-exceeded", "The deadline elapsed before the package was ready."));
        return remaining;
    }

    public async ValueTask DisposeAsync()
    {
        Task[] tasks;
        lock (_retirements)
        {
            if (_disposed) return;
            _disposed = true;
            _cleanupObservation?.Complete();
            _cleanupObservation = null;
            tasks = _retirements.Append(DisposeClientAsync(_current)).ToArray();
            _retirements.Clear();
        }
        _closing.Cancel();
        _closing.Dispose();
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }
}

internal sealed class AppPackageRpcReplacement(AppPackageManagedRpcClient owner, ISunderRpcClient replacement) : IAsyncDisposable
{
    private ISunderRpcClient? _replacement = replacement;
    internal void Commit()
    {
        var client = _replacement ?? throw new InvalidOperationException("RPC replacement already consumed.");
        owner.Commit(client);
        _replacement = null;
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _replacement, null) is { } client)
            await AppPackageManagedRpcClient.DisposeClientAsync(client).ConfigureAwait(false);
    }
}
