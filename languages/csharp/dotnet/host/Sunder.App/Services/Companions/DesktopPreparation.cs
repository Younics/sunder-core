using Microsoft.Extensions.DependencyInjection;
using Sunder.App.Composition;
using Sunder.App.Models;

namespace Sunder.App.Services;

// Program owns the pending connection until the primary Avalonia App claims
// the same service provider. No second state read, transport or Host launcher
// is needed for native fallback or later management.
internal sealed class DesktopPreparation : IDisposable
{
    private readonly CancellationTokenSource _deadline = new(StartupAttemptDeadline.DefaultTimeout);
    private readonly Lazy<ServiceProvider> _services;
    private CancellationTokenRegistration _shutdown;
    private App? _app;
    private bool _claimed;
    private bool _disposed;

    internal AppPackageResourceAssemblyRegistry Resources { get; } = new();
    internal DesktopBrowserWindows Windows { get; } = new();
    internal Task<RuntimeConnectionState.LocalHostOperation?> Opening { get; }

    internal DesktopPreparation(AppStartupOptions options) : this(options, OpenAsync) { }

    internal DesktopPreparation(AppStartupOptions options,
        Func<ServiceProvider, DesktopBrowserWindows, CancellationToken, Task<RuntimeConnectionState.LocalHostOperation?>> open)
    {
        _services = new(() => SunderAppComposition.CreateServiceProvider(
            () => _app ?? throw new InvalidOperationException("The Desktop window owner is not ready."), options, Resources));
        Opening = Task.Run(async () =>
        {
            try
            {
                _deadline.Token.ThrowIfCancellationRequested();
                return await open(_services.Value, Windows, _deadline.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
            {
                // Never log a private bootstrap address or browser diagnostic.
                if (!_deadline.IsCancellationRequested)
                    AppSessionLog.WriteInfo("The installed workspace could not open. Continuing in the native window.");
                return null;
            }
        });
    }

    private static Task<RuntimeConnectionState.LocalHostOperation?> OpenAsync(ServiceProvider services,
        DesktopBrowserWindows windows, CancellationToken token)
    {
        var options = services.GetRequiredService<AppStartupOptions>();
        var address = ShellStartupCoordinator.ResolveRuntimeUrl(options, services.GetRequiredService<ShellState>(), []);
        if (!DesktopStartup.Eligible(options, address)) return Task.FromResult<RuntimeConnectionState.LocalHostOperation?>(null);
        return DesktopStartup.TryOpenAsync(services.GetRequiredService<RuntimeAvailabilityManager>(),
            services.GetRequiredService<RuntimeConnectionState>(), address, windows, token);
    }

    internal ServiceProvider Attach(App app)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_app is not null) throw new InvalidOperationException("Desktop preparation was already attached.");
        _app = app;
        return _services.Value;
    }

    internal void Claim(OwnedTaskObserver tasks)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_app is null || _claimed) throw new InvalidOperationException("Desktop preparation cannot be claimed.");
        _shutdown = tasks.Token.Register(_deadline.Cancel);
        tasks.Observe(Opening, "starting the installed workspace");
        _claimed = true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _shutdown.Dispose();
        if (_claimed)
        {
            _deadline.Dispose();
            return;
        }
        // The framework failed before the App could own shutdown. Cancel the
        // launch, close even a confirmed window and drain the connection before
        // releasing the services it uses. No dispatcher is available here.
        _deadline.Cancel();
        BoundedCleanup.RunAsync("abandoning Desktop startup", () => Task.Run(AbandonAsync),
            AppShutdownBudgets.BrowserCleanup).GetAwaiter().GetResult();
    }

    private async Task AbandonAsync()
    {
        try { await Task.WhenAll(Opening, Windows.DisposeAsync().AsTask()).ConfigureAwait(false); }
        finally
        {
            _deadline.Dispose();
            if (_services.IsValueCreated) await _services.Value.DisposeAsync().ConfigureAwait(false);
        }
    }
}
