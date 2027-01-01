namespace Sunder.Runtime.Host.Services;

internal enum RuntimeOperationRejection
{
    Unspecified,
    Shutdown,
    IntegrityFence,
}

internal sealed class RuntimeOperationRejectedException(
    RuntimeOperationRejection reason = RuntimeOperationRejection.Unspecified)
    : InvalidOperationException("The Runtime is shutting down and is not accepting new operations.")
{
    internal RuntimeOperationRejection Reason { get; } = reason;
}

internal sealed class RuntimeOperationGate : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _syncRoot = new();
    private bool _stopping;
    private bool _stopped;
    private bool _integrityFenced;
    private readonly TaskCompletionSource _shutdownCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly RuntimeEventStreamService? _eventStream;
    private readonly TimeSpan _shutdownTimeout;
    private bool _gateDrained;

    public RuntimeOperationGate(
        RuntimeEventStreamService? eventStream = null,
        RuntimeLifecyclePolicyOptions? lifecyclePolicy = null)
    {
        _eventStream = eventStream;
        _shutdownTimeout = (lifecyclePolicy ?? new RuntimeLifecyclePolicyOptions()).ShutdownTimeout;
    }

    public ValueTask<Lease> EnterAsync(CancellationToken cancellationToken = default)
        => EnterAsync(cancellationToken, stageSweep: false);

    internal ValueTask<Lease> EnterStageSweepAsync(CancellationToken cancellationToken = default)
        => EnterAsync(cancellationToken, stageSweep: true);

    private async ValueTask<Lease> EnterAsync(CancellationToken cancellationToken, bool stageSweep)
    {
        lock (_syncRoot)
        {
            if (_stopping || _integrityFenced)
            {
                throw RejectionUnderLock();
            }
        }

        var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        try
        {
            await _gate.WaitAsync(linkedCancellation.Token);
        }
        catch (OperationCanceledException) when (stageSweep && _shutdown.IsCancellationRequested)
        {
            linkedCancellation.Dispose();
            lock (_syncRoot)
            {
                // A sweeper needs the reason it lost admission. Ordinary
                // requests retain their existing queued cancellation outcome.
                if (_integrityFenced || !cancellationToken.IsCancellationRequested)
                {
                    throw RejectionUnderLock();
                }
            }
            throw;
        }
        catch
        {
            linkedCancellation.Dispose();
            throw;
        }

        RuntimeOperationRejectedException? rejection = null;
        lock (_syncRoot)
        {
            if (_stopping || _integrityFenced)
            {
                rejection = RejectionUnderLock();
            }
        }
        if (rejection is not null)
        {
            _gate.Release();
            linkedCancellation.Dispose();
            throw rejection;
        }

        // The periodic check needs the gate to inspect stages consistently.
        // Announcing an empty check interrupts editors on every timer tick.
        return new Lease(this, linkedCancellation, stageSweep ? null : _eventStream?.BeginPackageOperation());
    }

    private RuntimeOperationRejectedException RejectionUnderLock()
        => new(_integrityFenced ? RuntimeOperationRejection.IntegrityFence : RuntimeOperationRejection.Shutdown);

    public async Task ShutdownAsync(Func<Task> cleanup)
        => await ShutdownAsync(_ => cleanup(), CancellationToken.None);

    public async Task ShutdownAsync(
        Func<CancellationToken, Task> cleanup,
        CancellationToken cancellationToken = default)
    {
        Task? existingShutdown = null;
        var publishShutdown = true;
        lock (_syncRoot)
        {
            if (_stopped)
            {
                return;
            }
            if (_stopping)
            {
                existingShutdown = _shutdownCompletion.Task;
            }
            else
            {
                _stopping = true;
                publishShutdown = !_integrityFenced;
            }
        }

        if (existingShutdown is not null)
        {
            await existingShutdown;
            return;
        }

        using var timeout = new CancellationTokenSource(_shutdownTimeout);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeout.Token);
        var gateEntered = false;
        try
        {
            if (publishShutdown)
            {
                _eventStream?.PublishOperationPhase(Sunder.Runtime.Contracts.RuntimeOperationPhase.ShuttingDown);
            }
            _shutdown.Cancel();
            try
            {
                await _gate.WaitAsync(deadline.Token);
                gateEntered = true;
            }
            catch (OperationCanceledException exception) when (
                timeout.IsCancellationRequested
                && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"The Runtime operation gate did not drain within {_shutdownTimeout.TotalSeconds:0.###} seconds.",
                    exception);
            }

            var cleanupTask = Task.Run(
                () => cleanup(deadline.Token),
                CancellationToken.None);
            try
            {
                await cleanupTask.WaitAsync(deadline.Token);
            }
            catch (OperationCanceledException exception) when (
                timeout.IsCancellationRequested
                && !cancellationToken.IsCancellationRequested)
            {
                _ = ObserveCleanupAsync(cleanupTask);
                throw new TimeoutException(
                    $"Runtime operation cleanup did not finish within {_shutdownTimeout.TotalSeconds:0.###} seconds.",
                    exception);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                _ = ObserveCleanupAsync(cleanupTask);
                throw;
            }
        }
        finally
        {
            lock (_syncRoot)
            {
                _stopped = true;
                _gateDrained = gateEntered;
            }
            _shutdownCompletion.TrySetResult();
            if (gateEntered)
            {
                _gate.Release();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync(static () => Task.CompletedTask);
        _shutdown.Dispose();
        if (_gateDrained)
        {
            _gate.Dispose();
        }
    }

    internal void FenceForIntegrityFailure()
    {
        var publishShutdown = false;
        lock (_syncRoot)
        {
            if (_stopped || _integrityFenced)
            {
                return;
            }
            _integrityFenced = true;
            publishShutdown = !_stopping;
        }
        if (publishShutdown)
        {
            _eventStream?.PublishOperationPhase(Sunder.Runtime.Contracts.RuntimeOperationPhase.ShuttingDown);
        }
        try
        {
            _shutdown.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static async Task ObserveCleanupAsync(Task cleanup)
    {
        try
        {
            await cleanup;
        }
        catch
        {
        }
    }

    internal sealed class Lease : IAsyncDisposable
    {
        private RuntimeOperationGate? _owner;
        private readonly CancellationTokenSource _cancellation;
        private readonly IDisposable? _activity;

        internal Lease(RuntimeOperationGate owner, CancellationTokenSource cancellation, IDisposable? activity)
        {
            _owner = owner;
            _cancellation = cancellation;
            _activity = activity;
        }

        public CancellationToken CancellationToken => _cancellation.Token;

        internal IDisposable? BeginStageCleanup() => _owner?._eventStream?.BeginPackageOperation();

        public ValueTask DisposeAsync()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is not null)
            {
                _activity?.Dispose();
                _cancellation.Dispose();
                owner._gate.Release();
            }

            return ValueTask.CompletedTask;
        }
    }
}
