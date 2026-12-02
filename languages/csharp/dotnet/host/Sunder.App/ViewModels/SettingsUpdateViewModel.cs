using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Sunder.App.Services;

namespace Sunder.App.ViewModels;

public sealed partial class SettingsUpdateViewModel : ViewModelBase
{
    private readonly SettingsUpdateCoordinator _coordinator;

    internal SettingsUpdateViewModel(SettingsUpdateCoordinator coordinator)
    {
        _coordinator = coordinator;
    }

    [ObservableProperty]
    private bool _downloadUpdatesAutomatically;

    [ObservableProperty]
    private string _checkIntervalMinutesText = AppUpdateSettings.DefaultCheckIntervalMinutes.ToString(CultureInfo.InvariantCulture);

    [ObservableProperty]
    private string _currentVersionText = "Unknown";

    [ObservableProperty]
    private string _sourceText = "Not configured";

    [ObservableProperty]
    private string _statusText = "Open this section to check app update status.";

    [ObservableProperty]
    private bool _canCheckForAppUpdates;

    internal void LoadSettings()
    {
        ApplyState(_coordinator.LoadSettings());
    }

    internal async Task<string?> CheckForUpdatesAsync()
    {
        StatusText = "Checking GitHub Releases for app updates...";
        CanCheckForAppUpdates = false;
        try
        {
            var result = await _coordinator.CheckForUpdatesAsync();
            if (result.State is not null)
            {
                ApplyState(result.State);
            }

            StatusText = result.UpdateStatusText;
            return string.IsNullOrWhiteSpace(result.StatusText) ? null : result.StatusText;
        }
        finally
        {
            CanCheckForAppUpdates = _coordinator.CanCheckForUpdates();
        }
    }

    internal async Task<SettingsUpdateSaveResult> SaveSettingsAsync()
    {
        if (!int.TryParse(CheckIntervalMinutesText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes)
            || minutes is < 1 or > AppUpdateSettings.MaxCheckIntervalMinutes)
            return new(false, $"Enter a check interval from 1 to {AppUpdateSettings.MaxCheckIntervalMinutes} minutes.");
        return await _coordinator.SaveSettingsAsync(DownloadUpdatesAutomatically, minutes);
    }

    private void ApplyState(SettingsUpdateState state)
    {
        if (state.Preferences is { } preferences)
        {
            DownloadUpdatesAutomatically = preferences.DownloadUpdatesAutomatically;
            CheckIntervalMinutesText = preferences.CheckIntervalMinutes.ToString(CultureInfo.InvariantCulture);
        }

        CurrentVersionText = state.CurrentVersionText;
        SourceText = state.SourceText;
        StatusText = state.StatusText;
        CanCheckForAppUpdates = state.CanCheckForUpdates;
    }
}
