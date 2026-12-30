using System.Net;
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
    internal CompanionHub Hub { get; init; } = new();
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
        _client = new HostManagementClient(owner.GetConnection, handler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        });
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

    public string Heading => _status switch
    {
        null => _reading ? "Checking this Host…" : "Host unavailable",
        _ when !RelayMatches => "Check the relay address",
        _ when HasClaim => "Allow this device to connect?",
        _ when HasInvitation => "Pair a device",
        _ when SyncingDevices => "Sync devices",
        _ when Linking => "Link this Host to Hub",
        _ when Unlinking => "Disconnect Hub access?",
        _ when ShowRecovery => "Key replacement",
        { Identity: null } => "Remote access is off",
        { RelayReady: true } => "Ready for connections",
        _ => "Waiting for the relay",
    };

    public bool ShowSetup => _status is { Identity: null } && _recovery is null;
    public string RelayAddress => _status?.RelayOrigin ?? "";
    public bool RelayMatches => _status is not null && RelayAddress == CompanionOrigin.Current;
    public bool RelayMismatch => _status is not null && !RelayMatches;
    public bool ShowRecovery => _recovery is not null;
    public bool IsOpen => _status?.Identity is not null;
    public bool WaitingForRelay => _status is { Identity: not null, RelayReady: false } && !HasInvitation;
    public bool SupportsLoopback => _host is not null && RelayMatches
        && HostProtocolCompatibility.GetIncompatibility(_host, HostProtocolFeatures.CompanionLoopbackV1) is null;
    public string RelayWaitMessage => SupportsLoopback
        ? "You can pair a browser on this computer while the relay connects. Choose Find local Host in the browser."
        : "Local access still works while this Host connects to the relay.";
    public bool CanInvite => RelayMatches && _status is { Identity: not null, InvitationExpiresAt: null }
        && (_status.RelayReady || SupportsLoopback)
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
    public bool ShowDevices => IsOpen && Removing is null && EditingAccess is null && EditingFields is null && !HasInvitation && _hub is null && !Unlinking;
    public bool ShowRevoke => Removing is not null;
    public bool SupportsSync => _host is not null && RelayMatches && IsOpen
        && HostProtocolCompatibility.GetIncompatibility(_host, HostProtocolFeatures.CompanionSyncV1) is null;
    public bool SupportsStacks => _host is not null && RelayMatches && IsOpen
        && HostProtocolCompatibility.GetIncompatibility(_host, HostProtocolFeatures.CompanionStacksV1) is null;
    public bool CanLink => ShowDevices && SupportsSync && _status!.HubName is null;
    public bool Linked => ShowDevices && SupportsSync && _status!.HubName is not null;
    public bool CanSyncDevices => ShowDevices && SupportsSync && Devices.Any(row => !row.Device.Synced);
    public bool SyncingDevices => _hub?.Purpose == "pairings";
    public bool Linking => _hub?.Purpose == "host";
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
        public string Paired => (Device.Synced ? "Hub · " : "Guest · ") + $"{Device.PairedAt.ToLocalTime():g}" +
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
            _ = CompanionOrigin.Current;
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
    internal Task ReviewHubAsync() => RequestHubAsync(savePairings: false);

    [RelayCommand]
    internal Task SyncDevicesAsync() => RequestHubAsync(savePairings: true);

    private async Task RequestHubAsync(bool savePairings)
    {
        if (_disposed || Busy || !(savePairings ? CanSyncDevices : CanLink || Linked)) return;
        Confirmed = false;
        Notice = "";
        if (!savePairings && Linked)
        {
            _unlinking = true;
            Changed();
            return;
        }
        if (Authenticate is null) return;
        var expected = _status!;
        var current = _hub = new(savePairings ? "pairings" : "host", _clock);
        var submitting = false;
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
            if (savePairings)
            {
                // Re-read after the browser round trip. A replacement Host or
                // another owner's edit invalidates consent to this exact list.
                _generation++;
                submitting = Busy = true;
                var latest = await _client.GetCompanionStatusAsync(_host!, stop.Token);
                stop.Token.ThrowIfCancellationRequested();
                _owner.EnsureCurrent();
                if (_disposed || current != _hub) return;
                if (latest.OwnerRevision != expected.OwnerRevision || latest.Identity != expected.Identity
                    || latest.RelayOrigin != expected.RelayOrigin || latest.InvitationExpiresAt != expected.InvitationExpiresAt
                    || !latest.Devices.SequenceEqual(expected.Devices))
                {
                    ClearHub();
                    Present(latest);
                    Notice = "Paired devices changed. Review the list before syncing again.";
                    return;
                }
                var labels = expected.Devices.Where(d => !d.Synced).Select(d => new PairingLabel(d.Name, d.Fingerprint)).ToArray();
                await CompanionAccount.SavePairingsAsync(Hub, result, current, labels, stop.Token);
                if (_disposed || current != _hub) return;
                ClearHub();
                Notice = "Device list saved in Hub. Guest access is unchanged.";
                Changed();
                return;
            }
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
            ClearHub();
            Notice = savePairings ? "Couldn’t confirm the sync. Check saved pairings in Hub before trying again."
                : "Couldn’t finish signing in. Check your browser and try again.";
            Changed();
        }
        finally
        {
            if (_signIn == stop) _signIn = null;
            if (submitting) Busy = false;
        }
    }

    internal async Task OpenHubAsync(Func<Uri, Task<bool>> launch)
    {
        if (_disposed || Busy) return;
        UpdateExpiry();
        if (!(CanLink || Linked || Unlinking)) return;
        try
        {
            _owner.EnsureCurrent();
            if (await launch(HubChallenge.Management)) return;
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { }
        if (!_disposed && (CanLink || Linked || Unlinking)) Notice = "Couldn’t open Hub. Check your default browser.";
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
        };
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
                LinkHub => "Host linked. Choose Connect linked Hosts on your other devices.",
                UnlinkHub => "Hub access stopped here. Remove this Host from your Hub account as well.",
                _ => "",
            };
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (!_disposed) Invalidate(error switch
            {
                _ when action == LinkHub => "Couldn’t confirm the link. Refresh and check Hosts and devices in Hub before trying again.",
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
        Close => IsOpen && _hub is null && !Unlinking,
        LinkHub => SupportsSync && LinkReady && Confirmed && _status!.HubName is null && !HasInvitation,
        UnlinkHub => SupportsSync && Unlinking && Confirmed && _status!.HubName is not null && !HasInvitation,
        Invite => CanInvite,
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
            if (SyncingDevices) ClearHub();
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
            Notice = "Hub sign-in expired. Start a new request to continue.";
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
        OnPropertyChanged(nameof(CanSyncDevices));
        OnPropertyChanged(nameof(SyncingDevices));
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
