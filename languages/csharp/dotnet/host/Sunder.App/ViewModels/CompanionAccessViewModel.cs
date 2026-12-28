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
    [ObservableProperty] private string _notice = "";
    [ObservableProperty] private string _countdown = "";
    [ObservableProperty] private Bitmap? _code;
    [ObservableProperty] private IReadOnlyList<DeviceRow> _devices = [];
    [ObservableProperty] private DeviceRow? _removing;

    public string Heading => _status switch
    {
        null => _reading ? "Checking this Host…" : "Host unavailable",
        _ when !RelayMatches => "Check the relay address",
        _ when HasClaim => "Verify this device",
        _ when HasInvitation => "Pair a device",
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
    public bool CanInvite => RelayMatches && _status is { Identity: not null, RelayReady: true, InvitationExpiresAt: null }
        && Devices.Count < 32 && Removing is null;
    public bool HasInvitation => _status?.InvitationExpiresAt > _clock.GetUtcNow();
    public bool HasClaim => RelayMatches && HasInvitation && _status?.Pending is not null;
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
    public bool ShowDevices => IsOpen && Removing is null && !HasInvitation;
    public bool ShowRevoke => Removing is not null;

    public sealed record DeviceRow(HostCompanionDevice Device)
    {
        public string Name => Device.Name;
        public string Key => Fingerprint(Device.Fingerprint);
        public string Paired => $"Paired {Device.PairedAt.ToLocalTime():g}" +
            (Device.ManagePackages ? " · Can manage packages" : " · Package management off");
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
    internal async Task ApplyAsync(string action)
    {
        if (_disposed || Busy || _host is null || _status is not { } status) return;
        UpdateExpiry();
        if (!Allowed(action)) return;
        var command = new HostCompanionCommand(status.HostId, status.OwnerRevision, action,
            action == Approve ? status.Pending : null, action == Revoke ? Removing?.Device.DeviceId : null,
            action == Recover ? _recovery?.ChallengeId : null, ManagePackages: action == Approve && ManagePackages);
        // An older status read can still be in transit. Never let it replace
        // this decision, even when the command's final reply is lost.
        _generation++;
        Busy = true;
        Notice = "";
        Confirmed = false;
        try
        {
            _owner.EnsureCurrent();
            var reply = await _client.SubmitCompanionCommandAsync(_host, command, _lifetime.Token);
            if (_disposed) return;
            _owner.EnsureCurrent();
            Present(reply.Status, reply);
            Notice = action switch
            {
                Approve => "Device paired.",
                Cancel => "Invitation cancelled.",
                Revoke => "Access revoked. This device must pair again to reconnect.",
                Recover => "Host keys replaced. Remote access is off and all devices must pair again.",
                _ => "",
            };
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (!_disposed) Invalidate(error switch
            {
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
        Close => IsOpen,
        Invite => CanInvite,
        Cancel => HasInvitation,
        Approve => RelayMatches && HasClaim && Confirmed,
        Revoke => Removing is { } row && _status!.Devices.Contains(row.Device),
        _ => false,
    };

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
        Confirmed = false;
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
        if (_status?.OwnerRevision != status.OwnerRevision || _status.RelayOrigin != status.RelayOrigin)
        {
            ClearCode();
            _invitationRevision = null;
            _recovery = reply?.Recovery;
            Removing = null;
            Confirmed = false;
        }
        if (_status?.Pending != status.Pending || _status?.InvitationExpiresAt != status.InvitationExpiresAt)
        {
            Confirmed = false;
            ManagePackages = false;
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
            Devices = status.Devices.Select(d => new DeviceRow(d)).ToArray();
        UpdateExpiry();
        Changed();
    }

    private void UpdateExpiry()
    {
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
        Confirmed = false;
        Devices = [];
        Countdown = "";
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
        OnPropertyChanged(nameof(CanInvite));
        OnPropertyChanged(nameof(HasInvitation));
        OnPropertyChanged(nameof(HasCode));
        OnPropertyChanged(nameof(HasClaim));
        OnPropertyChanged(nameof(InvitationElsewhere));
        OnPropertyChanged(nameof(HostKey));
        OnPropertyChanged(nameof(DeviceKey));
        OnPropertyChanged(nameof(DeviceName));
        OnPropertyChanged(nameof(DevicesLabel));
        OnPropertyChanged(nameof(ShowDevices));
        OnPropertyChanged(nameof(ShowRevoke));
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
