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
        nameof(CanLabel), nameof(CanSwitch), nameof(CanForget))] private Device? _detail;
    [ObservableProperty] private bool _remoteAccess;
    internal bool CanScan { get; init; }
    internal ICompanionLoopback? Loopback { get; init; }
    internal bool HasWorkspace { get; init; }
    internal Func<bool>? Online { get; init; }
    internal Action<RememberedHost[]>? Loaded { get; init; }
    internal bool NativeWorkspace { get; init; }
    public bool Compact { get; init; }
    public bool HubAvailable { get; init; }
    [ObservableProperty] private bool _canAdd;
    [ObservableProperty] private string _hubAction = "Sync devices";
    private CancellationTokenSource? _stop;
    private Task _checking = Task.CompletedTask;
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
    public bool CanLabel => localName is null && Loopback is null && Detail?.Selected == true;
    public string Title => Detail?.Name ?? Page switch
    {
        "add" => "Add device", "qr" => "Scan QR code", "confirm" => "Disconnect?", "hub" => "Sunder Hub", _ => "Devices",
    };

    internal void SetLocalStatus(string status)
    {
        _localStatus = status;
        if (Rows.FirstOrDefault(d => d.Local && d.Selected) is { } local) local.Availability = status;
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
        return _checking;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RefreshAsync()
    {
        if (_stopped || !_active) return _checking;
        if (LocalDetails) return choose(this, "refresh", null);
        _refreshOnBack = false;
        _stop?.Cancel();
        var stop = _stop = new();
        return _checking = LoadAsync(stop, _checking);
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
        if (current is not null) devices.Add(new(current.Name, current, true, "Connected", _marked));
        Rows = devices.ToArray();
        Notice = "";
        try
        {
            await prior;
            token.ThrowIfCancellationRequested();
            var saved = await companions.ListAsync(token);
            token.ThrowIfCancellationRequested();
            Loaded?.Invoke(saved);
            CanAdd = true;
            HubAction = saved.Any(h => h.Profile.LinkId.HasValue) ? "Refresh linked Hosts" : "Sync devices";
            foreach (var host in RememberedHost.Preferred(saved).Where(h => h.Profile.DeviceId != current?.Profile.DeviceId))
                devices.Add(new(host.Name, host, false, "Checking…", Loopback?.IsLocal(host) == true));
            if (!HasWorkspace && Loopback is not null && devices.All(d => !d.ThisDevice))
                devices.Insert(0, new("Sunder Desktop", null, false, "Open local workspace", true));
            Rows = devices.ToArray();
            foreach (var device in devices.Where(d => !d.Selected && !d.Local))
            {
                token.ThrowIfCancellationRequested();
                var local = Loopback is not null && device.ThisDevice;
                var status = !local && device.Host!.Profile.Direct is null && Online?.Invoke() == false ? "Offline"
                    : await CompanionAvailability.CheckAsync(local ? Loopback! : companions, device.Host!, token);
                if (!token.IsCancellationRequested) device.Availability = status;
            }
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
            case "browser" when LocalDetails && RemoteAccess:
            case "link" when Adding || Scanning:
            case "disconnect" when Confirming:
            case "access" when RemoteAccess:
            case "close":
                await choose(this, action, Detail?.Host);
                break;
        }
    }
}
