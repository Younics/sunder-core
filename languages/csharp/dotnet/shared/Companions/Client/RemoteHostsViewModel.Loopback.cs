using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.App.Services;
using Sunder.Companions;

namespace Sunder.App.ViewModels;

internal sealed partial class RemoteHostsViewModel
{
    private const string LocalUnavailable =
        "Couldn’t reach Sunder on this device. Check Remote access in Desktop and allow local network access in your browser.";

    // Only Browser supplies this transport. Desktop's existing local destination
    // starts the native workspace and never uses a companion enrollment.
    internal ICompanionLoopback? Loopback { get; init; }
    internal Func<string?, CancellationToken, Task<IRemoteSession?>>? Workspace { get; init; }
    internal Func<long, CancellationToken, Task<IRemoteSession?>>? StartRuntime { get; init; }
    internal Func<DesktopPanel, CancellationToken, Task>? ShowDesktopPanel { get; init; }
    private long? _stoppedAt;
    public bool CanStartRuntime => InstalledDesktop && StartRuntime is not null && Choosing && _stoppedAt.HasValue;
    public bool InstalledDesktop { get; init; }
    internal Action? RequestWorkspace { get; init; }
    public bool SupportsLocalBrowser => Loopback is not null;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title))] private bool _pairingHere;
    private bool _online = true;

    private ProfileRow SavedRow(RememberedHost host) => new(host, host.Profile.LinkId is null && Loopback?.IsLocal(host) == true);

    [RelayCommand]
    internal async Task OpenDesktopPanelAsync(string action)
    {
        if (_disposed || Busy || !InstalledDesktop || ShowDesktopPanel is null ||
            !Connected || _selection is not { Workspace: true, Connection.Host.Workspace: true } current) return;
        var panel = action switch
        {
            "devices" => DesktopPanel.Devices,
            "access" => DesktopPanel.RemoteAccess,
            "packages" => DesktopPanel.Packages,
            _ => (DesktopPanel?)null,
        };
        if (panel is null) return;
        CloseDevices();
        try { await ShowDesktopPanel(panel.Value, current.Stop.Token); }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (!_disposed && _selection == current)
                Notice = "Couldn’t open that window. Switch to Sunder Desktop and try again.";
        }
    }

    [RelayCommand]
    internal Task StartRuntimeHereAsync() => CanStartRuntime
        ? ConnectWorkspaceAsync(null, false, _stoppedAt) : Task.CompletedTask;

    internal Task OpenWorkspaceAsync(string? launch, bool requested = false)
        => ConnectWorkspaceAsync(launch, requested, null);

    private async Task ConnectWorkspaceAsync(string? launch, bool requested, long? startAt)
    {
        if (Workspace is null || _disposed || Busy || !Choosing) return;
        _stoppedAt = null;
        var attempt = Begin(true, workspace: true);
        try
        {
            await DrainDeviceChecksAsync(attempt.Stop.Token);
            if (_selection != attempt) return;
            var session = startAt is { } generation
                ? await StartRuntime!(generation, attempt.Stop.Token)
                : await Workspace(launch, attempt.Stop.Token);
            if (session is null)
            {
                if (_selection == attempt)
                {
                    await LeaveAsync(requested ? WorkspaceHelp : Notice);
                    if (requested) AskDesktop();
                }
                return;
            }
            if (_selection != attempt || !session.Host.Workspace)
            {
                await session.DisposeAsync();
                if (_selection == attempt) await LeaveAsync(WorkspaceHelp);
                return;
            }
            await OpenAsync(attempt, _ => Task.FromResult(session));
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (_selection != attempt) return;
            if (InstalledDesktop && error is RemoteRuntimeOfflineException offline) _stoppedAt = offline.StoppedAt;
            await LeaveAsync(error is RemoteRuntimeOfflineException ? Reason(error) : WorkspaceHelp);
            if (requested && error is not RemoteRuntimeOfflineException) AskDesktop();
        }
    }

    private string WorkspaceHelp => InstalledDesktop ? "Open this workspace again from Sunder Desktop."
        : "In Sunder Desktop, choose Devices → This device → Open in browser. Allow local access if your browser asks.";

    private void AskDesktop()
    {
        if (_disposed || Busy || !Choosing || !_chooserActive) return;
        try { RequestWorkspace?.Invoke(); }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { Notice = WorkspaceHelp; }
    }

    private ICompanionConnections Route(bool local)
        => local ? Loopback ?? throw new InvalidOperationException() : companions;

    private async Task RememberRouteAsync(Selection attempt, RememberedHost host)
    {
        if (host.Workspace || Loopback is null || Loopback.IsLocal(host) == attempt.Local) return;
        try { await Loopback.SetLocalAsync(host, attempt.Local); }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (_selection == attempt)
                Notice = "Connected, but couldn’t save the connection preference on this device.";
        }
    }

    [RelayCommand]
    private Task RelayAsync(ProfileRow profile)
        => profile.Local ? ConnectSavedAsync(profile, false) : Task.CompletedTask;

    [RelayCommand]
    internal async Task ThisDeviceAsync()
    {
        if (Loopback is null && Workspace is null || _disposed || Busy || _scan is not null) return;
        if (Connected && DevicesOpen) await LeaveAsync("");
        else if (Choosing) CloseDevices();
        if (Workspace is not null)
        {
            await OpenWorkspaceAsync(null, requested: true);
            return;
        }
        if (Loopback is null || !Choosing || _disposed || Busy || StorageUnavailable) return;
        if (Profiles.Count == 0)
        {
            AddDevice(true);
            return;
        }

        // A saved pairing may have been made through the relay or Hub. Match
        // its pinned key first, then perform a fresh authenticated connection.
        var attempt = Begin(true);
        var token = attempt.Stop.Token;
        try
        {
            await DrainDeviceChecksAsync(token);
            if (_selection != attempt) return;
            var saved = Profiles.Select(p => p.Host).ToArray();
            var host = await Loopback.FindLocalAsync(saved, token);
            if (_selection != attempt) return;
            if (host is null)
            {
                await LeaveAsync("");
                AddDevice(true);
                return;
            }
            if (!saved.Contains(host) || !Profiles.Any(p => p.Host == host)) throw new InvalidDataException();
            attempt.Enrollment = host.Profile.DeviceId;
            await OpenAsync(attempt, ct => Loopback.ConnectAsync(host, ct));
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (_selection == attempt) await LeaveAsync(LocalUnavailable);
        }
    }

    // An offline hint says nothing about loopback or a private LAN or VPN.
    // Synced connections still require internet access and a current Hub lease.
    internal async Task NetworkChangedAsync(bool online)
    {
        if (_disposed || _online == online) return;
        _online = online;
        if (!online && _selection is { RequiresInternet: true })
        {
            if (!Busy) await LeaveAsync("Connection closed. Reconnect when the network is available.");
            return;
        }
        if (Picker is { } picker) _checkingDevices = picker.SetActive(_chooserActive);
    }
}
