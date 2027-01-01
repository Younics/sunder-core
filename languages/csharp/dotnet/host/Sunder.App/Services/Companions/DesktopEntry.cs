using Avalonia.Controls;
using Sunder.App.ViewModels;
using Sunder.App.Views;
using Sunder.Companions;
using Sunder.Host.Contracts;

namespace Sunder.App.Services;

// Dispatcher-owned. Browser buttons can request only these native windows.
// The single-instance pipe retains its normal link parsing and confirmation.
internal sealed class DesktopEntry(Func<Task<DesktopEntry.ForwardLaunch?>> openNative)
{
    internal delegate Task ForwardLaunch(AppLaunchRequest request, CancellationToken token);

    private readonly TaskCompletionSource<RuntimeConnectionState.LocalHostOperation?> _ready =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<ForwardLaunch?>? _opening;
    internal Window? Active { get; private set; }
    internal ICompanionConnections? Connections { get; set; }
    private Task _checking = Task.CompletedTask;
    private bool _closed;

    internal bool OpeningNative => _opening is not null;
    internal void Ready(RuntimeConnectionState.LocalHostOperation? owner) => _ready.TrySetResult(owner);

    internal void Close()
    {
        if (_closed) return;
        _closed = true;
        Ready(null);
        Active?.Close();
    }

    private bool ActivatePanel()
    {
        if (Active is not { IsVisible: true } active) return false;
        (active.OwnedWindows.FirstOrDefault(w => w.IsVisible) ?? active).Activate();
        return true;
    }

    internal async Task ForwardAsync(AppLaunchRequest request, CancellationToken token)
    {
        if (await _ready.Task is not { } owner || _closed || token.IsCancellationRequested) return;
        if (request.Kind == AppLaunchRequestKind.None && _opening is null)
        {
            // A second invocation must not replace a window containing drafts.
            if (!ActivatePanel()) await DevicesAsync(owner, token);
            return;
        }
        if (await NativeAsync() is { } forward && !_closed && !token.IsCancellationRequested)
            await forward(request, token);
    }

    private Task<ForwardLaunch?> NativeAsync()
    {
        if (_opening is not null) return _opening;
        Active?.Close();
        return _opening = openNative();
    }

    // A non-null token transfers the request to the full native shell. Only
    // the command that actually starts that shell survives a browser close.
    internal async Task<CancellationToken?> RequestAsync(RuntimeConnectionState.LocalHostOperation owner, HostDesktopWindow panel,
        CancellationToken lifetime, CancellationToken token)
    {
        if (await _ready.Task != owner || _closed || lifetime.IsCancellationRequested || token.IsCancellationRequested)
            return null;
        owner.EnsureCurrent();
        if (ActivatePanel()) return null;
        if (_opening is not null || panel == HostDesktopWindow.Packages)
        {
            var remaining = _opening is null ? token : lifetime;
            if (await NativeAsync() is null || _closed || token.IsCancellationRequested || remaining.IsCancellationRequested)
                return null;
            return remaining;
        }
        if (panel == HostDesktopWindow.Devices) await DevicesAsync(owner, token);
        else if (panel == HostDesktopWindow.RemoteAccess) await AccessAsync(owner);
        return null;
    }

    private async Task ShowAsync(Window window)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        Active = window;
        try
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            window.ShowInTaskbar = true;
            window.Show();
            await closed.Task;
        }
        finally { if (Active == window) Active = null; }
    }

    private async Task AccessAsync(RuntimeConnectionState.LocalHostOperation owner)
    {
        owner.EnsureCurrent();
        await using var access = new CompanionAccessViewModel(owner) { WorkspaceOpen = true };
        await ShowAsync(new CompanionAccessWindow(access));
    }

    private async Task DevicesAsync(RuntimeConnectionState.LocalHostOperation owner, CancellationToken token)
    {
        owner.EnsureCurrent();
        Connections ??= new CompanionConnections(new NativeCompanionProfiles(AppLocalState.RootPath));
        var window = new DesktopDevicesWindow();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var picker = new DevicePickerViewModel(Connections, null, Environment.MachineName, ChooseAsync)
        {
            NativeWorkspace = true, RemoteAccess = true, WorkspaceOpen = true,
            ReadLocalStatus = async () =>
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                using var client = owner.CreateOwnerClient();
                var status = await client.GetStatusAsync(deadline.Token);
                owner.EnsureCurrent();
                return status.State switch
                {
                    HostRuntimeState.Ready => "Connected",
                    HostRuntimeState.CrashLoop => "Runtime repeatedly failed to start",
                    _ => $"Runtime {status.State.ToString().ToLowerInvariant()}",
                };
            },
        };
        window.DataContext = picker;
        _checking = picker.StartAsync(_checking);
        try { await ShowAsync(window); }
        finally
        {
            _checking = picker.Stop();
            await lifetime.CancelAsync();
            await _checking;
        }
        if (window.ManageRequested && !_closed && !token.IsCancellationRequested)
            await NativeAsync();

        async Task ChooseAsync(DevicePickerViewModel current, string action, RememberedHost? host)
        {
            if (_closed || Active != window || token.IsCancellationRequested || !window.IsVisible) return;
            if (action == "close") window.Close();
            else if (action == "access")
            {
                await using var access = new CompanionAccessViewModel(owner) { WorkspaceOpen = true };
                await new CompanionAccessWindow(access).ShowDialog(window);
            }
            else if (action is "switch" or "link" or "hub")
                await RemoteHostsWindow.ChangeModeAsync(window, remote: true, host, add: action == "link", signIn: action == "hub");
        }
    }
}
