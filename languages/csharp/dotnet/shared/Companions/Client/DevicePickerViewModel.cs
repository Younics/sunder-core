using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.App.Services;
using Sunder.Companions;

namespace Sunder.App.ViewModels;

// The local workspace has no enrollment to forget. Saved Hosts can carry
// independent direct and Hub credentials for the same computer.
internal sealed partial class DevicePickerViewModel(
    ICompanionConnections companions, RememberedHost? current, string? localName,
    Func<DevicePickerViewModel, string, RememberedHost?, Task> choose, bool thisComputer = false) : ObservableObject
{
    public sealed partial class Device(string name, RememberedHost? host, bool selected, string status, bool here) : ObservableObject
    {
        internal RememberedHost? Host => host;
        public string Name => name;
        public bool Selected => selected;
        public bool Local => Host is null || Host.Workspace;
        public string Key => RemoteHostsViewModel.Fingerprint(Host?.Profile.Host.Fingerprint);
        public string DeviceKey => RemoteHostsViewModel.Fingerprint(Host?.DeviceFingerprint);
        [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowBadge))] private bool _thisDevice = here;
        public bool ShowBadge => ThisDevice && Name != "This device";
        public string Access => Host is null || Host.Workspace ? "Local workspace"
            : Host.Profile.LinkId.HasValue ? "Synced · Sunder Tunnel" : Host.Profile.Direct is not null ? "Direct · LAN or VPN" : "Legacy pairing";
        [ObservableProperty, NotifyPropertyChangedFor(nameof(Offline), nameof(Ready))] private string _availability = status;
        public bool Offline => Availability == "Offline";
        public bool Ready => Availability is "Connected" or "Available";
    }

    [ObservableProperty] private IReadOnlyList<Device> _rows = [];
    [ObservableProperty] private string _notice = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title), nameof(Listing), nameof(Adding),
        nameof(Scanning), nameof(Details), nameof(LocalDetails), nameof(CanRefresh), nameof(Confirming), nameof(Hub))]
    private string _page = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title), nameof(LocalDetails), nameof(Details),
        nameof(CanLabel), nameof(CanSwitch), nameof(CanForget), nameof(CanStartRuntime))] private Device? _detail;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanOpenBrowser))] private bool _remoteAccess;
    internal bool WorkspaceOpen { get; init; }
    private string? _interruption;
    private bool _canStart;
    public bool CanStartRuntime => InstalledDesktop && _canStart && Detail is { Local: true, Selected: true };
    public bool ShowDesktopActions => InstalledDesktop && _interruption is null;
    public bool CanOpenBrowser => RemoteAccess && !WorkspaceOpen;
    internal bool CanScan { get; init; }
    internal ICompanionLoopback? Loopback { get; init; }
    internal bool HasWorkspace { get; init; }
    public bool InstalledDesktop { get; init; }
    internal Func<bool>? Online { get; init; }
    internal Action<RememberedHost[]>? Loaded { get; init; }
    internal bool NativeWorkspace { get; init; }
    // The full native shell observes the Runtime continuously. The standalone
    // Devices window reads its status on open and on each explicit refresh.
    internal Func<Task<string>>? ReadLocalStatus { get; init; }
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    public bool Compact { get; init; }
    public bool HubAvailable { get; init; }
    [ObservableProperty] private bool _canAdd;
    [ObservableProperty] private string _hubAction = "Sync devices";
    private CancellationTokenSource? _stop;
    private Task _checking = Task.CompletedTask;
    private Task _localCheck = Task.CompletedTask;
    private bool _stopped;
    private bool _active = true;
    private bool _refreshOnBack;
    private bool _marked = thisComputer;
    private string _localStatus = "Connected";
    public bool HasSession => current is not null;
    public bool Listing => Page == "";
    public bool Adding => Page == "add";
    public bool Scanning => Page == "qr";
    public bool Hub => Page == "hub";
    public bool Confirming => Page == "confirm";
    public bool LocalDetails => NativeWorkspace && Detail is { Local: true, Selected: true };
    public bool Details => Detail is not null && !LocalDetails;
    public bool CanRefresh => Listing || LocalDetails;
    public bool CanSwitch => Detail is { Selected: false };
    public bool CanForget => !NativeWorkspace && Detail?.Host is { Workspace: false };
    public bool CanLabel => !InstalledDesktop && localName is null && Loopback is null && Detail?.Selected == true;
    public string Title => Detail?.Name ?? Page switch
    {
        "add" => "Add device", "qr" => "Scan QR code", "confirm" => "Disconnect?", "hub" => "Sunder Hub", _ => "Devices",
    };

    internal void SetLocalStatus(string status)
    {
        _localStatus = status;
        if (Rows.FirstOrDefault(d => d.Local && d.Selected) is { } local) local.Availability = status;
    }

    internal void SetInterruption(string? status, bool canStart)
    {
        _interruption = status;
        _canStart = canStart;
        if (Rows.FirstOrDefault(d => d.Selected) is { } selected) selected.Availability = status ?? "Connected";
        OnPropertyChanged(nameof(CanStartRuntime));
        OnPropertyChanged(nameof(ShowDesktopActions));
    }

    internal Task StartAsync(Task prior, bool active = true)
    {
        if (_stopped) return Task.CompletedTask;
        _checking = prior;
        return SetActive(active);
    }

    internal Task SetActive(bool active)
    {
        _active = active;
        if (active && Listing) return RefreshAsync();
        _stop?.Cancel();
        _refreshOnBack = true;
        foreach (var row in Rows.Where(d => !d.Selected && !d.Local)) row.Availability = "Not checked";
        return _checking;
    }

    partial void OnPageChanged(string value)
    {
        if (value is "add" or "hub" && _stop is not null)
        {
            _stop.Cancel();
            _refreshOnBack = true;
        }
    }

    internal Task Stop()
    {
        _stopped = true;
        _stop?.Cancel();
        return _localCheck.IsCompletedSuccessfully ? _checking : Task.WhenAll(_checking, _localCheck);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RefreshAsync()
    {
        if (_stopped || !_active) return _checking;
        if (ReadLocalStatus is not null && _localCheck.IsCompleted)
            _localCheck = RefreshLocalAsync(ReadLocalStatus);
        if (LocalDetails) return ReadLocalStatus is null ? choose(this, "refresh", null) : _localCheck;
        _refreshOnBack = false;
        _stop?.Cancel();
        var stop = _stop = new();
        _checking = LoadAsync(stop, _checking);
        return _localCheck.IsCompletedSuccessfully ? _checking : Task.WhenAll(_checking, _localCheck);
    }

    private async Task RefreshLocalAsync(Func<Task<string>> read)
    {
        SetLocalStatus("Checking…");
        string status;
        try { status = await read(); }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { status = "Host unavailable"; }
        if (!_stopped) SetLocalStatus(status);
    }

    private async Task LoadAsync(CancellationTokenSource stop, Task prior)
    {
        var token = stop.Token;
        var devices = new List<Device>();
        CanAdd = false;
        if (localName is not null)
            devices.Add(new(localName, null, NativeWorkspace, NativeWorkspace ? _localStatus : "Open local workspace", true));
        if (HasWorkspace && current?.Workspace != true)
            devices.Add(new("This device", null, false, "Open local workspace", true));
        if (current is not null) devices.Add(new(current.Name, current, true, _interruption ?? "Connected", _marked));
        Rows = devices.ToArray();
        Notice = "";
        try
        {
            await prior;
            token.ThrowIfCancellationRequested();
            var saved = await companions.ListAsync(token);
            token.ThrowIfCancellationRequested();
            Loaded?.Invoke(saved);
            CanAdd = !InstalledDesktop;
            HubAction = saved.Any(h => h.Profile.LinkId.HasValue) ? "Refresh linked Hosts" : "Sync devices";
            foreach (var host in RememberedHost.Preferred(saved).Where(h => h.Profile.DeviceId != current?.Profile.DeviceId))
                devices.Add(new(host.Name, host, false, "Checking…", Loopback?.IsLocal(host) == true));
            if (!HasWorkspace && Loopback is not null && devices.All(d => !d.ThisDevice))
                devices.Insert(0, new("Sunder Desktop", null, false, "Open local workspace", true));
            Rows = devices.ToArray();
            await CheckPresenceAsync(devices, token);
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (!token.IsCancellationRequested) Notice = "Saved devices unavailable. Check private storage and refresh.";
        }
        finally
        {
            if (_stop == stop) _stop = null;
            stop.Dispose();
        }
    }

    private async Task CheckPresenceAsync(List<Device> devices, CancellationToken token)
    {
        var pending = devices.Where(d => !d.Selected && !d.Local).ToList();
        if (pending.Count == 0) return;
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8), Clock);
        using var checks = CancellationTokenSource.CreateLinkedTokenSource(token, budget.Token);
        // All queue and row changes stay on the dispatcher. Looking at a
        // device moves its check forward without changing the displayed order.
        async Task ProbeAsync()
        {
            while (!checks.IsCancellationRequested && pending.Count != 0)
            {
                var device = Detail is { } detail && pending.Contains(detail) ? detail : pending[0];
                pending.Remove(device);
                var local = Loopback is not null && device.ThisDevice;
                var status = !local && device.Host!.Profile.Direct is null && Online?.Invoke() == false ? "Offline"
                    : await CompanionAvailability.CheckAsync(local ? Loopback! : companions, device.Host!, checks.Token);
                if (!checks.IsCancellationRequested) device.Availability = status;
            }
        }
        var probes = Task.WhenAll(ProbeAsync(), ProbeAsync(), ProbeAsync());
        try { await probes.WaitAsync(checks.Token); }
        catch (OperationCanceledException) when (checks.IsCancellationRequested) { }
        if (!token.IsCancellationRequested && budget.IsCancellationRequested)
            foreach (var device in devices.Where(d => d.Availability == "Checking…"))
                device.Availability = "Not checked";
        // A native credential prompt can outlive cancellation. A new refresh
        // or manual connection must still drain it before reopening the store.
        await probes;
    }

    [RelayCommand]
    private void Inspect(Device device)
    {
        if (_stopped || !Rows.Contains(device)) return;
        Detail = device;
        Page = "detail";
    }

    [RelayCommand]
    private Task SelectAsync(Device device)
    {
        if (_stopped || !Rows.Contains(device)) return Task.CompletedTask;
        if (device.Selected || device.Offline && Detail != device) { Inspect(device); return Task.CompletedTask; }
        var action = device.Local ? Loopback is null ? "local" : "find"
            : Loopback is not null && device.ThisDevice ? "direct" : "switch";
        return choose(this, action, device.Host);
    }

    [RelayCommand]
    private async Task ActionAsync(string action)
    {
        if (_stopped) return;
        switch (action)
        {
            case "back":
                Detail = null;
                Page = Scanning ? "add" : "";
                if (Listing && _refreshOnBack) _ = RefreshAsync();
                break;
            case "add" when Listing && CanAdd: Page = "add"; break;
            case "hub" when Listing && HubAvailable: Page = "hub"; break;
            case "qr" when Adding && CanScan: await choose(this, action, null); break;
            case "qr" when Adding: Page = "qr"; break;
            case "confirm" when HasSession: Detail = null; Page = "confirm"; break;
            case "switch" when CanSwitch: await SelectAsync(Detail!); break;
            case "label" when CanLabel:
                Detail!.ThisDevice = _marked = !_marked;
                await choose(this, action, current);
                break;
            case "forget" when CanForget:
            case "sync" when Hub && CanAdd:
            case "manage" when Hub:
            case "hub" when LocalDetails:
            case "browser" when LocalDetails && CanOpenBrowser:
            case "link" when Adding || Scanning:
            case "disconnect" when Confirming:
            case "start" when CanStartRuntime:
            case "devices" or "access" or "packages" when ShowDesktopActions && Listing && HasSession:
            case "access" when RemoteAccess:
            case "close":
                await choose(this, action, Detail?.Host);
                break;
        }
    }
}
