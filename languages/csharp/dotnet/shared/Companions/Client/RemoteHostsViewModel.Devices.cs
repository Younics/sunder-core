using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.App.Services;
using Sunder.Companions;

namespace Sunder.App.ViewModels;

internal sealed partial class RemoteHostsViewModel
{
    internal Func<CancellationToken, Task<(CompanionInvitation? Invitation, bool Paste)>>? ScanInvitation { get; init; }
    public bool CanScan => ScanInvitation is not null;
    private CancellationTokenSource? _scan;
    [ObservableProperty] private string _profileName = "";
    [ObservableProperty] private string _nameDraft = "";
    [ObservableProperty] private string _initials = "";
    [ObservableProperty] private Bitmap? _avatar;
    private Task _checkingDevices = Task.CompletedTask;
    private bool _chooserActive = true;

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
        if (Selected is { } selected && layout is not null) _ = SaveLayoutAsync(next, selected, layout);
    }

    private async Task SaveLayoutAsync(CompanionLayout next, ProfileRow selected, ICompanionLayout storage)
    {
        try
        {
            storage.Write(selected.Host.Profile.DeviceId, next.Serialize());
            MenuNotice = "";
            await storage.FlushAsync();
        }
        catch (Exception e) when (AppPackageUiFaultPolicy.IsRecoverable(e))
        {
            if (!_disposed && Selected == selected)
                MenuNotice = Notice = InstalledDesktop
                    ? "Couldn’t confirm the save. Further changes apply to this session only. Reopen from Sunder Desktop to try again."
                    : "Changes apply to this session only. Check device storage.";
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
            if (DevicesOpen) ClosePopup();
            if (_pendingFollow) FollowPrimary();
        }
    }

    internal void SetChooserActive(bool active)
    {
        if (_disposed || _chooserActive == active) return;
        _chooserActive = active;
        if (Picker is { } picker) _checkingDevices = picker.SetActive(active);
    }

    private Task DrainDeviceChecksAsync(CancellationToken token)
    {
        if (Picker is { } picker) _checkingDevices = picker.Stop();
        return _checkingDevices.WaitAsync(TimeSpan.FromSeconds(5), token);
    }

    private async Task StopCheckingAsync()
    {
        try { await DrainDeviceChecksAsync(CancellationToken.None); }
        catch (TimeoutException) { /* A native prompt may outlive the picker. Later checks still wait for it. */ }
    }

    [RelayCommand]
    internal void ToggleDrawer()
    {
        if (!CompactShell || Busy) return;
        if (!Connected && !DrawerOpen) _ = ShowDevicesAsync();
        else DrawerOpen = !DrawerOpen;
    }

    [RelayCommand]
    internal void Dismiss()
    {
        if (Picker is { Listing: false } picker) picker.ActionCommand.Execute("back");
        else if (DevicesOpen) CloseDevices();
        else if (EditingPins) EditingPins = false;
        else DrawerOpen = false;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    internal async Task ShowDevicesAsync()
    {
        if (_disposed || Busy || ShowStandard) return;
        if (InstalledDesktop && Choosing) { await ThisDeviceAsync(); return; }
        if (DevicesOpen) { CloseDevices(); return; }
        // A slow local resume must never overtake a manual device choice.
        if (OpeningWorkspace) await LeaveAsync("");
        if (_disposed || Busy || !Choosing && !Connected) return;
        if (Compact) DrawerOpen = true;
        Popup = "devices";
        await _checkingDevices;
    }

    private void CloseDevices()
    {
        ClosePopup();
        if (!Connected) DrawerOpen = false;
    }

    private async Task SwitchSavedAsync(RememberedHost expected, bool local)
    {
        // Close and drain the original peer first, then check the exact saved
        // enrollment again. Never retarget a click to a replacement by name.
        await LeaveAsync("");
        if (!Choosing || _disposed || Busy || StorageUnavailable) return;
        var target = Profiles.FirstOrDefault(p => p.Host == expected);
        if (target is null) Notice = "That device is no longer saved.";
        else await ConnectSavedAsync(target, local);
    }

    [RelayCommand]
    internal async Task ScanAsync()
    {
        if (_disposed || Busy || StorageUnavailable || SigningIn || ScanInvitation is null || _scan is not null
            || !(Choosing || Connected && Picker?.Adding == true)) return;
        var session = _selection;
        using var stop = _scan = new CancellationTokenSource();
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
            // while the previous connection drains and the saved list refreshes.
            if (session is not null) await LeaveAsync("", completingScan: stop);
            if (stop.IsCancellationRequested || _disposed || !Choosing || Busy || StorageUnavailable) return;
            _scan = null;
            CloseDevices();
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
            if (_scan == stop) _scan = null;
        }
    }
}
