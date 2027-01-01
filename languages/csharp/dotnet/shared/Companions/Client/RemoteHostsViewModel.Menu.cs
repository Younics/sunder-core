using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.App.Services;
using Sunder.Companions;
using Sunder.Runtime.Contracts;

namespace Sunder.App.ViewModels;

internal sealed partial class RemoteHostsViewModel
{
    public sealed partial class MenuRow(RuntimeCompanionMenuItem item, int page) : ObservableObject
    {
        internal RuntimeCompanionMenuItem Item => item;
        internal int Page => page;
        internal string? SettingsParentId { get; set; } = item.SettingsParentId;
        internal IReadOnlyList<RuntimeCompanionSetting> Fields { get; set; } = [];
        internal RuntimeShellView Key => new(item.Package.PackageId, item.View!.ViewId);
        public string PackageName => string.IsNullOrWhiteSpace(item.Package.DisplayName) ? item.Package.PackageId : item.Package.DisplayName;
        private CompanionPackageIcon? _artwork;
        public CompanionPackageIcon Artwork => _artwork ??= new(PackageName, item.Package.PackageId, item.Package.Version);
        public string Name => string.IsNullOrWhiteSpace(item.View?.DisplayName) ? item.View?.ViewId ?? PackageName : item.View.DisplayName;
        public string Glyph => Name.EnumerateRunes().First().ToString().ToUpperInvariant();
        public bool CanOpen => item.View is not null;
        public string PinLabel => (Pinned ? "Unpin " : "Pin ") + Name;
        [ObservableProperty, NotifyPropertyChangedFor(nameof(PinLabel))] private bool _pinned;
        [ObservableProperty] private bool _current;
        [ObservableProperty] private bool _open;
        [ObservableProperty] private IImage? _icon;
    }

    private CompanionLayout _preferences = CompanionLayout.Empty;
    private long _selectionTicket;
    private bool _follow;
    private bool _pendingFollow;
    private IReadOnlyList<MenuRow> _menu = [];
    [ObservableProperty] private IReadOnlyList<MenuRow> _menuViews = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPins))] private IReadOnlyList<MenuRow> _pins = [];
    [ObservableProperty] private IReadOnlyList<MenuRow> _stackPackages = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SearchableSettings))]
    private IReadOnlyList<MenuRow> _packageSettings = [];
    [ObservableProperty] private string _menuNotice = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(EditLabel))] private bool _editingPins;
    [ObservableProperty] private bool _drawerOpen;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CompactConnected), nameof(WideConnected),
        nameof(CompactShell), nameof(WideShell), nameof(WorkspaceHint))] private bool _compact;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(OnPackages), nameof(OnStacks), nameof(OnSettings),
        nameof(OnProfile), nameof(HomeTitle), nameof(PackagesSelected), nameof(Market), nameof(ShowHome),
        nameof(ShowStandard))] private string _destination = "packages";
    public string EditLabel => EditingPins ? "Done" : "Edit pins";
    public bool HasPins => Pins.Count != 0;
    public string HomeTitle => Destination switch
    {
        "settings" => "Settings", "stacks" => "Stacks", "profile" => "Profile", _ => "Packages",
    };
    public bool CompactConnected => Compact && Connected;
    public bool OnPackages => Destination == "packages";
    public bool OnStacks => Destination == "stacks";
    public bool OnSettings => Destination == "settings";
    public bool OnProfile => Destination == "profile";
    public bool ShowHome => HasWorkspace && (Compact || ShowingPackages || WideDialog) && !ShowingPresentation;
    public bool ModalOpen => HasWorkspace && !Compact && (ShowHome || ShowingPresentation);
    public bool ShowContent => HasWorkspace && Compact && !ShowWelcome || ModalOpen;
    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(DrawerOpen) or nameof(PopupOpen) or nameof(ModalOpen)
            && (DrawerOpen || PopupOpen || ModalOpen)) ClearLastFrames();
        if (e.PropertyName == nameof(ShowStandard))
        {
            OnPropertyChanged(nameof(CompactShell));
            OnPropertyChanged(nameof(WideShell));
        }
        if (e.PropertyName is nameof(CompactShell) or nameof(ShowHome) or nameof(ShowingPackages) or nameof(OnPackages))
            OnPropertyChanged(nameof(ShowWelcome));
        if (e.PropertyName == nameof(Connected)) OnPropertyChanged(nameof(DeviceActionLabel));
        if (e.PropertyName == nameof(HasWorkspace))
        {
            OnPropertyChanged(nameof(ShowWelcome));
            OnPropertyChanged(nameof(ShowHome));
            OnPropertyChanged(nameof(ModalOpen));
            OnPropertyChanged(nameof(WideSettings));
            OnPropertyChanged(nameof(CanCloseHome));
        }
        if (e.PropertyName is nameof(ModalOpen) or nameof(CompactConnected) or nameof(ShowWelcome)) OnPropertyChanged(nameof(ShowContent));
        if (e.PropertyName is nameof(WideConnected) or nameof(OnSettings)) OnPropertyChanged(nameof(WideSettings));
        if (e.PropertyName is nameof(WideSettings) or nameof(ShowWelcome) or nameof(AppearanceRequested) or nameof(FieldPage))
        {
            OnPropertyChanged(nameof(ShowSettingsMenu));
            OnPropertyChanged(nameof(ShowAppearance));
            OnPropertyChanged(nameof(ShowHomeContent));
            OnPropertyChanged(nameof(ShowPresentationHeader));
        }
        if (e.PropertyName is nameof(ShowAppearance) or nameof(PresentationTitle)) OnPropertyChanged(nameof(DetailTitle));
        if (e.PropertyName is nameof(WideConnected) or nameof(ShowWelcome)) OnPropertyChanged(nameof(CanCloseHome));
    }
    // Only a requested action (pair, approve, sign in, forget or connect)
    // replaces the workspace. Local startup stays in the normal shell.
    private bool OpeningWorkspace => Connecting && _selection?.Workspace == true;
    public bool ShowStandard => !Connected && !Choosing && !OpeningWorkspace && _recovery is null;
    public bool CompactShell => Compact && !ShowStandard;
    public bool WideShell => !Compact && !ShowStandard;
    public string WorkspaceHint => OpeningWorkspace ? "Connecting to this device…"
        : ShowWelcomeStart ? "Start the Runtime to open your local packages and conversations."
        : InstalledDesktop && !HasWorkspace ? "Your local workspace runs on this computer."
        : !HasWorkspace ? "Open Sunder on this device or connect to another computer."
        : Selected?.Host.Workspace == true ? "Browse Stacks and packages here, then install them in Sunder Desktop on this computer."
        : "Start with a Stack or choose individual packages for this workspace.";
    public bool PackagesSelected => OnPackages && ShowingPackages && _opening?.View?.ShowInHotbar != true;

    partial void OnCompactChanged(bool value)
    {
        ClearLastFrames();
        DrawerOpen = EditingPins = false;
        ClosePopup();
        if (!Connected || _selection is null)
        {
            if (HasWorkspace)
            {
                WideDialog = !value && (!OnPackages || ShowingPackages || PrivateView);
                _follow = value && OnPackages && !ShowingPackages && !PrivateView;
                RefreshVisibility();
            }
            return;
        }
        _selection.Link?.Stop.Cancel();
        ++_selectionTicket;
        _pendingFollow = false;
        CoverPanes(null, false, false, force: true);
        UpdatePins();
        if (value)
        {
            _follow = !WideDialog && !ShowingPackages && !ShowingPresentation;
            MoveToCompact();
            _ = ClearWorkspaceAsync(OnSettings ? PrimaryPane()?.Pane : null);
            UpdateRails();
            WideDialog = false;
            FollowPrimary();
        }
        else
        {
            _follow = false;
            WideDialog = _opening?.View?.ShowInHotbar != true && (ShowingPresentation || ShowingPackages || !OnPackages);
            MoveToWide();
            SyncWorkspace();
        }
        RefreshVisibility();
    }

    private void RefreshVisibility()
    {
        OnPropertyChanged(nameof(ModalOpen));
        OnPropertyChanged(nameof(ShowHome));
        OnPropertyChanged(nameof(ShowStandard));
    }

    private void EnterLayout()
    {
        RefreshVisibility();
        if (_selection is not { Connection: { } connection } attempt) return;
        var previous = LightTheme;
        try { _preferences = CompanionLayout.Parse(layout?.Read(connection.Host.Profile.DeviceId)); }
        catch (Exception e) when (AppPackageUiFaultPolicy.IsRecoverable(e)) { _preferences = CompanionLayout.Empty; }
        RefreshAppearance(previous);
        UpdateProfile();
        _follow = CompactConnected && OnPackages && !ShowingPackages;
        RefreshMenu(attempt);
    }

    private void ResetLayout(Selection? previous)
    {
        ClearLastFrames();
        ++_selectionTicket;
        _follow = _pendingFollow = false;
        previous?.MenuStop?.Cancel();
        DrawerOpen = EditingPins = false;
        ClosePopup();
        CoverPanes(null, false, false);
        WideDialog = false;
        Destination = "packages";
        SettingsSearch = "";
        var light = LightTheme;
        _preferences = CompanionLayout.Empty;
        RefreshAppearance(light);
        UpdateProfile();
        ClearPausedPanes();
        SetMenu([]);
        MenuNotice = "";
        RefreshVisibility();
    }

    private void RefreshMenu(Selection attempt)
    {
        attempt.MenuStop?.Cancel();
        if (_opening is not null) _ = CloseViewAsync();
        _ = ClearWorkspaceAsync();
        _ = RetireDocumentsAsync();
        SetMenu([]);
        if (attempt.Packages is not { BootstrapState: RuntimeBootstrapState.Ready } page
            || attempt.Connection is not { } session || session.ConnectionClosed.IsCancellationRequested) return;
        var stop = attempt.MenuStop = CancellationTokenSource.CreateLinkedTokenSource(attempt.Stop.Token, session.ConnectionClosed);
        _ = LoadMenuAsync(attempt, stop, page);
    }

    private async Task LoadMenuAsync(Selection attempt, CancellationTokenSource stop, RuntimeCompanionPackagePage catalog)
    {
        var token = stop.Token;
        var session = attempt.Connection!;
        MenuNotice = "Loading views…";
        try
        {
            var rows = new List<MenuRow>();
            var ids = new HashSet<RuntimeShellView>();
            var groups = true;
            int? total = null;
            for (var i = 0; ; i++)
            {
                var request = new RuntimeCompanionMenuRequest(catalog.RuntimeInstanceId, catalog.SessionGeneration, i)
                    { IncludeSettingsGroups = groups };
                RuntimeCompanionMenuPage page;
                try { page = await session.ReadMenuAsync(request, token); }
                catch (CompanionRequestException e) when (i == 0 && e.Code is CompanionMessage.Invalid or CompanionMessage.Unsupported)
                {
                    // Strict older peers reject the extra field. Negotiate only
                    // on the first page, never mixing two menu formats.
                    token.ThrowIfCancellationRequested();
                    groups = false;
                    request = request with { IncludeSettingsGroups = false };
                    page = await session.ReadMenuAsync(request, token);
                }
                token.ThrowIfCancellationRequested();
                if (!CompanionMenuRules.Matches(request, page) || (total ??= page.TotalItems) != page.TotalItems
                    || total > (long)catalog.TotalPackages * CompanionBrowserRules.MaxViews || total > CompanionMenuRules.MaxItems)
                    throw new InvalidDataException();
                foreach (var item in page.Items)
                {
                    var row = new MenuRow(item, i);
                    if (row.CanOpen && !ids.Add(row.Key)) throw new InvalidDataException();
                    rows.Add(row);
                }
                if (rows.Count == total) break;
            }
            // Parent rows may appear on later pages. Accept only direct links
            // to independent editors in this same authenticated menu.
            var roots = rows.Where(r => CompanionMenuRules.IsSettings(r.Item) && r.Item.SettingsParentId is null)
                .Select(r => r.Key.PackageId).ToHashSet(StringComparer.Ordinal);
            if (rows.Any(r => r.Item.SettingsParentId is { } parent && !roots.Contains(parent)))
                throw new InvalidDataException();
            SetMenu(rows);
            MenuNotice = MenuViews.Count == 0 ? "No package views available." : "";
            // Load artwork independently of view availability. A malformed or
            // missing image leaves the glyph, never a package activation error.
            RestoreViews();
            if (createSurface is not null && session.CanPrepare)
                Preparation = PrepareMenuAsync(attempt, session, catalog, rows);
            _canDiscoverFields = groups && catalog.TotalPackages != 0;
            RefreshFields(attempt);
            foreach (var row in MenuViews.OrderByDescending(r => r.Pinned))
            {
                token.ThrowIfCancellationRequested();
                if (row.Item.IconSha256 is null) continue;
                try { await LoadIconAsync(session, row, catalog, token); }
                catch (Exception e) when (AppPackageUiFaultPolicy.IsRecoverable(e))
                {
                    token.ThrowIfCancellationRequested();
                    // A stale icon can mean a damaged file or a generation
                    // retired before its package notification reached us.
                    if (e is CompanionRequestException { Code: CompanionMessage.Stale }
                        && await MenuRetiredAsync(session, catalog, token)) return;
                    token.ThrowIfCancellationRequested();
                    layout?.IconFailed();
                }
            }
        }
        catch (Exception e) when (AppPackageUiFaultPolicy.IsRecoverable(e))
        {
            if (!token.IsCancellationRequested)
            {
                ClearLastFrames();
                ClearPausedPanes();
                if (_pausedView.HasValue) await CloseViewAsync();
                MenuNotice = "Views unavailable. Open Packages or refresh.";
            }
        }
        finally
        {
            if (attempt.MenuStop == stop) attempt.MenuStop = null;
            stop.Dispose();
        }
    }

    private static async Task<bool> MenuRetiredAsync(IRemoteSession session, RuntimeCompanionPackagePage catalog,
        CancellationToken token)
    {
        try
        {
            var current = await session.ReadPackagesAsync(catalog.RuntimeInstanceId, 0, token);
            return current.RuntimeInstanceId != catalog.RuntimeInstanceId || current.SessionGeneration > catalog.SessionGeneration;
        }
        catch (CompanionRequestException e) when (e.Code == CompanionMessage.Stale) { return true; }
        catch (Exception e) when (AppPackageUiFaultPolicy.IsRecoverable(e)) { return false; }
    }

    private async Task LoadIconAsync(IRemoteSession session, MenuRow row, RuntimeCompanionPackagePage catalog,
        CancellationToken token)
    {
        // A view's declared artwork is often also in the verified Browser
        // payload. The current menu must independently name the same bytes.
        var digest = row.Item.IconSha256!;
        var size = row.Item.IconBytes;
        if (_downloads.CompletedFile(session.Host, digest, size) is { } cached
            && CompanionPackageIcon.TryDecodeCached(cached, digest, out var image))
        {
            row.Icon = image;
            return;
        }
        if (companions.Assets is { } store)
        {
            byte[]? bytes = null;
            try { bytes = await store.ReadAsync(session.Host, digest, size, token); }
            catch (Exception e) when (AppPackageUiFaultPolicy.IsRecoverable(e)) { }
            token.ThrowIfCancellationRequested();
            if (bytes?.Length == size && CompanionPackageIcon.TryDecodeCached(bytes, digest, out image))
            {
                row.Icon = image;
                return;
            }
        }
        var data = new byte[size];
        for (var offset = 0; offset < data.Length;)
        {
            var request = new RuntimeCompanionMenuRequest(catalog.RuntimeInstanceId, catalog.SessionGeneration, row.Page,
                digest, offset);
            var result = await session.ReadMenuAsync(request, token);
            token.ThrowIfCancellationRequested();
            if (!CompanionMenuRules.Matches(request, result)
                || result.Icon.Length != Math.Min(data.Length - offset, RuntimeBrowserChunk.MaxBytes)) throw new InvalidDataException();
            result.Icon.Span.CopyTo(data.AsSpan(offset));
            offset += result.Icon.Length;
        }
        image = CompanionPackageIcon.Decode(data, digest);
        _downloads.RememberArtwork(session.Host, digest, data);
        row.Icon = image;
        if (companions.Assets is { } assets)
        {
            try { await assets.SaveAsync(session.Host, digest, data, token); }
            catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { token.ThrowIfCancellationRequested(); }
        }
    }

    private void SetMenu(IReadOnlyList<MenuRow> rows)
    {
        _canDiscoverFields = false;
        _fieldDiscovery?.Cancel();
        CloseFields();
        FieldDiscoveryNotice = "";
        var old = _menu;
        _menu = rows;
        MenuViews = rows.Where(r => r.Item.View?.ShowInHotbar == true).ToArray();
        StackPackages = rows.Where(r => r.Item.StackContributor).DistinctBy(r => r.Item.Package.PackageId).ToArray();
        PackageSettings = SortSettings(rows.Where(r => CompanionMenuRules.IsSettings(r.Item)));
        UpdatePins();
        UpdateCurrentView();
        UpdateRails();
        foreach (var row in old) (row.Icon as IDisposable)?.Dispose();
    }

    private void UpdatePins()
    {
        var byKey = MenuViews.ToDictionary(r => r.Key);
        Pins = !CompactConnected ? [] : _preferences.Pins is { } pins
            ? pins.Select(key => byKey.GetValueOrDefault(key)).OfType<MenuRow>().ToArray()
            : MenuViews.Take(5).ToArray();
        foreach (var row in MenuViews) row.Pinned = Pins.Contains(row);
    }

    private void UpdateCurrentView()
    {
        MenuRow? selected = null;
        foreach (var row in MenuViews.Concat(PackageSettings))
        {
            var active = row == FieldPage?.Row
                || _opening is { View: { } view } current && row.Item.Package == current.Row.Package && row.Item.View == view;
            if (active && !row.Current) selected = row;
            row.Current = active;
        }
        // Packages can open a view before the menu arrives. Once both agree,
        // settings opened there or from a Stack use the same private editor.
        // Updating grants alone must not reopen a manually collapsed group.
        if (selected is not null && PackageSettings.Contains(selected))
        {
            if (!OnSettings)
            {
                Destination = "settings";
                WideDialog = WideConnected;
                ShowingPackages = false;
            }
            RevealSettingsParent();
        }
        OnPropertyChanged(nameof(FieldTabs));
        OnPropertyChanged(nameof(PackagesSelected));
    }

    [RelayCommand]
    internal void TogglePin(MenuRow row)
    {
        if (!CompactConnected || !MenuViews.Contains(row)) return;
        if (!row.Pinned && Pins.Count == CompanionLayout.MaxPins)
        {
            MenuNotice = "Unpin another view first.";
            return;
        }
        var next = row.Pinned ? Pins.Where(r => r != row) : Pins.Append(row);
        SaveLayout(_preferences with { Pins = next.Select(r => r.Key).ToArray() });
        UpdatePins();
    }

    [RelayCommand]
    private void ReloadMenu()
    {
        if (Connected && _selection is { } attempt) RefreshMenu(attempt);
    }

    [RelayCommand]
    private void EditPins()
    {
        if (!CompactConnected) return;
        EditingPins = !DrawerOpen || !EditingPins;
        DrawerOpen = true;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    internal Task SelectViewAsync(MenuRow row)
    {
        // A tap on an already selected pin also supersedes a pending link.
        // Placement driven by the link's own receipt uses the same view logic
        // without interpreting that placement as a new gesture.
        if (!Editing && _menu.Contains(row) && _selection?.Link is { } pending)
        {
            if (row.Current && OnSettings) ++_selectionTicket;
            pending.Stop.Cancel();
        }
        return ShowMenuViewAsync(row);
    }

    private async Task ShowMenuViewAsync(MenuRow row)
    {
        if (!row.CanOpen)
        {
            await OpenFieldsAsync(row);
            return;
        }
        if (!Connected || !_menu.Contains(row) || !row.CanOpen || Busy || ChangingPage || Editing) return;
        if (WideConnected && row.Item.View!.ShowInHotbar)
        {
            await SelectPaneAsync(row, RegionOf(row), toggle: false);
            return;
        }
        if (EditingPins) { TogglePin(row); return; }
        _pendingFollow = false;
        _follow = row.Item.View!.ShowInHotbar;
        DrawerOpen = false;
        if (row.Current && _opening?.Stop.IsCancellationRequested == false) return;
        var ticket = ++_selectionTicket;
        CloseFields();
        await CloseViewAsync();
        if (ticket != _selectionTicket || !_menu.Contains(row)) return;
        AppearanceRequested = false;
        if (CompactConnected && _follow)
        {
            if (PrimaryPane() is { } primary && primary.Row.Package == row.Item.Package && primary.View == row.Item.View)
            {
                ShowViews();
                return;
            }
            Destination = "packages";
        }
        await InspectAsync(new PackageRow(row.Item.Package), row.Item.View);
    }

    private void FollowPrimary()
    {
        if (!_follow || !CompactConnected) return;
        _pendingFollow = Editing || DrawerOpen || ChangingPage;
        if (_pendingFollow) return;
        var primary = Views.FirstOrDefault(v => v.Primary);
        if (primary is null) return;
        var match = MenuViews.FirstOrDefault(r => r.Item.Package.PackageId == primary.Package && r.Key.ViewId == primary.Name);
        if (match is not null && !match.Current) _ = ShowMenuViewAsync(match);
    }

    partial void OnEditingChanged(bool value)
    {
        if (!value && _pendingFollow) FollowPrimary();
    }

    partial void OnChangingPageChanged(bool value)
    {
        if (!value && _pendingFollow) FollowPrimary();
    }

    [RelayCommand]
    internal Task NavigateAsync(string destination)
    {
        if (!Connected || destination is not ("packages" or "stacks" or "settings" or "profile")) return Task.CompletedTask;
        _selection?.Link?.Stop.Cancel();
        return ShowDestinationAsync(destination);
    }

    private async Task ShowDestinationAsync(string destination)
    {
        var ticket = ++_selectionTicket;
        DrawerOpen = _follow = _pendingFollow = false;
        // While compact Settings covers the workspace, keep the same admitted
        // primary document in its pane. A private editor can open above it.
        if (CompactConnected && destination == "settings" && _opening?.Ready == true) MoveToWide();
        CloseFields();
        await CloseViewAsync();
        if (ticket != _selectionTicket) return;
        Notice = "";
        ClosePopup();
        AppearanceRequested = false;
        Destination = destination;
        WideDialog = WideConnected;
        OnPropertyChanged(nameof(PackagesSelected));
        ShowingPackages = OnPackages;
        if (OnProfile) UpdateProfile();
    }

    partial void OnDestinationChanged(string value)
    {
        if (value != "profile" && SigningIn && Connected) CancelSignIn();
        if (value != "stacks") StacksMarket?.ClearInputs();
        if (value != "settings")
        {
            CloseFields();
            AppearanceRequested = false;
            SettingsSearch = "";
            CollapseSettings();
            if (CompactConnected && _panes.Count != 0) _ = ClearWorkspaceAsync();
        }
    }
}
