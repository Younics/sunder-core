using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.App.Services;
using Sunder.Companions;

namespace Sunder.App.ViewModels;

internal sealed partial class RemoteHostsViewModel
{
    public bool HasLocalDevice => SwitchToLocal is not null ||
        SupportsLocalBrowser && Selected?.Local != true && OtherDevices.All(row => !row.Local);
    public string LocalDeviceName => SwitchToLocal is not null ? Environment.MachineName : "Sunder Desktop";
    public string ConnectionLabel => Selected?.Local == true ? "Connected · This device" : "Connected";
    internal Func<CancellationToken, Task<(CompanionInvitation? Invitation, bool Paste)>>? ScanInvitation { get; init; }
    public bool CanScan => ScanInvitation is not null;
    private CancellationTokenSource? _scan;
    [ObservableProperty] private string _profileName = "";
    [ObservableProperty] private string _nameDraft = "";
    [ObservableProperty] private string _initials = "";
    [ObservableProperty] private Bitmap? _avatar;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasLocalDevice))]
    private IReadOnlyList<ProfileRow> _otherDevices = [];
    private CancellationTokenSource? _deviceCheck;
    private Task _checkingDevices = Task.CompletedTask;
    private bool _chooserActive = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowingSheet), nameof(ShowingDevices),
        nameof(AddingDevice), nameof(ConfirmDisconnect), nameof(ShowingQrHelp), nameof(SheetTitle))]
    private string _sheet = "";
    public bool ShowingSheet => Sheet.Length != 0;
    public bool ShowingDevices => Sheet == "devices";
    public bool AddingDevice => Sheet == "add";
    public bool ShowingQrHelp => Sheet == "qr";
    public bool ConfirmDisconnect => Sheet == "disconnect";
    public string SheetTitle => Sheet switch
    {
        "add" => "Add device", "qr" => "Scan QR code", "disconnect" => "Disconnect?", _ => "Devices",
    };

    private void UpdateProfile()
    {
        var old = Avatar;
        Avatar = null;
        old?.Dispose();
        if (_preferences.Photo is { } data && RemoteImageDecoder.TryReadRasterMetadata(data, out var metadata)
            && metadata is { Width: <= 64, Height: <= 64 })
        {
            try { Avatar = (Bitmap)RemoteImageDecoder.Decode(data, metadata, new(64, 64)); }
            catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { layout?.IconFailed(); }
        }
        NameDraft = _preferences.Name;
        ProfileName = NameDraft.Length == 0 ? "Your profile" : NameDraft;
        Initials = string.Concat(ProfileName.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Take(2).Select(word => word.EnumerateRunes().First().ToString())).ToUpperInvariant();
    }

    internal async Task ChoosePhotoAsync(Func<Task<byte[]?>> pick)
    {
        if (!Connected || !OnProfile || _selection is not { } attempt) return;
        var ticket = _selectionTicket;
        try
        {
            var data = await pick();
            if (data is null || attempt != _selection || ticket != _selectionTicket) return;
            if (data.Length > 8 * 1024 * 1024 || !RemoteImageDecoder.TryReadRasterMetadata(data, out var metadata)
                || metadata.Format is not (RemoteImageFormat.Png or RemoteImageFormat.Jpeg)
                || metadata is { Width: > 8192 } or { Height: > 8192 }) throw new InvalidDataException();
            // Keep only thumbnail pixels. Never store a source filename, the
            // selected file, its EXIF data or a remote avatar URL.
            using var source = (Bitmap)RemoteImageDecoder.Decode(data, metadata, new(64, 64));
            using var thumbnail = source.CreateScaledBitmap(source.PixelSize);
            using var png = new MemoryStream();
            thumbnail.Save(png, PngBitmapEncoderOptions.Default);
            if (png.Length is 0 or > 20 * 1024) throw new InvalidDataException();
            ChangePhoto(png.ToArray());
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (attempt == _selection && ticket == _selectionTicket)
                Notice = "Choose a PNG or JPEG up to 8 MB and 8192 pixels per side.";
        }
    }

    [RelayCommand]
    private void RemovePhoto()
    {
        if (Connected && OnProfile) ChangePhoto(null);
    }

    private void ChangePhoto(byte[]? data)
    {
        var draft = NameDraft;
        Notice = "";
        SaveLayout(_preferences with { Photo = data });
        UpdateProfile();
        NameDraft = draft;
    }

    [RelayCommand]
    private void SaveProfile()
    {
        if (!Connected || !OnProfile) return;
        var name = NameDraft.Trim();
        if (name.Length > 0 && !CompanionHost.ValidName(name))
        {
            Notice = "Use letters, numbers, spaces or simple punctuation.";
            return;
        }
        Notice = "";
        SaveLayout(_preferences with { Name = name });
        UpdateProfile();
    }

    private void SaveLayout(CompanionLayout next)
    {
        _preferences = next;
        if (Selected is not { } selected) return;
        try
        {
            layout?.Write(selected.Host.Profile.DeviceId, next.Serialize());
            MenuNotice = "";
        }
        catch (Exception e) when (AppPackageUiFaultPolicy.IsRecoverable(e))
        {
            MenuNotice = Notice = "Changes apply to this session only. Check device storage.";
        }
    }

    private void ForgetLayout(Guid device)
    {
        try { layout?.Write(device, null); }
        catch (Exception e) when (AppPackageUiFaultPolicy.IsRecoverable(e)) { }
    }

    partial void OnDrawerOpenChanged(bool value)
    {
        if (value) _selection?.Link?.Stop.Cancel();
        if (!value)
        {
            EditingPins = false;
            Sheet = "";
            if (_pendingFollow) FollowPrimary();
        }
    }

    partial void OnSheetChanged(string value)
    {
        if (_selection is not null) _scan?.Cancel();
        RefreshAvailability();
    }

    private void RefreshAvailability()
    {
        _deviceCheck?.Cancel();
        OtherDevices = [];
        if (_chooserActive && ShowingDevices && _selection is { Connection: { } connection } attempt)
        {
            var stop = _deviceCheck = CancellationTokenSource.CreateLinkedTokenSource(attempt.Stop.Token);
            _checkingDevices = CheckOtherDevicesAsync(connection.Host, stop, _checkingDevices);
        }
    }

    private async Task CheckOtherDevicesAsync(RememberedHost current, CancellationTokenSource stop, Task prior)
    {
        try
        {
            await prior;
            stop.Token.ThrowIfCancellationRequested();
            var saved = await companions.ListAsync(stop.Token);
            if (stop.IsCancellationRequested) return;
            OtherDevices = saved.Where(h => h.Profile.DeviceId != current.Profile.DeviceId)
                .Select(SavedRow).ToArray();
            await CheckDevicesAsync(OtherDevices, stop.Token);
        }
        catch (Exception e) when (AppPackageUiFaultPolicy.IsRecoverable(e))
        {
            if (stop.IsCancellationRequested) return;
            Sheet = "";
            MenuNotice = "Couldn’t load saved devices. Check device storage.";
        }
        finally { EndDeviceCheck(stop); }
    }

    internal void SetChooserActive(bool active)
    {
        if (_disposed || _chooserActive == active) return;
        _chooserActive = active;
        if (Picker is { } picker) _checkingDevices = picker.SetActive(active);
        if (ShowingDevices) RefreshAvailability();
        if (!Choosing) return;
        if (active) CheckSavedHosts();
        else
        {
            _deviceCheck?.Cancel();
            foreach (var row in Profiles) row.Availability = "Not checked";
        }
    }

    internal void CheckSavedHosts()
    {
        if (_disposed || !_chooserActive || !Choosing || Busy || _scan is not null || Profiles.Count == 0) return;
        _deviceCheck?.Cancel();
        var stop = _deviceCheck = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _checkingDevices = CheckProfilesAsync(Profiles, stop, _checkingDevices);
    }

    private Task DrainDeviceChecksAsync(CancellationToken token)
    {
        _deviceCheck?.Cancel();
        return _checkingDevices.WaitAsync(TimeSpan.FromSeconds(5), token);
    }

    private async Task StopCheckingAsync()
    {
        try { await DrainDeviceChecksAsync(CancellationToken.None); }
        catch (TimeoutException) { /* A native prompt may outlive the chooser. Later checks still wait for it. */ }
    }

    // The native profile vault uses an exclusive lease. Probe one saved peer
    // at a time, only for the visible chooser, and drain before switching.
    private async Task CheckProfilesAsync(IReadOnlyList<ProfileRow> rows, CancellationTokenSource stop, Task prior)
    {
        try
        {
            await prior;
            if (!stop.IsCancellationRequested) await CheckDevicesAsync(rows, stop.Token);
        }
        finally { EndDeviceCheck(stop); }
    }

    private void EndDeviceCheck(CancellationTokenSource stop)
    {
        if (_deviceCheck == stop) _deviceCheck = null;
        stop.Dispose();
    }

    private async Task CheckDevicesAsync(IReadOnlyList<ProfileRow> rows, CancellationToken token)
    {
        foreach (var row in rows) row.Availability = "Checking…";
        foreach (var row in rows)
        {
            if (token.IsCancellationRequested) return;
            var status = !_online && !row.Local ? "Offline"
                : await CompanionAvailability.CheckAsync(Route(row.Local), row.Host, token);
            if (!token.IsCancellationRequested) row.Availability = status;
        }
    }

    [RelayCommand]
    internal void ToggleDrawer()
    {
        if (CompactConnected && !Busy) DrawerOpen = !DrawerOpen;
    }

    [RelayCommand]
    internal void Dismiss()
    {
        if (ShowingSheet) Sheet = Sheet switch { "qr" => "add", "devices" => "", _ => "devices" };
        else if (EditingPins) EditingPins = false;
        else DrawerOpen = false;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    internal Task ShowDevicesAsync()
    {
        if (!CompactConnected || Busy || _selection?.Connection is null) return Task.CompletedTask;
        if (ShowingSheet) { Sheet = ""; return Task.CompletedTask; }
        DrawerOpen = true;
        Sheet = "devices";
        return _checkingDevices;
    }

    [RelayCommand]
    internal async Task SwitchDeviceAsync(ProfileRow row)
    {
        if (!ShowingDevices || !CompactConnected || Busy || !OtherDevices.Contains(row)) return;
        await SwitchSavedAsync(row.Host, row.Local);
    }

    private async Task SwitchSavedAsync(RememberedHost expected, bool local)
    {
        // Close and drain the original peer first, then check the exact saved
        // enrollment again. Never retarget a click to a replacement by name.
        await LeaveAsync("", checkAvailability: false);
        if (!Choosing || _disposed || Busy || StorageUnavailable) return;
        var target = Profiles.FirstOrDefault(p => p.Host == expected);
        if (target is null)
        {
            Notice = "That device is no longer saved.";
            CheckSavedHosts();
        }
        else await ConnectSavedAsync(target, local);
    }

    [RelayCommand]
    internal async Task ScanAsync()
    {
        if (_disposed || Busy || StorageUnavailable || SigningIn || ScanInvitation is null || _scan is not null
            || !(Choosing || CompactConnected && AddingDevice || WideConnected && Picker?.Adding == true)) return;
        var session = _selection;
        using var stop = _scan = new CancellationTokenSource();
        if (Choosing)
        {
            _deviceCheck?.Cancel();
            foreach (var row in Profiles.Where(p => p.Availability == "Checking…")) row.Availability = "Not checked";
        }
        CompanionInvitation? invitation = null;
        try
        {
            bool paste;
            (invitation, paste) = await ScanInvitation(stop.Token);
            if (stop.IsCancellationRequested || session != _selection || Busy || SigningIn || _disposed
                || invitation is null && !paste) return;

            // Cancel and camera errors leave the current workspace open. Only a
            // valid invitation or an explicit switch to the link editor leaves it.
            // Keep the scan cancellable by suspension and cross-tab removal
            // while the previous connection drains and the chooser refreshes.
            if (session is not null) await LeaveAsync("", completingScan: stop, checkAvailability: false);
            if (stop.IsCancellationRequested || _disposed || !Choosing || Busy || StorageUnavailable) return;
            _scan = null;
            if (invitation is null) Add();
            else
            {
                ReviewInvitation(invitation);
                invitation = null;
            }
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (!stop.IsCancellationRequested && !_disposed && session == _selection)
                Notice = "Camera unavailable. Use a private pairing link instead.";
        }
        finally
        {
            invitation?.Dispose();
            // A decoded invitation, even one for an already remembered Host,
            // must never trigger a dial. Resume checks after a cancelled scan.
            if (_scan == stop)
            {
                _scan = null;
                CheckSavedHosts();
            }
        }
    }

    [RelayCommand]
    internal async Task DeviceActionAsync(string action)
    {
        if (!CompactConnected || !ShowingSheet || Busy) return;
        switch (action)
        {
            case "local" when ShowingDevices && SwitchToLocal is not null:
                DrawerOpen = false;
                await SwitchToLocal();
                break;
            case "local" when ShowingDevices && HasLocalDevice:
                await ThisDeviceAsync();
                break;
            case "qr" when AddingDevice && CanScan:
                await ScanAsync();
                break;
            case "add" or "disconnect" when ShowingDevices:
            case "qr" when AddingDevice:
                Sheet = action;
                break;
            case "link" when AddingDevice || ShowingQrHelp:
                await LeaveAsync("", checkAvailability: false);
                Add();
                break;
            case "leave" when ConfirmDisconnect:
                await BackAsync();
                break;
        }
    }
}
