using Avalonia.Controls;
using Sunder.App.Bridge;

namespace Sunder.App.Services;

internal sealed class AppNativeBrowserService(
    IAppWebViewFactory factory, IUiDispatcher ui, AppPackageGenerationPublication publication)
    : IAsyncDisposable
{
    private readonly string _profileRoot = AppLocalState.GetPath("native-tabs", Guid.NewGuid().ToString("N"));
    private readonly HashSet<Tab> _tabs = [];
    private Task? _retirement;
    private bool _disposed;

    public Task<IAppNativeBrowserTabV1> CreateTabAsync(CancellationToken cancellationToken = default)
        => ui.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequirePublished();
            var browser = factory.Create(Path.Combine(_profileRoot, Guid.NewGuid().ToString("N")));
            browser.PreventReuse();
            browser.ConfigureNativeTab();
            var tab = new Tab(this, browser);
            _tabs.Add(tab);
            return Task.FromResult<IAppNativeBrowserTabV1>(tab);
        });

    private void RequirePublished()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        publication.RevocationToken.ThrowIfCancellationRequested();
        if (!publication.IsPublished)
            throw new InvalidOperationException("A native browser tab requires an active App package.");
    }

    public ValueTask DisposeAsync() => new(ui.InvokeAsync(() => _retirement ??= RetireAsync()));

    private async Task RetireAsync()
    {
        _disposed = true;
        try { await Task.WhenAll(_tabs.ToArray().Select(tab => tab.DisposeAsync().AsTask())); }
        finally { await factory.RetireActivationAsync(_profileRoot); }
        if (Directory.Exists(_profileRoot)) Directory.Delete(_profileRoot, recursive: true);
    }

    private sealed class Tab : IAppNativeBrowserTabV1
    {
        private readonly AppNativeBrowserService _owner;
        private readonly IAppWebView _browser;
        private readonly IUiDispatcher _ui;
        private readonly CancellationToken _activation;
        private Automation? _automation;
        private AppWebContentServer? _snapshot;
        private bool _navigationRequested;
        private Task? _userHistory;
        private Task? _retirement;
        private bool _closing;
        private bool _failed;

        public Tab(AppNativeBrowserService owner, IAppWebView browser)
        {
            _owner = owner;
            _browser = browser;
            _ui = owner.Ui;
            _activation = owner.RevocationToken;
            browser.NavigationStarting += OnNavigationStarting;
            browser.NavigationCompleted += OnNavigationCompleted;
            browser.ResourceRequested += OnResourceRequested;
            browser.NewWindowRequested += OnNewWindowRequested;
            browser.Failed += OnFailed;
        }

        public Control View => _browser.Control;
        public Uri? Address { get; private set; }
        public long DocumentRevision { get; private set; }
        public bool IsNavigating { get; private set; }
        public bool IsAutomating => _automation is not null;
        public event EventHandler? StateChanged;
        public event Action<Uri>? NewTabRequested;

        public Task<Uri> SetLocalContentAsync(string entryPoint, IReadOnlyDictionary<string, string> files,
            CancellationToken cancellationToken = default) => _ui.InvokeAsync(() =>
        {
            RequireUserControl(cancellationToken);
            if (_snapshot is not null || _navigationRequested)
                throw new InvalidOperationException("Only a new tab can be configured for local content.");
            _snapshot = AppWebContentServer.StartSnapshot(entryPoint, files);
            try { _browser.RestrictToSnapshot(_snapshot.Origin.Port); }
            catch { _failed = true; throw; }
            return _snapshot.SnapshotEntry;
        });

        private void Navigate(Uri address)
        {
            if (!IsAllowedDocument(address))
                throw new ArgumentException("This address is outside the tab's allowed documents.", nameof(address));
            _navigationRequested = true;
            _browser.Navigate(address);
        }

        public Task NavigateAsync(Uri address, CancellationToken cancellationToken = default)
            => _ui.InvokeAsync(() =>
            {
                RequireUserControl(cancellationToken);
                Navigate(address);
                return Task.CompletedTask;
            });

        public Task<bool> NavigateHistoryAsync(AppNativeBrowserHistoryActionV1 action, CancellationToken cancellationToken = default)
            => _ui.InvokeAsync(async () =>
            {
                RequireUserControl(cancellationToken);
                if (IsNavigating || Address is null) return false;
                var history = _browser.TryNavigateHistoryAsync(action);
                _userHistory = history;
                try { return await history; }
                finally { _userHistory = null; }
            });

        private void RequireUserControl(CancellationToken token)
        {
            RequireAlive(token);
            if (IsAutomating) throw new InvalidOperationException("Take back control before navigating this tab.");
            if (_userHistory is not null) throw new InvalidOperationException("A user history action is in progress.");
        }

        public Task<T> AutomateAsync<T>(Func<IAppNativeBrowserAutomationV1, CancellationToken, Task<T>> run,
            CancellationToken cancellationToken = default)
            => _ui.InvokeAsync(async () =>
            {
                ArgumentNullException.ThrowIfNull(run);
                RequireUserControl(cancellationToken);
                using var automation = new Automation(this, cancellationToken);
                _automation = automation;
                var inputLocked = false;
                try
                {
                    await _browser.SetUserInputEnabledAsync(false);
                    inputLocked = true;
                    StateChanged?.Invoke(this, EventArgs.Empty);
                    automation.Token.ThrowIfCancellationRequested();
                    var result = await run(automation, automation.Token);
                    automation.Token.ThrowIfCancellationRequested();
                    return result;
                }
                finally
                {
                    try { await automation.CancelAndDrainAsync(); }
                    finally
                    {
                        try
                        {
                            if (!_closing && !_failed && inputLocked)
                            {
                                try { await _browser.SetUserInputEnabledAsync(true); }
                                catch
                                {
                                    _failed = true;
                                    Address = null;
                                    throw;
                                }
                            }
                        }
                        finally
                        {
                            _automation = null;
                            automation.Settled.TrySetResult();
                            if (!_closing && !_activation.IsCancellationRequested) StateChanged?.Invoke(this, EventArgs.Empty);
                        }
                    }
                }
            });

        public Task TakeBackControlAsync() => _ui.InvokeAsync(async () =>
        {
            if (_automation is not { } automation) return;
            try { await automation.CancelAndDrainAsync(); }
            finally { await automation.Settled.Task; }
        });

        public ValueTask DisposeAsync() => new(_ui.InvokeAsync(() => _retirement ??= RetireAsync()));

        private async Task RetireAsync()
        {
            _closing = true;
            if (_userHistory is { } history)
            {
                // The GLib callback still owns the native view. Its caller
                // observes the result; retirement only needs it to settle.
                try { await history; }
                catch (Exception) { }
            }
            try { await TakeBackControlAsync(); }
            finally
            {
                // Keep refusing new requests until all accepted work has drained.
                _browser.NavigationStarting -= OnNavigationStarting;
                _browser.NavigationCompleted -= OnNavigationCompleted;
                _browser.ResourceRequested -= OnResourceRequested;
                _browser.NewWindowRequested -= OnNewWindowRequested;
                _browser.Failed -= OnFailed;
                _owner._tabs.Remove(this);
                try
                {
                    _browser.Dispose();
                    await _browser.DrainNativeRetirementAsync();
                }
                finally
                {
                    if (_snapshot is not null) await _snapshot.DisposeAsync();
                }
            }
        }

        private void RequireAlive(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _activation.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_closing, this);
            if (_failed) throw new InvalidOperationException("This native tab is unavailable.");
        }

        private void OnNavigationStarting(object? sender, AppWebNavigationStartingEventArgs args)
        {
            args.Cancel = _closing || _failed || _activation.IsCancellationRequested || !IsAllowedDocument(args.Uri);
            // Child documents are subject to the same navigation policy, but
            // WebKit only completes navigations for the tab's main frame.
            if (args.Cancel || args.IsSubframe) return;
            _navigationRequested = true;
            DocumentRevision++;
            IsNavigating = true;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        private void OnNavigationCompleted(object? sender, AppWebNavigationCompletedEventArgs args)
        {
            if (_closing || _failed || _activation.IsCancellationRequested || !IsNavigating) return;
            IsNavigating = false;
            Address = args.Succeeded && IsAllowedDocument(args.Uri) ? args.Uri : null;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        private void OnFailed(object? sender, AppWebViewFailedEventArgs args)
        {
            _failed = true;
            IsNavigating = false;
            Address = null;
            if (_automation is { } automation) _ = automation.CancelAndDrainAsync();
            if (!_closing && !_activation.IsCancellationRequested) StateChanged?.Invoke(this, EventArgs.Empty);
        }

        private void OnResourceRequested(object? sender, AppWebResourceRequestedEventArgs args)
        {
            if (_closing || _failed || _activation.IsCancellationRequested) { args.Cancel = true; return; }
            args.Cancel = _snapshot is not null
                ? args.Method != "GET" || !(_snapshot.ContainsSnapshotFile(args.Uri, document: false) || args.Uri.Scheme == "data")
                : !(IsPageAddress(args.Uri)
                    || args.Uri is { IsAbsoluteUri: true, Scheme: "data" or "blob" or "ws" or "wss" }
                    || args.Uri is { IsAbsoluteUri: true, AbsoluteUri: "about:blank" or "about:srcdoc" });
        }

        private void OnNewWindowRequested(object? sender, AppWebNewWindowRequestedEventArgs args)
        {
            args.Handled = true;
            if (_snapshot is null && !_closing && !_failed && !_activation.IsCancellationRequested && IsPageAddress(args.Uri))
                NewTabRequested?.Invoke(args.Uri!);
        }

        private void RequireDocument(long expectedRevision)
        {
            if (IsNavigating || Address is null || DocumentRevision != expectedRevision)
                throw new InvalidOperationException("The native tab has navigated. Confirm the current document before retrying.");
        }

        private bool IsAllowedDocument(Uri? address) => IsPageAddress(address)
            && (_snapshot is null || _snapshot.ContainsSnapshotFile(address!, document: true));

        private static bool IsPageAddress(Uri? address) => address is { IsAbsoluteUri: true, Scheme: "http" or "https" }
            && address.UserInfo.Length == 0 && address.Host.Length != 0;

        private sealed class Automation(Tab tab, CancellationToken cancellationToken) : IAppNativeBrowserAutomationV1, IDisposable
        {
            private readonly CancellationTokenSource _lifetime = CancellationTokenSource.CreateLinkedTokenSource(tab._activation, cancellationToken);
            private readonly SemaphoreSlim _operation = new(1);
            private Task? _drain;

            internal CancellationToken Token => _lifetime.Token;
            internal TaskCompletionSource Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task NavigateAsync(Uri address) => RunAsync(token => NavigateAndWaitAsync(() =>
            {
                tab.Navigate(address);
                return Task.FromResult(true);
            }, token));

            public Task<bool> NavigateHistoryAsync(long expectedDocumentRevision, AppNativeBrowserHistoryActionV1 action)
                => RunAsync(token =>
                {
                    tab.RequireDocument(expectedDocumentRevision);
                    return NavigateAndWaitAsync(() => tab._browser.TryNavigateHistoryAsync(action), token);
                });

            private async Task<bool> NavigateAndWaitAsync(Func<Task<bool>> start, CancellationToken token)
            {
                if (tab.IsNavigating) throw new InvalidOperationException("A native tab navigation is already in progress.");
                var revision = tab.DocumentRevision;
                var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Complete(object? sender, AppWebNavigationCompletedEventArgs args)
                {
                    if (tab.DocumentRevision == revision && !tab._failed) return;
                    if (args.Succeeded && tab.Address is not null) finished.TrySetResult();
                    else finished.TrySetException(new InvalidOperationException("The native tab could not navigate to this address."));
                }
                void Fail(object? sender, AppWebViewFailedEventArgs args) => finished.TrySetException(args.Error);
                tab._browser.NavigationCompleted += Complete;
                tab._browser.Failed += Fail;
                try
                {
                    if (!await start()) return false;
                    await finished.Task.WaitAsync(token);
                    // WebKitGTK can report a navigation before the parser has
                    // executed the page's scripts. Do not issue an action against
                    // a partial document or retry that action after it ran.
                    if (OperatingSystem.IsLinux())
                    {
                        var loaded = tab.DocumentRevision;
                        var readiness = tab._snapshot is null ? "document.readyState !== 'loading'" : "document.readyState === 'complete'";
                        while (true)
                        {
                            token.ThrowIfCancellationRequested();
                            tab.RequireDocument(loaded);
                            var ready = await tab._browser.EvaluateJsonAsync($"location.protocol !== 'about:' && {readiness}");
                            tab.RequireDocument(loaded);
                            if (ready == "true") break;
                            await Task.Delay(25, token);
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    tab.IsNavigating = false;
                    tab.Address = null;
                    tab._browser.Stop();
                    throw;
                }
                finally
                {
                    tab._browser.NavigationCompleted -= Complete;
                    tab._browser.Failed -= Fail;
                }
                return true;
            }

            public Task<string?> EvaluateAsync(long expectedDocumentRevision, string expression) => RunAsync(async _ =>
            {
                tab.RequireDocument(expectedDocumentRevision);
                var result = await tab._browser.EvaluateJsonAsync(expression);
                tab.RequireDocument(expectedDocumentRevision);
                return result;
            });

            public Task<byte[]> CaptureAsync(long expectedDocumentRevision, int maximumEdge = 1600) => RunAsync(async token =>
            {
                tab.RequireDocument(expectedDocumentRevision);
                // The tab owns a complete native frame. There are no shell
                // coordinates to reconcile when the user resizes the panel.
                var png = await tab._browser.CaptureAsync(bounds: null, maximumEdge, token);
                tab.RequireDocument(expectedDocumentRevision);
                return png;
            });

            private Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> action) => tab._ui.InvokeAsync(async () =>
            {
                if (!ReferenceEquals(tab._automation, this)) throw new ObjectDisposedException(nameof(Automation));
                var token = Token;
                await _operation.WaitAsync(token);
                try
                {
                    tab.RequireAlive(token);
                    var value = await action(token);
                    token.ThrowIfCancellationRequested();
                    return value;
                }
                finally { _operation.Release(); }
            });

            internal Task CancelAndDrainAsync() => _drain ??= DrainAsync();

            private async Task DrainAsync()
            {
                try { await _lifetime.CancelAsync(); }
                finally
                {
                    await _operation.WaitAsync();
                    _operation.Release();
                }
            }

            public void Dispose()
            {
                _operation.Dispose();
                _lifetime.Dispose();
            }
        }
    }

    private IUiDispatcher Ui => ui;
    private CancellationToken RevocationToken => publication.RevocationToken;
}
