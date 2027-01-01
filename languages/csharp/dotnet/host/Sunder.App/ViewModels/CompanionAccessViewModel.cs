using System.Net;
using System.Net.NetworkInformation;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QRCoder;
using Sunder.App.Services;
using Sunder.Companions;
using Sunder.Host.Client;
using Sunder.Host.Contracts;
using static Sunder.Host.Contracts.HostCompanionActions;

namespace Sunder.App.ViewModels;

// One modal owns one loopback selection, credential and Supervisor instance.
// A refresh can discover a new claim without a change to the owner revision.
internal sealed partial class CompanionAccessViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly RuntimeConnectionState.LocalHostOperation _owner;
    private readonly HostManagementClient _client;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _lifetime = new();
    private HostHandshakeResponse? _host;
    private HostCompanionStatus? _status;
    private HostCompanionRecovery? _recovery;
    private HubChallenge? _hub;
    private HubReturn? _returned;
    private CancellationTokenSource? _signIn;
    internal Func<HubChallenge, CancellationToken, Task<HubReturn>>? Authenticate { get; set; }
    private bool _unlinking;
    private string? _link;
    private Guid? _invitationRevision;
    private long _generation;
    private bool _reading;
    private bool _disposed;

    internal CompanionAccessViewModel(RuntimeConnectionState.LocalHostOperation owner,
        HttpMessageHandler? handler = null, TimeProvider? clock = null)
    {
        _owner = owner;
        _clock = clock ?? TimeProvider.System;
        _client = owner.CreateOwnerClient(handler);
    }

    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _confirmed;
    [ObservableProperty] private bool _managePackages;
    [ObservableProperty] private bool _manageStacks;
    [ObservableProperty] private bool _editingStacks;
    [ObservableProperty] private string _notice = "";
    [ObservableProperty] private string _countdown = "";
    [ObservableProperty] private Bitmap? _code;
    [ObservableProperty] private IReadOnlyList<DeviceRow> _devices = [];
    [ObservableProperty] private DeviceRow? _removing;
    [ObservableProperty] private DeviceRow? _editingAccess;
    [ObservableProperty] private string _hubName = "";
    [ObservableProperty] private string _addresses = "";

    public string Heading => _status switch
    {
        null => _reading ? "Checking this Host…" : "Host unavailable",
        _ when !RelayMatches => "Check the relay address",
        _ when HasClaim => "Allow this device to connect?",
        _ when HasInvitation => "Pair a device",
        _ when Linking => "Link this Host to Hub",
        _ when Unlinking => "Disconnect Hub access?",
        _ when ShowRecovery => "Key replacement",
        { Identity: null } => "Remote access is off",
        { Direct: not null } => "Direct access is on",
        { RelayReady: true } => "Ready for connections",
        { HubName: null } when SupportsDirect => "Choose how to connect",
        _ => "Waiting for the relay",
    };

    public bool ShowSetup => _status is { Identity: null } && _recovery is null;
    public string RelayAddress => _status?.RelayOrigin ?? "";
    public bool RelayMatches => _status?.RelayOrigin is { } origin && origin == CompanionOrigin.ForStatus;
    public bool RelayMismatch => _status is not null && !RelayMatches;
    public bool ShowRecovery => _recovery is not null;
    public bool IsOpen => _status?.Identity is not null;
    public bool WaitingForRelay => _status is { Identity: not null, RelayReady: false } && !HasInvitation
        && (!SupportsDirect || _status.HubName is not null);
    public bool SupportsDirect => _host is not null &&
        HostProtocolCompatibility.GetIncompatibility(_host, HostProtocolFeatures.CompanionDirectV1) is null;
    public bool CanEnableDirect => SupportsDirect && ShowDevices && _status!.Direct is null;
    public string DirectAddresses => _status?.Direct ?? "";
    internal bool InstalledShell => _host is not null &&
        HostProtocolCompatibility.GetIncompatibility(_host, HostProtocolFeatures.DesktopWorkspaceV1) is null;
    internal bool WorkspaceOpen { get; init; }
    public bool CanOpenBrowser => !WorkspaceOpen && !DesktopBrowser.IsOpen && _host is not null && (ShowSetup || ShowDevices)
        && (InstalledShell || RelayMatches &&
            HostProtocolCompatibility.GetIncompatibility(_host, HostProtocolFeatures.BrowserWorkspaceV1) is null);
    public bool SupportsLoopback => _host is not null && RelayMatches
        && HostProtocolCompatibility.GetIncompatibility(_host, HostProtocolFeatures.CompanionLoopbackV1) is null;
    public string RelayWaitMessage => SupportsDirect ? "Waiting for Sunder Tunnel. Direct access is independent."
        : SupportsLoopback
        ? "Update this Host to open the local workspace in Browser without pairing."
        : "Local access still works while this Host connects to the relay.";
    public bool CanInvite => RelayMatches && _status is { Identity: not null, InvitationExpiresAt: null }
        && (SupportsDirect ? _status.Direct is not null : _status.RelayReady || SupportsLoopback)
        && Devices.Count < 32 && ShowDevices;
    public bool HasInvitation => _status?.InvitationExpiresAt > _clock.GetUtcNow();
    public bool HasClaim => RelayMatches && HasInvitation && _status?.Pending is not null;
    public HostCompanionClaim? PendingClaim => HasClaim ? _status?.Pending : null;
    public bool HasCode => HasInvitation && Code is not null && !HasClaim;
    public bool InvitationElsewhere => HasInvitation && !HasCode && !HasClaim;
    public string HostKey => Fingerprint(_status?.Identity?.Fingerprint);
    public string DeviceKey => Fingerprint(_status?.Pending?.DeviceFingerprint);
    public string DeviceName => _status?.Pending?.DeviceName ?? "";
    public string DevicesLabel => Devices.Count switch
    {
        0 => "No paired devices",
        32 => "Device limit reached. Revoke a device to pair another.",
        _ => $"Paired devices ({Devices.Count})",
    };
    public bool ShowDevices => IsOpen && Removing is null && EditingAccess is null && EditingFields is null && !HasInvitation && !Linking && !Unlinking;
    public bool ShowRevoke => Removing is not null;
    public bool SupportsSync => _host is not null && RelayMatches && IsOpen
        && HostProtocolCompatibility.GetIncompatibility(_host, HostProtocolFeatures.CompanionSyncV1) is null;
    public bool SupportsStacks => _host is not null && RelayMatches && IsOpen
        && HostProtocolCompatibility.GetIncompatibility(_host, HostProtocolFeatures.CompanionStacksV1) is null;
    public bool CanLink => ShowDevices && SupportsSync && _status!.HubName is null;
    public bool Linked => ShowDevices && SupportsSync && _status!.HubName is not null;
    public bool Linking => _hub is not null;
    public bool Unlinking => _unlinking;
    public bool LinkReady => Linking && _returned is not null;
    public string LinkAccount => _returned?.Account is { } id ? $"Hub account · {id}" : "";
    public string HubSummary => _status?.HubName is { } name ? $"{name} · Account {_status.HubAccount}" : "";

    public sealed record DeviceRow(HostCompanionDevice Device)
    {
        public string Name => Device.Name;
        public string Key => Fingerprint(Device.Fingerprint);
        public string PermissionTitle => Device.ManagePackages ? "Turn off package management?" : "Allow package management?";
        public string PermissionAction => Device.ManagePackages ? "Turn off" : "Allow";
        public string StackTitle => Device.ManageStacks ? "Turn off Stack management?" : "Allow Stack management?";
        public string StackAction => Device.ManageStacks ? "Turn off" : "Allow";
        public string Revocation => Device.Synced
            ? "This Host will refuse this device’s saved key. To end access to all linked Hosts, also revoke the device in Hub."
            : "All sessions for this device will close. Pair it again to restore access.";
        public string Paired => (Device.Synced ? "Hub · Sunder Tunnel · " : "Direct · ") + $"{Device.PairedAt.ToLocalTime():g}" +
            (Device.ManagePackages ? " · Can manage packages" : " · Package management off") +
            (Device.ManageStacks ? " · Can manage Stacks" : "") +
            (Device.WorkerSettings is { } fields ? $" · Settings shared: {fields.Split(' ').Length}" : "");
    }

    private static string Fingerprint(string? key) => RemoteHostsViewModel.Fingerprint(key);

    [RelayCommand]
    internal async Task RefreshAsync()
    {
        if (_disposed || Busy || _reading) return;
        var generation = _generation;
        _reading = true;
        if (_status is null) OnPropertyChanged(nameof(Heading));
        try
        {
            var token = _lifetime.Token;
            _host ??= await _client.GetHandshakeAsync(token);
            token.ThrowIfCancellationRequested();
            _owner.EnsureCurrent();
            if (HostProtocolCompatibility.GetIncompatibility(_host, HostProtocolFeatures.CompanionManagementV1) is not null)
            {
                Invalidate("Update the local Host to manage remote access.");
                return;
            }
            var status = await _client.GetCompanionStatusAsync(_host, token);
            if (_disposed || generation != _generation) return;
            _owner.EnsureCurrent();
            if (_status is null || _status.OwnerRevision != status.OwnerRevision) Notice = "";
            Present(status);
        }
        catch (InvalidDataException) when (!_disposed && generation == _generation)
        {
            Invalidate("Check the companion origin and the local Host configuration, then reopen Remote access.");
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (!_disposed && generation == _generation)
                Invalidate("Unable to check this Host. Refresh or reopen Remote access from the selected Host.");
        }
        finally
        {
            _reading = false;
            OnPropertyChanged(nameof(Heading));
        }
    }

    internal Task TickAsync()
    {
        if (_disposed) return Task.CompletedTask;
        UpdateExpiry();
        return _status is not null ? RefreshAsync() : Task.CompletedTask;
    }

    [RelayCommand]
    internal async Task ReviewHubAsync()
    {
        if (_disposed || Busy || !(CanLink || Linked)) return;
        Confirmed = false;
        Notice = "";
        if (Linked)
        {
            _unlinking = true;
            Changed();
            return;
        }
        if (Authenticate is null) return;
        var current = _hub = new("host", _clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _signIn = stop;
        stop.CancelAfter(HubChallenge.Lifetime);
        Changed();
        try
        {
            _owner.EnsureCurrent();
            var result = await Authenticate(current, stop.Token);
            if (_disposed || current != _hub) return;
            stop.Token.ThrowIfCancellationRequested();
            _owner.EnsureCurrent();
            if (current.Expired || !CompanionHost.IsHex(result.Account, 12) || !CompanionHost.IsHex(result.Approval, 64))
                throw CompanionHub.Invalid();
            _returned = result;
            HubName = $"Host {_status!.HostId.ToString("N")[..6]}";
            Confirmed = false;
            Changed();
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (_disposed || current != _hub) return;
            Back();
            Notice = "Couldn’t finish signing in. Check your browser and try again.";
        }
        finally { if (_signIn == stop) _signIn = null; }
    }

    internal async Task OpenHubAsync(Func<Uri, Task<bool>> launch)
    {
        if (_disposed || Busy) return;
        UpdateExpiry();
        if (!(Linked || Unlinking)) return;
        try
        {
            _owner.EnsureCurrent();
            if (await launch(HubChallenge.Management)) return;
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { }
        if (!_disposed && (Linked || Unlinking)) Notice = "Couldn’t open Hub. Check your default browser.";
    }

    [RelayCommand]
    internal void FindAddresses()
    {
        if (_disposed || Busy || !CanEnableDirect) return;
        try
        {
            var ips = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address).Where(CompanionDirect.Private)
                .Select(ip => ip.ToString()).Distinct(StringComparer.Ordinal).OrderBy(ip => ip.Contains(':')).Take(4);
            Addresses = string.Join(',', ips);
            Notice = Addresses.Length == 0 ? "No private network found. Connect to your LAN or VPN first."
                : "Keep only the addresses you want to use. Nothing is listening yet.";
        }
        catch (NetworkInformationException) { Notice = "Enter the private addresses of this computer."; }
    }

    internal async Task<bool> OpenBrowserAsync(Func<Uri, Task<bool>> launch, CancellationToken token = default,
        Func<string?>? findBrowser = null,
        Func<string, string, Func<CancellationToken, Task>, CancellationToken, Task>? openDesktop = null)
    {
        if (_disposed || Busy || token.IsCancellationRequested || _status is null || _host is null || !CanOpenBrowser) return false;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, token);
        Busy = true;
        _generation++;
        var host = _host;
        var desktop = InstalledShell;
        try
        {
            if (desktop)
            {
                if ((findBrowser ?? DesktopBrowser.Find)() is not { } browser)
                {
                    Notice = "Install Microsoft Edge, Google Chrome or Chromium to open the local workspace.";
                    return false;
                }
                await DesktopBrowser.LaunchAsync(browser, _owner, _client, host, _status, request.Token, openDesktop);
                Notice = "";
                return true;
            }
            _owner.EnsureCurrent();
            var reply = await _client.SubmitCompanionCommandAsync(host,
                new(_status.HostId, _status.OwnerRevision, LaunchBrowser), request.Token);
            _owner.EnsureCurrent();
            request.Token.ThrowIfCancellationRequested();
            if (!_disposed && await launch(new Uri(reply.BrowserLink!))) return true;
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { }
        finally { Busy = false; }
        Notice = desktop ? "The browser didn’t connect to this device. Refresh and open the local workspace again."
            : "Couldn’t open the local workspace. Refresh and check your default browser.";
        return false;
    }

    private void ClearHub()
    {
        _hub?.Dispose();
        _hub = null;
        _returned = null;
        _signIn?.Cancel();
        _signIn = null;
        _unlinking = false;
        HubName = "";
    }

    [RelayCommand]
    internal Task ApproveDeviceAsync(HostCompanionClaim? claim)
        => SubmitAsync(Approve, claim);

    [RelayCommand]
    internal Task ApplyAsync(string action) => SubmitAsync(action, null);

    private async Task SubmitAsync(string action, HostCompanionClaim? claim)
    {
        if (_disposed || Busy || _host is null || _status is not { } status) return;
        UpdateExpiry();
        if (action == Approve ? claim is null || claim != PendingClaim : !Allowed(action)) return;
        var command = new HostCompanionCommand(status.HostId, status.OwnerRevision, action,
            claim,
            action switch
            {
                Revoke => Removing?.Device.DeviceId,
                SetPackageManagement or SetStackManagement => EditingAccess!.Device.DeviceId,
                SetWorkerSettings => EditingFields!.Device.DeviceId,
                _ => null,
            },
            action == Recover ? _recovery?.ChallengeId : null,
            ManagePackages: action == SetPackageManagement ? !EditingAccess!.Device.ManagePackages : action == Approve && ManagePackages)
        {
            ManageStacks = action == SetStackManagement ? !EditingAccess!.Device.ManageStacks : action == Approve && SupportsStacks && ManageStacks,
            WorkerSettings = action == SetWorkerSettings ? SelectedFields : null,
            Direct = action == EnableDirect ? string.Join(',', Addresses.Split(',', StringSplitOptions.TrimEntries)) : null,
        };
        if (action == EnableDirect && !CompanionDirect.Valid(command.Direct))
        {
            Notice = "Enter up to four private LAN or VPN IP addresses, separated by commas.";
            return;
        }
        if (action == LinkHub && !CompanionHost.ValidName(HubName.Trim()))
        {
            Notice = "Enter a Host name using letters, numbers, spaces or simple punctuation.";
            return;
        }
        // An older status read can still be in transit. Never let it replace
        // this decision, even when the command's final reply is lost.
        _generation++;
        Busy = true;
        Notice = "";
        Confirmed = false;
        try
        {
            _owner.EnsureCurrent();
            if (action == LinkHub)
            {
                command = command with
                {
                    HubLink = new(HubName.Trim(), RelayAddress, _returned!.Approval, _hub!.Consume(), _returned.Account!),
                };
                _returned = null;
            }
            var reply = await _client.SubmitCompanionCommandAsync(_host, command, _lifetime.Token);
            if (_disposed) return;
            _owner.EnsureCurrent();
            Present(reply.Status, reply);
            Notice = action switch
            {
                Approve => "Device paired.",
                Cancel => "Invitation cancelled.",
                Revoke => "Access revoked on this Host.",
                SetPackageManagement => "Package permissions changed. Reconnect on that device.",
                SetStackManagement => "Stack permissions changed. Reconnect on that device.",
                SetWorkerSettings => "Settings permissions changed. Reconnect on that device.",
                Recover => "Host keys replaced. Remote access is off and all devices must pair again.",
                EnableDirect => "Direct access is on. Pair a device on your LAN or VPN.",
                LinkHub => "Host linked. Choose Sync devices on your other devices.",
                UnlinkHub => "Hub access stopped here. Remove this Host from your Hub account as well.",
                _ => "",
            };
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (!_disposed) Invalidate(error switch
            {
                _ when action == LinkHub => "Couldn’t confirm the link. Refresh and check Hosts and devices in Hub before trying again.",
                _ when action == EnableDirect => "Check that these addresses belong to this computer and port 5276 is available, then refresh.",
                HttpRequestException { StatusCode: HttpStatusCode.Conflict } =>
                    "The Host changed or is busy. Refresh before making another change.",
                HttpRequestException { StatusCode: HttpStatusCode.ServiceUnavailable } =>
                    "Check the local key store, Host identity and relay address, then refresh. Use Set up only for a new Host.",
                _ => "Could not confirm the result. Refresh to check the Host before trying again.",
            });
        }
        finally { Busy = false; }
    }

    private bool Allowed(string action) => action switch
    {
        Provision or Open => ShowSetup && RelayMatches && Confirmed,
        PrepareRecovery => ShowSetup && RelayMatches,
        Recover => ShowRecovery && RelayMatches && Confirmed,
        Close => IsOpen && !Linking && !Unlinking,
        LinkHub => SupportsSync && LinkReady && Confirmed && _status!.HubName is null && !HasInvitation,
        UnlinkHub => SupportsSync && Unlinking && Confirmed && _status!.HubName is not null && !HasInvitation,
        Invite => CanInvite,
        EnableDirect => CanEnableDirect && RelayMatches,
        Cancel => HasInvitation,
        SetPackageManagement => !EditingStacks && SupportsSync && EditingAccess is { } edit && _status!.Devices.Contains(edit.Device),
        SetStackManagement => EditingStacks && SupportsStacks && EditingAccess is { } stack && _status!.Devices.Contains(stack.Device),
        SetWorkerSettings => CanSaveFields && EditingFields is { } fields && _status!.Devices.Contains(fields.Device),
        Revoke => Removing is { } row && _status!.Devices.Contains(row.Device),
        _ => false,
    };

    [RelayCommand]
    internal void ReviewAccess(DeviceRow row) => ReviewManagement(row, stacks: false);

    [RelayCommand]
    internal void ReviewStackAccess(DeviceRow row) => ReviewManagement(row, stacks: true);

    private void ReviewManagement(DeviceRow row, bool stacks)
    {
        if (_disposed || Busy || !(stacks ? SupportsStacks : SupportsSync) || !ShowDevices || !Devices.Contains(row)) return;
        EditingStacks = stacks;
        EditingAccess = row;
        Notice = "";
        Changed();
    }

    [RelayCommand]
    internal void ReviewRemoval(DeviceRow row)
    {
        if (_disposed || Busy || !ShowDevices || !Devices.Contains(row)) return;
        Removing = row;
        Notice = "";
        Changed();
    }

    [RelayCommand]
    internal void Back()
    {
        if (Busy) return;
        Removing = null;
        EditingAccess = null;
        CloseFieldReview();
        Confirmed = false;
        ClearHub();
        _recovery = null;
        Changed();
    }

    internal async Task CopyAsync(Func<string, Task> copy)
    {
        if (_disposed || Busy || !HasCode || _link is not { } link) return;
        try
        {
            _owner.EnsureCurrent();
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            Invalidate("The selected Host changed. Reopen Remote access.");
            return;
        }
        try
        {
            await copy(link);
            if (HasCode && _link == link) Notice = "Link copied. Clear your clipboard after use.";
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (HasCode && _link == link) Notice = "Clipboard unavailable. Scan the code instead.";
        }
    }

    private void Present(HostCompanionStatus status, HostCompanionReply? reply = null)
    {
        if (_status?.OwnerRevision != status.OwnerRevision || _status.RelayOrigin != status.RelayOrigin
            || _status.Identity != status.Identity || _status.HubAccount != status.HubAccount || _status.HubName != status.HubName)
        {
            ClearHub();
            ClearCode();
            _invitationRevision = null;
            _recovery = reply?.Recovery;
            Removing = null;
            EditingAccess = null;
            CloseFieldReview();
            Confirmed = false;
            ManageStacks = ManagePackages = false;
        }
        if (_status?.Pending != status.Pending || _status?.InvitationExpiresAt != status.InvitationExpiresAt)
        {
            ClearHub();
            Confirmed = false;
            ManageStacks = ManagePackages = false;
            Notice = "";
        }
        _status = status;
        if (status.Pending is not null || !HasInvitation) ClearCode();
        if (reply?.InvitationLink is { } link && HasInvitation && status.Pending is null)
        {
            _link = link;
            _invitationRevision = status.OwnerRevision;
            using var data = QRCodeGenerator.GenerateQrCode(link, QRCodeGenerator.ECCLevel.M);
            using var renderer = new PngByteQRCode(data);
            using var stream = new MemoryStream(renderer.GetGraphic(3, drawQuietZones: true));
            Code = new Bitmap(stream);
        }
        if (!Devices.Select(d => d.Device).SequenceEqual(status.Devices))
        {
            Devices = status.Devices.Select(d => new DeviceRow(d)).ToArray();
            if (EditingAccess is { } edit && !Devices.Contains(edit)) EditingAccess = null;
            if (EditingFields is { } fields && !Devices.Contains(fields)) CloseFieldReview();
            if (Removing is { } removal && !Devices.Contains(removal)) Removing = null;
        }
        UpdateExpiry();
        Changed();
    }

    private void UpdateExpiry()
    {
        if (!Busy && _hub?.Expired == true)
        {
            Back();
            Notice = "Hub sign-in expired. Start a new link to continue.";
        }
        var expiry = _recovery?.ExpiresAt ?? _status?.InvitationExpiresAt;
        if (expiry is null) { Countdown = ""; return; }
        var remaining = expiry.Value - _clock.GetUtcNow();
        if (remaining > TimeSpan.Zero)
        {
            Countdown = $"Expires in {Math.Ceiling(remaining.TotalSeconds):0}s";
            return;
        }
        Countdown = "";
        Notice = "";
        Confirmed = false;
        _recovery = null;
        ClearCode();
        Changed();
    }

    private void Invalidate(string message)
    {
        _generation++;
        Notice = message;
        _status = null;
        _invitationRevision = null;
        _recovery = null;
        Removing = null;
        EditingAccess = null;
        CloseFieldReview();
        Confirmed = false;
        Devices = [];
        Countdown = "";
        ClearHub();
        ClearCode();
        Changed();
    }

    private void ClearCode()
    {
        _link = null;
        var prior = Code;
        Code = null;
        prior?.Dispose();
    }

    private void Changed()
    {
        OnPropertyChanged(nameof(Heading));
        OnPropertyChanged(nameof(CanOpenBrowser));
        OnPropertyChanged(nameof(CanEnableDirect));
        OnPropertyChanged(nameof(DirectAddresses));
        OnPropertyChanged(nameof(ShowSetup));
        OnPropertyChanged(nameof(RelayAddress));
        OnPropertyChanged(nameof(RelayMatches));
        OnPropertyChanged(nameof(RelayMismatch));
        OnPropertyChanged(nameof(ShowRecovery));
        OnPropertyChanged(nameof(IsOpen));
        OnPropertyChanged(nameof(WaitingForRelay));
        OnPropertyChanged(nameof(RelayWaitMessage));
        OnPropertyChanged(nameof(CanInvite));
        OnPropertyChanged(nameof(HasInvitation));
        OnPropertyChanged(nameof(HasCode));
        OnPropertyChanged(nameof(HasClaim));
        OnPropertyChanged(nameof(PendingClaim));
        OnPropertyChanged(nameof(InvitationElsewhere));
        OnPropertyChanged(nameof(HostKey));
        OnPropertyChanged(nameof(DeviceKey));
        OnPropertyChanged(nameof(DeviceName));
        OnPropertyChanged(nameof(DevicesLabel));
        OnPropertyChanged(nameof(ShowDevices));
        OnPropertyChanged(nameof(ShowRevoke));
        OnPropertyChanged(nameof(SupportsSync));
        OnPropertyChanged(nameof(SupportsStacks));
        OnPropertyChanged(nameof(SupportsFields));
        OnPropertyChanged(nameof(CanLink));
        OnPropertyChanged(nameof(Linked));
        OnPropertyChanged(nameof(Linking));
        OnPropertyChanged(nameof(Unlinking));
        OnPropertyChanged(nameof(LinkReady));
        OnPropertyChanged(nameof(LinkAccount));
        OnPropertyChanged(nameof(HubSummary));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        var cancel = !Busy && HasInvitation && _invitationRevision == _status?.OwnerRevision;
        var revision = _invitationRevision;
        Invalidate("");
        try
        {
            await _lifetime.CancelAsync();
            // Only withdraw the invitation issued by this window. A changed
            // revision or a replaced Host makes this best-effort command fail.
            if (cancel && revision is { } current && _host is { } host)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _client.SubmitCompanionCommandAsync(host, new(host.HostId, current, Cancel), deadline.Token);
            }
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { }
        finally
        {
            _client.Dispose();
            _lifetime.Dispose();
        }
    }
}
