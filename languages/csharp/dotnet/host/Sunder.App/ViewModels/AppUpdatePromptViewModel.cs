using CommunityToolkit.Mvvm.ComponentModel;
using Sunder.App.Services;

namespace Sunder.App.ViewModels;

internal sealed partial class AppUpdatePromptViewModel : ViewModelBase, IDisposable
{
    private readonly SunderUpdateService _updateService;
    private readonly Action<Action> _runOnUiThread;
    private readonly LatestAsyncRequest _request = new();
    private SunderUpdateInfo? _availableAppUpdate;
    private bool _disposed;

    public AppUpdatePromptViewModel(SunderUpdateService updateService, Action<Action> runOnUiThread)
    {
        _updateService = updateService;
        _runOnUiThread = runOnUiThread;
        _updateService.AvailableUpdateChanged += OnAvailableUpdateChanged;
        RefreshAvailableUpdate();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInstallAppUpdate))]
    private bool _showUpdatePrompt;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInstallAppUpdate))]
    private bool _isUpdateActionBusy;

    [ObservableProperty]
    private string _updatePromptMessage = string.Empty;

    [ObservableProperty]
    private string _updatePromptStatus = string.Empty;

    public bool CanInstallAppUpdate => ShowUpdatePrompt && !IsUpdateActionBusy;

    public bool ShowAppUpdateButton => _availableAppUpdate is not null && !ShowUpdatePrompt;

    private void OnAvailableUpdateChanged() => _runOnUiThread(RefreshAvailableUpdate);

    private void RefreshAvailableUpdate()
    {
        var update = _updateService.AvailableUpdate;
        if (_disposed || IsUpdateActionBusy || update?.Version == _availableAppUpdate?.Version) return;
        _availableAppUpdate = update;
        var open = false;
        if (update is not null)
        {
            UpdatePromptMessage = $"A new version of Sunder ({update.Version}) is now available to install.";
            UpdatePromptStatus = "Install now or return to this update from the toolbar.";
            try
            {
                open = _updateService.TryRecordPrompt(update.Version);
            }
            catch (Exception ex)
            {
                AppSessionLog.WriteError("Failed to remember the Sunder update prompt.", ex);
            }
        }
        SetPromptVisible(open);
    }

    public async Task InstallAvailableUpdateAsync(CancellationToken cancellationToken)
    {
        if (_availableAppUpdate is null || !CanInstallAppUpdate)
        {
            return;
        }

        using var request = _request.Start(cancellationToken);
        IsUpdateActionBusy = true;
        UpdatePromptStatus = "Downloading update...";
        try
        {
            await _updateService.DownloadUpdateAndRestartAsync(
                _availableAppUpdate,
                progress => _runOnUiThread(() =>
                {
                    if (request.IsCurrent && IsUpdateActionBusy)
                        UpdatePromptStatus = $"Downloading update... {progress}%";
                }),
                request.Token);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppSessionLog.WriteError("Failed to install Sunder app update.", ex);
            if (request.IsCurrent)
            {
                UpdatePromptStatus = $"Update failed: {ex.Message}";
                IsUpdateActionBusy = false;
                RefreshAvailableUpdate();
            }
        }
    }

    public void DismissPrompt()
    {
        if (!IsUpdateActionBusy) SetPromptVisible(false);
    }

    public void ReopenPrompt()
    {
        if (ShowAppUpdateButton) SetPromptVisible(true);
    }

    private void SetPromptVisible(bool open)
    {
        ShowUpdatePrompt = open;
        OnPropertyChanged(nameof(ShowAppUpdateButton));
    }

    public void Dispose()
    {
        _disposed = true;
        _updateService.AvailableUpdateChanged -= OnAvailableUpdateChanged;
        _request.Dispose();
    }
}
