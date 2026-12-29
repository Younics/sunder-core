using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.Companions;
using Sunder.Presentation;

namespace Sunder.App.ViewModels;

internal sealed partial class RemoteHostsViewModel
{
    // Capture the chooser's theme once. Switching Hosts must not inherit a
    // previous pairing's override or write the local Desktop shell state.
    internal bool DefaultLightTheme { get; init; }
    internal Action<bool>? ApplyTheme { get; init; }
    public bool LightTheme => _preferences.LightTheme ?? DefaultLightTheme;
    public bool CustomAppearance => _preferences.LightTheme.HasValue || _preferences.ReduceMotion;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ReduceMotion))]
    private bool _systemReduceMotion;

    public bool ReduceMotion
    {
        get => SystemReduceMotion || _preferences.ReduceMotion;
        set
        {
            if (!SystemReduceMotion && value != ReduceMotion)
                ChangeAppearance(_preferences with { ReduceMotion = value });
        }
    }

    [RelayCommand]
    private void ChooseTheme(string theme)
    {
        if (theme is "light" or "dark")
            ChangeAppearance(_preferences with { LightTheme = theme == "light" });
    }

    [RelayCommand]
    private void ResetAppearance() => ChangeAppearance(_preferences with { LightTheme = null, ReduceMotion = false });

    private void ChangeAppearance(CompanionLayout next)
    {
        if (!ShowAppearance || Busy || _selection?.Connection is null || next == _preferences) return;
        Notice = "";
        var previous = LightTheme;
        SaveLayout(next);
        RefreshAppearance(previous);
    }

    private void RefreshAppearance(bool previous)
    {
        if (previous != LightTheme)
        {
            ApplyTheme?.Invoke(LightTheme);
            foreach (var document in _documents.Values)
                document.Surface?.SetLightTheme(LightTheme);
            OnPropertyChanged(nameof(LightTheme));
        }
        OnPropertyChanged(nameof(CustomAppearance));
        OnPropertyChanged(nameof(ReduceMotion));
    }

    [ObservableProperty] private string _settingsSearch = "";
    [ObservableProperty] private IReadOnlyList<SettingsEntry> _settingsEntries = [];
    [ObservableProperty] private IReadOnlyList<MenuRow> _filteredSettings = [];

    public bool SearchableSettings => PackageSettings.Count > 6;

    // Keep small menus ready across visits. Larger menus use the current
    // filter to decide which rows get the bounded set of images.
    internal IReadOnlyList<MenuRow>? SettingsArtwork =>
        !OnSettings && _selection?.Connection?.CanPrepare != true ? null
        : PackageSettings.Count <= CompanionMarketViewModel.MaxSettingsIcons ? PackageSettings
        : OnSettings ? FilteredSettings : null;

    // Keep the original MenuRow (and its artwork and document identity).
    // Filtering and folding change visibility without replacing the buttons.
    public sealed partial class SettingsEntry(MenuRow row, SettingsEntry? parent = null) : ObservableObject
    {
        public MenuRow Row => row;
        internal SettingsEntry? Parent => parent;
        public bool IsChild => parent is not null;
        public string Title { get; } = parent is null ? row.PackageName
            : PackageSettingsNavigation.ChildTitle(parent.Row.PackageName, row.PackageName);
        internal bool Expanded { get; set; }
        internal bool SearchCollapsed { get; set; }
        [ObservableProperty] private bool _visible;
        [ObservableProperty] private bool _canToggle;
        [ObservableProperty, NotifyPropertyChangedFor(nameof(ChevronAngle), nameof(ToggleDescription))]
        private bool _showChildren;
        public double ChevronAngle => ShowChildren ? 90 : 0;
        public string ToggleDescription => $"{(ShowChildren ? "Collapse" : "Expand")} {Row.PackageName} dependent settings";

        internal bool Matches(string search) => Row.PackageName.Contains(search, StringComparison.OrdinalIgnoreCase)
            || Row.Item.Package.PackageId.Contains(search, StringComparison.OrdinalIgnoreCase)
            || Row.Fields.Any(field => field.Label.Contains(search, StringComparison.OrdinalIgnoreCase));
    }

    private static MenuRow[] SortSettings(IEnumerable<MenuRow> rows)
        => rows.OrderBy(r => r.PackageName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Item.Package.PackageId, StringComparer.Ordinal).ToArray();

    partial void OnPackageSettingsChanged(IReadOnlyList<MenuRow> value)
    {
        var old = SettingsEntries.ToDictionary(entry => entry.Row);
        var groups = value.ToLookup(row => row.SettingsParentId, StringComparer.Ordinal);
        var entries = new List<SettingsEntry>(value.Count);
        foreach (var root in groups[null])
        {
            var entry = old.GetValueOrDefault(root) is { Parent: null } previous ? previous : new SettingsEntry(root);
            entries.Add(entry);
            foreach (var child in groups[root.Item.Package.PackageId])
            {
                if (old.GetValueOrDefault(child) is { } existing && existing.Parent == entry)
                    entries.Add(existing);
                else
                {
                    if (child.Current) entry.Expanded = true;
                    entries.Add(new(child, entry));
                }
            }
        }
        SettingsEntries = entries;
        FilterSettings();
    }

    partial void OnSettingsSearchChanged(string value)
    {
        foreach (var entry in SettingsEntries) entry.SearchCollapsed = false;
        FilterSettings();
    }

    private void FilterSettings()
    {
        var search = SearchableSettings ? SettingsSearch.Trim() : "";
        var matchingParents = SettingsEntries.Where(e => e.IsChild && e.Matches(search))
            .Select(e => e.Parent!).ToHashSet();
        var visible = new List<MenuRow>();
        foreach (var entry in SettingsEntries)
        {
            entry.CanToggle = matchingParents.Contains(entry);
            entry.ShowChildren = entry.CanToggle && (search.Length == 0 ? entry.Expanded : !entry.SearchCollapsed);
            entry.Visible = entry.Parent is { } parent ? parent.ShowChildren && entry.Matches(search)
                : entry.CanToggle || entry.Matches(search);
            if (entry.Visible) visible.Add(entry.Row);
        }
        FilteredSettings = visible;
    }

    [RelayCommand]
    private void ToggleSettingsGroup(SettingsEntry entry)
    {
        if (!ShowSettingsMenu || !entry.CanToggle || !SettingsEntries.Contains(entry)) return;
        if (SearchableSettings && !string.IsNullOrWhiteSpace(SettingsSearch)) entry.SearchCollapsed = entry.ShowChildren;
        else entry.Expanded = !entry.Expanded;
        FilterSettings();
    }

    private void RevealSettingsParent()
    {
        if (SettingsEntries.FirstOrDefault(e => e.Row.Current)?.Parent is not { } parent) return;
        parent.Expanded = true;
        parent.SearchCollapsed = false;
        if (!parent.ShowChildren) FilterSettings();
    }

    private void CollapseSettings()
    {
        foreach (var entry in SettingsEntries) entry.Expanded = false;
        FilterSettings();
    }

    // Wide Settings defaults to Appearance. Only an explicit choice opens a
    // detail page on a phone, including when rotating from the default split.
    [ObservableProperty]
    private bool _appearanceRequested;

    public bool WideSettings => OnSettings && WideConnected;
    public bool ShowAppearance => OnSettings && ShowHome && FieldPage is null && (WideConnected || AppearanceRequested);
    public bool ShowSettingsMenu => WideSettings || OnSettings && ShowHome && FieldPage is null && !AppearanceRequested;
    public bool ShowHomeContent => ShowHome && (!OnSettings || ShowAppearance);
    public bool ShowPresentationHeader => !WideSettings && (ShowAppearance || FieldPage is not null
        || ShowingPresentation && (WideConnected || PrivateView));
    public string DetailTitle => ShowAppearance ? "Appearance" : FieldPage?.Row.PackageName ?? PresentationTitle;
    public bool CanCloseHome => WideConnected || OnSettings && CompactConnected && PrimaryPane() is not null;

    [RelayCommand]
    private void OpenAppearance()
    {
        if (!ShowSettingsMenu) return;
        ++_selectionTicket;
        AppearanceRequested = true;
        CloseFields();
        _ = CloseViewAsync();
    }

    [RelayCommand]
    internal void CloseDetail()
    {
        ++_selectionTicket;
        AppearanceRequested = false;
        CloseFields();
        _ = CloseViewAsync();
    }

    [RelayCommand]
    private void ClearSettingsSearch() => SettingsSearch = "";
}
