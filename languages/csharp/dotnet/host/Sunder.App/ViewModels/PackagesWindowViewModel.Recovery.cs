using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.App.Services;

namespace Sunder.App.ViewModels;

public sealed partial class PackagesWindowViewModel
{
    private PackageViewHostService? _viewHost;
    private Action? _restart;

    [ObservableProperty] private string? _packageRecoveryMessage;
    [ObservableProperty] private bool _showPackageRecoveryRestart;
    [ObservableProperty] private bool _selectedPackageNeedsRestart;

    internal void SetPackageRecovery(PackageViewHostService host, Action restart)
    {
        _viewHost = host;
        _restart = restart;
        if (host.RecoveringPackageIds.Count > 0) Mode = PackageWindowMode.Installed;
        RefreshPackageRecovery();
    }

    internal void RefreshPackageRecovery()
    {
        if (_viewHost is null) return;
        var pending = _viewHost.Recovery?.PendingIds ?? [];
        var ids = pending.Length > 0 ? pending : _viewHost.RecoveringPackageIds;
        ShowPackageRecoveryRestart = pending.Length > 0;
        SelectedPackageNeedsRestart = GetSelectedPackageOperationPackageId() is { } selected && pending.Contains(selected);
        var names = string.Join(", ", ids.Select(id => GetInstalledPackage(id)?.Name ?? id));
        PackageRecoveryMessage = ids.Count == 0 ? null : ShowPackageRecoveryRestart
            ? $"{names} couldn’t close. No package changes were applied. Restart Sunder without the affected views, then retry the change."
            : $"Views paused for this session: {names}. You can update or uninstall these packages now. Restart normally to restore their views.";
        RestartForPackageRecoveryCommand.NotifyCanExecuteChanged();
    }

    private bool CanRestartForPackageRecovery => ShowPackageRecoveryRestart && !Operations.HasActivePackageStoreOperation;

    [RelayCommand(CanExecute = nameof(CanRestartForPackageRecovery))]
    private void RestartForPackageRecovery() => _restart?.Invoke();
}
