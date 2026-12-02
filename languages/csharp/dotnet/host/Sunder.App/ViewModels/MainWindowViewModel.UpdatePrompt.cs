using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Sunder.App.ViewModels;

public partial class MainWindowViewModel
{
    public bool CanInstallAppUpdate => _appUpdatePrompt.CanInstallAppUpdate;

    public bool ShowUpdatePrompt => _appUpdatePrompt.ShowUpdatePrompt;

    public bool ShowAppUpdateButton => _appUpdatePrompt.ShowAppUpdateButton;

    public bool IsUpdateActionBusy => _appUpdatePrompt.IsUpdateActionBusy;

    public string UpdatePromptMessage => _appUpdatePrompt.UpdatePromptMessage;

    public string UpdatePromptStatus => _appUpdatePrompt.UpdatePromptStatus;

    [RelayCommand]
    private async Task InstallAvailableAppUpdateAsync()
    {
        if (!_disposed)
        {
            await _appUpdatePrompt.InstallAvailableUpdateAsync(_tasks.Token);
        }
    }

    [RelayCommand]
    private void DismissAppUpdatePrompt()
        => _appUpdatePrompt.DismissPrompt();

    [RelayCommand]
    private void ReopenAppUpdatePrompt()
        => _appUpdatePrompt.ReopenPrompt();

    private void AppUpdatePrompt_OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(e.PropertyName))
        {
            OnPropertyChanged(e.PropertyName);
        }
    }
}
