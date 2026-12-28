using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.Companions;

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
        if (!ShowHome || !OnSettings || Busy || _selection?.Connection is null || next == _preferences) return;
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
            foreach (var opening in _panes.Values)
                if (IsLive(opening)) opening.Surface?.SetLightTheme(LightTheme);
            OnPropertyChanged(nameof(LightTheme));
        }
        OnPropertyChanged(nameof(CustomAppearance));
        OnPropertyChanged(nameof(ReduceMotion));
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(FilteredSettings))]
    private string _settingsSearch = "";

    public bool SearchableSettings => PackageSettings.Count > 6;
    public IReadOnlyList<MenuRow> FilteredSettings
    {
        get
        {
            var search = SettingsSearch.Trim();
            return search.Length == 0 || !SearchableSettings ? PackageSettings : PackageSettings.Where(row =>
                row.PackageName.Contains(search, StringComparison.OrdinalIgnoreCase)
                || row.Key.PackageId.Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
    }

    public bool ShowPresentationHeader => WideConnected || PrivateView;
    public bool CanCloseHome => WideConnected || OnSettings && CompactConnected && PrimaryPane() is not null;
}
