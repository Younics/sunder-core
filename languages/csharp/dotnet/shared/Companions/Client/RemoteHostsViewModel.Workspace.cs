using Avalonia;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.App.Services;
using Sunder.Companions;
using Sunder.Runtime.Contracts;

namespace Sunder.App.ViewModels;

internal sealed partial class RemoteHostsViewModel
{
    public sealed partial class WorkspacePane(string region) : ObservableObject
    {
        internal string Region => region;
        internal Size Viewport { get; set; }
        [ObservableProperty] private IReadOnlyList<MenuRow> _items = [];
        [ObservableProperty, NotifyPropertyChangedFor(nameof(Empty))] private MenuRow? _selected;
        [ObservableProperty, NotifyPropertyChangedFor(nameof(Empty))] private string? _pausedTitle;
        [ObservableProperty] private Control? _content;
        [ObservableProperty] private string _status = "";
        [ObservableProperty] private bool _failed;
        public bool Empty => Selected is null && PausedTitle is null;
    }

    private readonly Dictionary<WorkspacePane, Opening> _panes = [];
    private readonly WorkspacePane[] _regions =
        [new("middle"), new("leftTop"), new("rightTop"), new("leftBottom"), new("rightBottom")];
    public WorkspacePane Middle => _regions[0];
    public WorkspacePane Left => _regions[1];
    public WorkspacePane Right => _regions[2];
    public WorkspacePane LowerLeft => _regions[3];
    public WorkspacePane LowerRight => _regions[4];
    public bool HasBottom => !LowerLeft.Empty || !LowerRight.Empty;
    public bool SplitBottom => !LowerLeft.Empty && !LowerRight.Empty;
    public bool WideConnected => Connected && !Compact;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowHome), nameof(ModalOpen))] private bool _wideDialog;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DevicesOpen), nameof(ViewsOpen), nameof(ActivityOpen),
        nameof(PopupOpen))] private string _popup = "";
    public bool DevicesOpen => Popup == "devices";
    public bool ViewsOpen => Popup == "views";
    public bool ActivityOpen => Popup == "activity";
    public bool PopupOpen => Popup.Length != 0;
    public string DeviceNameLabel => Selected?.Name ?? "Devices";
    public bool ShowWelcome => CompactShell && (!HasWorkspace || ShowHome && OnPackages && !ShowingPackages);
    public string DeviceActionLabel => InstalledDesktop ? "Devices"
        : Connected ? "Pair a device" : "Choose a device";
    [ObservableProperty] private DevicePickerViewModel? _picker;
    internal Func<Task>? SwitchToLocal { get; set; }
    internal CompanionDimensions Dimensions => _preferences.Dimensions ?? new();
    internal void ResizePanes(CompanionDimensions next)
    {
        if (WideConnected) SaveLayout(_preferences with { Dimensions = next });
    }

    private Rect? _cover;
    private bool _dim, _dragging;
    internal void CoverPanes(Rect? rect, bool dim, bool dragging, bool force = false)
    {
        if (!force && _cover == rect && _dim == dim && _dragging == dragging) return;
        (_cover, _dim, _dragging) = (rect, dim, dragging);
        if (dragging)
        {
            ClearLastFrames();
            _selection?.Link?.Stop.Cancel();
        }
        foreach (var opening in _panes.Values) ApplyCover(opening);
    }

    private void ApplyCover(Opening opening)
    {
        // An old document may already have been visible once. Layout events
        // cannot uncover it during authorization for a new placement.
        if (opening.Ready && opening.Surface is ICompanionWorkspaceSurface surface)
            surface.Cover(_cover, _dim, _dragging, CompactConnected);
    }

    [RelayCommand]
    internal void ClosePopup() => Popup = "";

    [RelayCommand]
    internal void TogglePopup(string kind)
    {
        if (WideShell && kind == "devices") _ = ShowDevicesAsync();
        else if (WideConnected && kind is "views" or "activity")
            Popup = Popup == kind ? "" : kind;
    }

    partial void OnPopupChanged(string value)
    {
        if (value.Length > 0) _selection?.Link?.Stop.Cancel();
        if (!Busy) _scan?.Cancel();
        if (Picker is { } prior) _checkingDevices = prior.Stop();
        Picker = null;
        if (value != "devices") return;
        var picker = Picker = new DevicePickerViewModel(companions, _selection?.Connection?.Host ?? _recovery?.Host,
            SwitchToLocal is null ? null : Environment.MachineName, PickAsync,
            SupportsLocalBrowser ? (_selection?.Local ?? _recovery?.Local) == true : _preferences.ThisDevice)
        {
            CanScan = CanScan, Loopback = Loopback, HasWorkspace = Workspace is not null, Online = () => _online,
            HubAvailable = HubAvailable, Compact = Compact, InstalledDesktop = InstalledDesktop,
            Loaded = saved =>
            {
                if (StorageUnavailable) Notice = "";
                StorageUnavailable = false;
                SetInventory(saved);
            },
        };
        picker.SetInterruption(DeviceInterruption, CanStartRuntime);
        _checkingDevices = picker.StartAsync(_checkingDevices, _chooserActive);
    }

    private async Task PickAsync(DevicePickerViewModel source, string action, RememberedHost? host)
    {
        if (Picker != source || Busy || _disposed) return;
        if (action == "start" && CanStartRuntime && source.Detail is { Selected: true, Local: true })
        {
            CloseDevices();
            await StartRuntimeHereAsync();
            return;
        }
        if (InstalledDesktop && action is "devices" or "access" or "packages")
        {
            await OpenDesktopPanelAsync(action);
            return;
        }
        if (action == "qr") { await ScanAsync(); return; }
        if (action == "find") { await ThisDeviceAsync(); return; }
        if (action == "local" && InstalledDesktop) { await ThisDeviceAsync(); return; }
        if (action == "label")
        {
            SaveLayout(_preferences with { ThisDevice = !_preferences.ThisDevice });
            return;
        }
        CloseDevices();
        switch (action)
        {
            case "local" when SwitchToLocal is not null:
                DrawerOpen = false;
                await SwitchToLocal();
                break;
            case "sync" or "manage" when HubAvailable:
                if (Connected) await NavigateAsync("profile");
                if (action == "sync") await SignInAsync();
                else await OpenHubAsync();
                break;
            case "disconnect": await BackAsync(); break;
            case "link": await LeaveAsync(""); Add(); break;
            case "switch" or "direct" when host is not null: await SwitchSavedAsync(host, action == "direct"); break;
            case "forget" when host is not null:
                await LeaveAsync("");
                if (Profiles.FirstOrDefault(p => p.Host == host) is { } profile) ReviewForget(profile);
                else Notice = "That device is no longer saved.";
                break;
        }
    }

    [RelayCommand]
    internal async Task BrowseAsync(string destination)
    {
        if (destination is not ("packages" or "stacks") || !Connected || Busy) return;
        var market = destination == "packages" ? PackagesMarket : StacksMarket;
        await NavigateAsync(destination);
        if (market is not null && Market == market && ShowHome && (!market.Marketplace || market.Details))
            await market.SwitchAsync("marketplace");
    }

    private static RuntimeShellView? Get(RuntimeShellNavigation nav, string region) => region switch
    {
        "middle" => nav.Middle, "leftTop" => nav.LeftTop, "rightTop" => nav.RightTop,
        "leftBottom" => nav.LeftBottom, "rightBottom" => nav.RightBottom, _ => null,
    };

    private static RuntimeShellNavigation Set(RuntimeShellNavigation nav, string region, RuntimeShellView? key) => region switch
    {
        "middle" => nav with { Middle = key, ClosedMiddle = key is null ? nav.Middle : null },
        "leftTop" => nav with { LeftTop = key }, "rightTop" => nav with { RightTop = key },
        "leftBottom" => nav with { LeftBottom = key }, "rightBottom" => nav with { RightBottom = key },
        _ => throw new InvalidDataException(),
    };

    private string RegionOf(MenuRow row)
        => _regions.FirstOrDefault(r => r.Items.Contains(row))?.Region ?? row.Item.View!.Placement;

    private void UpdateRails()
    {
        var positions = _preferences.Positions ?? [];
        var nav = _selection?.Current?.Navigation ?? new();
        var available = WideConnected ? MenuViews.ToDictionary(row => row.Key) : [];
        var order = positions.Select(p => p.Key).Concat(available.Keys).Distinct();
        var grouped = _regions.ToDictionary(p => p.Region, _ => new List<MenuRow>());
        var changed = false;
        var next = new List<CompanionPlacement>();
        foreach (var key in order)
        {
            if (!available.TryGetValue(key, out var row)) continue;
            var selected = _regions.FirstOrDefault(r => Get(nav, r.Region) == key);
            row.Open = selected is not null;
            var saved = positions.FirstOrDefault(p => p.Key == key);
            var prior = saved?.Region ?? row.Item.View!.Placement;
            var region = selected?.Region ?? (nav.ClosedMiddle == key ? "middle" : prior);
            // A remote selection can move a view to a different rail. Leave
            // the button there when that pane is subsequently collapsed.
            if (prior != region) changed = true;
            if (saved is not null || prior != region) next.Add(new(key, region));
            grouped[region].Add(row);
        }
        foreach (var pane in _regions)
        {
            var rows = grouped[pane.Region];
            // Seed a new side rail from the Host's visible pane. Keep the
            // order stable on subsequent selections, including the first
            // time the user opens a closed pane by clicking its icon.
            if (pane != Middle && rows.Count > 1 && !next.Any(p => p.Region == pane.Region)
                && rows.FirstOrDefault(row => row.Open) is { } active && next.Count < CompanionLayout.MaxPins)
            {
                var first = Editing ? rows[0] : active;
                rows.Remove(first);
                rows.Insert(0, first);
                next.Add(new(first.Key, pane.Region));
                changed = true;
            }
            if (!pane.Items.SequenceEqual(rows)) pane.Items = rows;
        }
        if (changed) SaveLayout(_preferences with { Positions = next.Take(CompanionLayout.MaxPins).ToArray() });
    }

    [RelayCommand]
    internal Task TogglePaneAsync(MenuRow row) => SelectPaneAsync(row, RegionOf(row), toggle: true);

    internal async Task MoveViewAsync(MenuRow row, WorkspacePane destination, MenuRow? before)
    {
        if (!WideConnected || !MenuViews.Contains(row) || !_regions.Contains(destination) || row == before
            || before is not null && !destination.Items.Contains(before) || Editing) return;
        var ordered = new List<CompanionPlacement>();
        foreach (var pane in _regions)
        {
            foreach (var item in pane.Items)
            {
                if (item == before) ordered.Add(new(row.Key, destination.Region));
                if (item != row) ordered.Add(new(item.Key, pane.Region));
            }
            if (pane == destination && before is null) ordered.Add(new(row.Key, destination.Region));
        }
        await SelectPaneAsync(row, destination.Region, toggle: false);
        if (!WideConnected || !MenuViews.Contains(row) || destination.Selected != row) return;
        SaveLayout(_preferences with { Positions = ordered.Take(CompanionLayout.MaxPins).ToArray() });
        UpdateRails();
    }

    private async Task SelectPaneAsync(MenuRow row, string region, bool toggle)
    {
        if (!WideConnected || Busy || Editing || !MenuViews.Contains(row)
            || _selection is not { Connection: { } session, Current: { } current } attempt) return;
        attempt.Link?.Stop.Cancel();
        ClosePopup();
        ShowViews();
        var nav = PaneNavigation(current.Navigation, row, region, toggle);
        if (nav != current.Navigation) await CommitNavigationAsync(attempt, session, current, nav);
    }

    private RuntimeShellNavigation PaneNavigation(RuntimeShellNavigation nav, MenuRow row, string region, bool toggle)
    {
        var key = row.Key;
        var existing = _regions.FirstOrDefault(r => Get(nav, r.Region) == key);
        var closing = toggle && existing?.Region == region;
        if (existing is not null) nav = Set(nav, existing.Region, null);
        if (!closing)
        {
            if (nav.ClosedMiddle == key) nav = nav with { ClosedMiddle = null };
            nav = Set(nav, region, key);
        }
        var open = _regions.Select(r => Get(nav, r.Region)?.ViewId).OfType<string>().ToArray();
        return nav with { PrimaryViewId = !closing ? key.ViewId : open.Contains(nav.PrimaryViewId)
            ? nav.PrimaryViewId : open.FirstOrDefault() };
    }

    [RelayCommand]
    internal void RetryPane(WorkspacePane pane)
    {
        if (!pane.Failed || !_panes.ContainsKey(pane)) return;
        _ = RetirePaneAsync(pane);
        SyncWorkspace();
    }

    // Only a fully admitted document can move between presenters. Its service
    // session and policy watcher stay with the document.
    private Opening? PrimaryPane() => _selection?.Current is { } current
        ? _panes.Values.FirstOrDefault(o => o.Ready && IsLive(o) && IsFocused(o, current.Navigation))
        : null;

    private void MoveToCompact()
    {
        if (!_follow || _opening is not null || PrimaryPane() is not { } match) return;
        DetachPane(match.Pane!);
        match.Pane = null;
        _opening = match;
        if (match.Surface is ICompanionWorkspaceSurface surface) surface.Cover(null, false, false);
        PresentationTitle = match.View!.DisplayName;
        ShowingPresentation = true;
        PresentationContent = match.Surface!.Content;
        UpdateCurrentView();
    }

    private void MoveToWide()
    {
        if (_opening is not { View.ShowInHotbar: true } opening) return;
        var pane = opening.Ready && IsLive(opening) && _selection?.Current is { } current
            ? _regions.FirstOrDefault(r => Get(current.Navigation, r.Region) == new RuntimeShellView(
                opening.Row.Package.PackageId, opening.View.ViewId))
            : null;
        var row = MenuViews.FirstOrDefault(r => r.Item.Package == opening.Row.Package && r.Item.View == opening.View);
        if (pane is null || row is null)
        {
            _ = CloseViewAsync();
            return;
        }
        MoveSurface(0, false);
        _opening = null;
        PresentationContent = null;
        PresentationTitle = "";
        ShowingPresentation = false;
        UpdateCurrentView();
        AttachPane(pane, opening, row);
    }

    private void AttachPane(WorkspacePane pane, Opening opening, MenuRow row)
    {
        opening.Pane = pane;
        _panes.Add(pane, opening);
        pane.Selected = row;
        pane.Content = opening.Surface!.Content;
        ApplyCover(opening);
        if (CompactConnected) OnPropertyChanged(nameof(CanCloseHome));
    }

    // The shared snapshot is only a selection. Every visible pane must also
    // match the current Host menu, generation and verified view declaration.
    private void SyncWorkspace()
    {
        if (!WideConnected || _selection is not { Connection: { } session, Current: { } current,
            Packages: { BootstrapState: RuntimeBootstrapState.Ready } catalog } attempt) return;
        UpdateRails();
        var moving = new Dictionary<MenuRow, Opening>();
        foreach (var pane in _regions)
        {
            if (pane.Selected is not { } previous || previous.Key == Get(current.Navigation, pane.Region)
                && pane.Items.Contains(previous)) continue;
            if (_panes.TryGetValue(pane, out var existing) && existing.Ready && IsLive(existing)
                && _regions.Any(r => Get(current.Navigation, r.Region) == previous.Key && r.Items.Contains(previous)))
            {
                DetachPane(pane);
                moving.Add(previous, existing);
            }
            else _ = RetirePaneAsync(pane);
        }
        foreach (var pane in _regions.Where(p => p.Empty))
        {
            var key = Get(current.Navigation, pane.Region);
            var selected = pane.Items.FirstOrDefault(r => r.Key == key && r.Item.Package.Readiness == PackageReadinessState.Ready);
            if (selected is null) continue;
            if (moving.TryGetValue(selected, out var moved))
            {
                AttachPane(pane, moved, selected);
                continue;
            }
            var opening = new Opening(attempt, new(selected.Item.Package),
                CancellationTokenSource.CreateLinkedTokenSource(attempt.Stop.Token))
                { Pane = pane, View = selected.Item.View };
            _panes.Add(pane, opening);
            pane.Selected = selected;
            opening.Placement = OpenPaneAsync(opening, session, catalog);
        }
        OnPropertyChanged(nameof(HasBottom));
        OnPropertyChanged(nameof(SplitBottom));
    }

    private async Task OpenPaneAsync(Opening opening, IRemoteSession session, RuntimeCompanionPackagePage catalog)
    {
        var token = opening.Stop.Token;
        try
        {
            await AcquireAsync(opening, session, catalog, token);
            if (IsLive(opening)) await RevealAsync(opening, token);
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (IsLive(opening)) await FailViewAsync(opening, "Couldn’t open this view. Check the package on the Host.");
        }
    }

    private Task ClearWorkspaceAsync(WorkspacePane? keep = null)
    {
        var closing = Task.WhenAll(_regions.Where(p => p != keep).Select(RetirePaneAsync));
        OnPropertyChanged(nameof(HasBottom));
        OnPropertyChanged(nameof(SplitBottom));
        return closing;
    }

    private void DetachPane(WorkspacePane pane)
    {
        _panes.Remove(pane);
        pane.Content = null;
        pane.Selected = null;
        pane.Failed = false;
        pane.Status = "";
        if (CompactConnected) OnPropertyChanged(nameof(CanCloseHome));
    }

    private async Task RetirePaneAsync(WorkspacePane pane)
    {
        if (!_panes.TryGetValue(pane, out var opening)) return;
        DetachPane(pane);
        opening.Stop.Cancel();
        opening.Stop.Dispose();
        await ReleaseSurfaceAsync(opening);
    }
}
