using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.App.Services;
using Sunder.Companions;

namespace Sunder.App.ViewModels;

// Desktop owns the native destination. In Browser, an enrolled local Host
// remains a paired row with normal details, availability and forget actions.
internal sealed partial class DevicePickerViewModel(
    ICompanionConnections companions, RememberedHost? current, string? localName,
    Func<DevicePickerViewModel, string, RememberedHost?, Task> choose, bool thisComputer = false) : ObservableObject
{
    public sealed partial class Device(string name, RememberedHost? host, bool selected, string status, bool here) : ObservableObject
    {
        internal RememberedHost? Host => host;
        public string Name => name;
        public bool Selected => selected;
        public bool Local => Host is null;
        public string Key => RemoteHostsViewModel.Fingerprint(Host?.Profile.Host.Fingerprint);
        public string DeviceKey => RemoteHostsViewModel.Fingerprint(Host?.DeviceFingerprint);
        [ObservableProperty] private bool _thisDevice = here;
        [ObservableProperty, NotifyPropertyChangedFor(nameof(Offline), nameof(Ready))] private string _availability = status;
        public bool Offline => Availability == "Offline";
        public bool Ready => Availability is "Connected" or "Available";
    }

    [ObservableProperty] private IReadOnlyList<Device> _rows = [];
    [ObservableProperty] private string _notice = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title), nameof(Listing), nameof(Adding),
        nameof(Scanning), nameof(Details), nameof(LocalDetails), nameof(CanRefresh), nameof(Confirming))]
    private string _page = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title), nameof(LocalDetails), nameof(Details),
        nameof(CanLabel), nameof(CanSwitch), nameof(CanForget))] private Device? _detail;
    [ObservableProperty] private bool _remoteAccess;
    internal bool CanScan { get; init; }
    internal ICompanionLoopback? Loopback { get; init; }
    internal Func<bool>? Online { get; init; }
    private CancellationTokenSource? _stop;
    private Task _checking = Task.CompletedTask;
    private bool _stopped;
    private bool _active = true;
    private bool _refreshOnBack;
    private bool _marked = thisComputer;
    private string _localStatus = "Connected";
    public bool Paired => current is not null;
    public bool Listing => Page == "";
    public bool Adding => Page == "add";
    public bool Scanning => Page == "qr";
    public bool Confirming => Page == "confirm";
    public bool LocalDetails => Detail is { Local: true, Selected: true };
    public bool Details => Detail is not null && !LocalDetails;
    public bool CanRefresh => Listing || LocalDetails;
    public bool CanSwitch => Detail is { Selected: false };
    public bool CanForget => Paired && Detail is { Local: false };
    public bool CanLabel => localName is null && Loopback is null && Detail?.Selected == true;
    public string Title => Detail?.Name ?? Page switch
    {
        "add" => "Add device", "qr" => "Scan QR code", "confirm" => "Disconnect?", _ => "Devices",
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
        if (value == "add" && _stop is not null)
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
        if (localName is not null)
            devices.Add(new(localName, null, !Paired, Paired ? "Local Host" : _localStatus, true));
        if (current is not null) devices.Add(new(current.Name, current, true, "Connected", _marked));
        Rows = devices.ToArray();
        Notice = "";
        try
        {
            await prior;
            token.ThrowIfCancellationRequested();
            var saved = await companions.ListAsync(token);
            token.ThrowIfCancellationRequested();
            foreach (var host in saved.Where(h => h.Profile.DeviceId != current?.Profile.DeviceId))
                devices.Add(new(host.Name, host, false, "Checking…", Loopback?.IsLocal(host) == true));
            if (Loopback is not null && devices.All(d => !d.ThisDevice))
                devices.Insert(0, new("Sunder Desktop", null, false, "Find on this device", true));
            Rows = devices.ToArray();
            foreach (var device in devices.Where(d => !d.Selected && !d.Local))
            {
                token.ThrowIfCancellationRequested();
                var local = Loopback is not null && device.ThisDevice;
                var status = !local && Online?.Invoke() == false ? "Offline"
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
            case "add" when Listing: Page = "add"; break;
            case "qr" when Adding && CanScan: await choose(this, action, null); break;
            case "qr" when Adding: Page = "qr"; break;
            case "confirm" when Paired: Detail = null; Page = "confirm"; break;
            case "switch" when CanSwitch: await SelectAsync(Detail!); break;
            case "label" when CanLabel:
                Detail!.ThisDevice = _marked = !_marked;
                await choose(this, action, current);
                break;
            case "forget" when CanForget:
            case "saved" when LocalDetails:
            case "hub" when LocalDetails:
            case "link" when Adding || Scanning:
            case "disconnect" when Confirming:
            case "access" when RemoteAccess:
            case "close":
                await choose(this, action, Detail?.Host);
                break;
        }
    }
}
