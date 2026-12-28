using Sunder.App.Bridge;

namespace Sunder.App.Services;

// Resolved last by activation, so DI retires package-owned services before the scoped App services.
internal sealed class AppPackageBridgeLifetime : IAsyncDisposable
{
    private readonly object _gate = new();
    private CancellationTokenSource? _stopping;
    private TaskCompletionSource? _startCompleted;
    private Task? _disposal;
    internal AppPackageBridgeHost? Host { get; set; }
    internal IAppPackageActivationV1? Activation { get; set; }

    internal void Start(CancellationToken revocation, CancellationToken quit)
    {
        // Activation work survives session replacement. Quit closes ordinary
        // RPC admission before view teardown, which may itself await this work.
        CancellationToken token;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposal is not null, this);
            if (_stopping is not null) throw new InvalidOperationException("App activation already started.");
            _stopping = CancellationTokenSource.CreateLinkedTokenSource(revocation, quit);
            token = _stopping.Token;
            _startCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        // Package code may initiate shutdown itself. Never call it under the
        // gate, or release the activation while its Start is still on the stack.
        try { if (!token.IsCancellationRequested) Activation!.Start(token); }
        finally { _startCompleted.SetResult(); }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new(_disposal ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        await Task.Yield();
        try
        {
            try { if (_stopping is not null) await _stopping.CancelAsync().ConfigureAwait(false); }
            finally
            {
                if (_startCompleted is not null) await _startCompleted.Task.ConfigureAwait(false);
                if (Activation is { } activation) await activation.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _stopping?.Dispose();
            Activation = null;
            if (Host is { } host) await host.DisposeAsync().ConfigureAwait(false);
            Host = null;
        }
    }
}
