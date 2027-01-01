using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.App.Models;
using Sunder.App.Services;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Abstractions;

namespace Sunder.App.ViewModels;

public sealed partial class PackagesWindowViewModel
{
    private bool _localManagement;

    internal void StartWithInstalledPackages()
    {
        _localManagement = true;
        Mode = PackageWindowMode.Installed;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed)
        {
            return;
        }

        if (!_localManagement || IsMarketplaceMode) _updateChecks?.CheckOnOpen();
        if (IsMarketplaceMode)
        {
            var search = Marketplace.Packages.Count == 0 ? RefreshMarketplaceAsync(cancellationToken) : Task.CompletedTask;
            await Task.WhenAll(search, RefreshMarketplaceBadgesAsync(cancellationToken));
        }
        else if (_installedPackages.IsEmpty || _installedPackages.IsDirty)
        {
            await RefreshInstalledAsync(_viewHost?.RecoveringPackageIds.FirstOrDefault(), cancellationToken);
        }
    }

    public async Task ApplyLaunchRequestAsync(AppLaunchRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Kind is not (AppLaunchRequestKind.PackageDetails or AppLaunchRequestKind.PackageInstall)
            || string.IsNullOrWhiteSpace(request.PackageId))
        {
            return;
        }

        ClearWarnings();
        if (request.Kind == AppLaunchRequestKind.PackageInstall &&
            (request.RegistryUrl is null || !Sunder.Sdk.Packaging.SemanticVersion.TryParse(request.PackageVersion, out _)))
        {
            Operations.ReportError("An installation review requires an exact version and Hub.");
            return;
        }
        if (request.RegistryUrl is not null)
        {
            RegistryUrlText = request.RegistryUrl.ToString();
        }

        Mode = PackageWindowMode.Marketplace;
        Marketplace.SearchText = request.PackageId;
        ApplySearchTextForCurrentMode();
        CancelQueuedMarketplaceSearch();
        if (request.Kind == AppLaunchRequestKind.PackageInstall)
            await RefreshMarketplaceBadgesAsync(cancellationToken);
        var selectedPackage = await SearchAndSelectMarketplaceAsync(request.PackageId, true, cancellationToken, request.PackageVersion);
        if (selectedPackage is null) return;
        if (request.Kind == AppLaunchRequestKind.PackageDetails)
        {
            Operations.StatusText = $"Loaded {selectedPackage.PackageId}.";
            return;
        }

        if (!SelectedReleaseAvailable || Marketplace.SelectedVersion is not { } release || release.Version != request.PackageVersion
            || IsSelectedMarketplacePackageInstalled && SelectedManagedPackage is null
            || !TryResolveRegistryUrl(out var origin) || origin != request.RegistryUrl)
        {
            Operations.ReportError($"Cannot install {request.PackageId} {request.PackageVersion} from {request.RegistryUrl} on this device.");
            return;
        }
        var followLatest = release.FollowLatest && SelectedManagedPackage?.Provenance.VersionPolicy != InstalledPackageVersionPolicy.ExplicitVersion;
        if (SelectedReleaseInstalled && SelectedManagedPackage is { Provenance: var source }
            && (followLatest ? source.RequestedTag == "latest" : source.RequestedVersion == release.Version))
        {
            Operations.StatusText = "No changes needed.";
            return;
        }
        using var review = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _tasks.Token);
        await _operationCommands.InstallMarketplacePackageAsync(selectedPackage.PackageId, selectedPackage.Name, release.Version,
            origin, review.Token, tag: followLatest ? "latest" : null, allowDowngrade: SelectedReleaseDirection < 0);
    }

    [RelayCommand]
    private async Task ShowMarketplaceAsync()
    {
        if (Mode == PackageWindowMode.Marketplace)
        {
            return;
        }

        Mode = PackageWindowMode.Marketplace;
        ApplySearchTextForCurrentMode();
        ClearWarnings();
        if (_localManagement) _updateChecks?.CheckOnOpen();
        if (Marketplace.Packages.Count == 0)
        {
            await RefreshMarketplaceAsync();
            return;
        }

        var selected = _marketplace.ResolvePackageSelection(Marketplace.SelectedPackage?.PackageId);
        if (selected is not null)
        {
            await SelectMarketplacePackageAsync(selected);
        }
    }

    [RelayCommand]
    private async Task ShowInstalledAsync()
    {
        if (Mode == PackageWindowMode.Installed)
        {
            return;
        }

        Mode = PackageWindowMode.Installed;
        ApplySearchTextForCurrentMode();
        ClearWarnings();
        if (_installedPackages.IsDirty || Installed.Packages.Count == 0)
        {
            await RefreshInstalledAsync(Installed.SelectedPackage?.PackageId);
            return;
        }

        RebuildInstalledPackageList(Installed.SelectedPackage?.PackageId);
    }

    private void ApplySearchTextForCurrentMode()
    {
        var value = IsMarketplaceMode ? Marketplace.SearchText : Installed.SearchText;
        if (string.Equals(SearchText, value, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(HasSearchText));
            return;
        }

        _isApplyingModeSearchText = true;
        try
        {
            SearchText = value;
        }
        finally
        {
            _isApplyingModeSearchText = false;
        }

        OnPropertyChanged(nameof(HasSearchText));
    }

    [RelayCommand]
    private async Task SearchMarketplaceAsync()
    {
        Mode = PackageWindowMode.Marketplace;
        ApplySearchTextForCurrentMode();
        CancelQueuedMarketplaceSearch();
        await RefreshMarketplaceAsync();
    }

    [RelayCommand]
    private void ClearSearch()
    {
        if (!string.IsNullOrEmpty(SearchText))
        {
            SearchText = string.Empty;
            return;
        }

        if (IsInstalledMode)
        {
            RebuildInstalledPackageList(Installed.SelectedPackage?.PackageId);
            return;
        }

        if (IsMarketplaceMode)
        {
            QueueMarketplaceSearch(TimeSpan.Zero);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task RefreshAsync()
    {
        _updateChecks?.CheckOnOpen();
        if (IsMarketplaceMode)
        {
            CancelQueuedMarketplaceSearch();
            _marketplace.Catalog.InvalidateOverviews();
            await Task.WhenAll(RefreshMarketplaceAsync(), RefreshMarketplaceBadgesAsync(_tasks.Token));
            return;
        }

        await RefreshInstalledAsync(Installed.SelectedPackage?.PackageId);
    }

    [RelayCommand]
    private async Task LoadMoreMarketplaceAsync()
    {
        if (!IsMarketplaceMode || !HasMoreMarketplacePackages) return;
        var generation = _marketplaceSearchVersion;
        Operations.ShowStatusError = false;
        try
        {
            var page = await _marketplace.Catalog.SearchAsync(Marketplace.SearchText,
                SelectedMarketplaceSortOption?.Sort ?? RegistrySearchSort.Downloads, _installedPackages.Catalog,
                item => SelectMarketplacePackageAsync(item), _tasks.Token, _nextMarketplaceOffset);
            if (_disposed || !IsMarketplaceMode || generation != _marketplaceSearchVersion)
            {
                foreach (var row in page.Packages) row.Dispose();
                return;
            }
            if (!page.Success) { Operations.ReportError(page.ErrorMessage ?? "Marketplace search failed."); return; }
            var ids = Marketplace.Packages.Select(row => row.PackageId).ToHashSet(StringComparer.Ordinal);
            foreach (var row in page.Packages)
            {
                if (ids.Add(row.PackageId)) Marketplace.Packages.Add(row);
                else row.Dispose();
            }
            _nextMarketplaceOffset += page.Packages.Count;
            HasMoreMarketplacePackages = page.Packages.Count == PackagesMarketplaceCatalog.PageSize;
            RefreshMarketplaceInstalledBadges();
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception error) { if (generation == _marketplaceSearchVersion) Operations.ReportError(error.Message); }
    }

    [RelayCommand(CanExecute = nameof(CanInstallPackage))]
    private async Task InstallPackageAsync()
        => await _selectedOperationCommands.InstallPackageAsync();

    [RelayCommand(CanExecute = nameof(CanEnableSelectedPackage))]
    private async Task EnableSelectedPackageAsync()
        => await _selectedOperationCommands.EnableSelectedPackageAsync();

    [RelayCommand(CanExecute = nameof(CanDisableSelectedPackage))]
    private async Task DisableSelectedPackageAsync()
        => await _selectedOperationCommands.DisableSelectedPackageAsync();

    [RelayCommand(CanExecute = nameof(CanUninstallSelectedPackage))]
    private async Task UninstallSelectedPackageAsync()
        => await _selectedOperationCommands.UninstallSelectedPackageAsync();

    [RelayCommand(CanExecute = nameof(CanInstallSelectedMarketplacePackage))]
    private Task InstallSelectedMarketplacePackageAsync()
        => CanInstallSelectedMarketplacePackage ? ApplySelectedMarketplaceReleaseAsync() : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanUpdateSelectedInstalledPackage))]
    private async Task UpdateSelectedInstalledPackageAsync()
        => await _selectedOperationCommands.UpdateSelectedInstalledPackageAsync();

    [RelayCommand(CanExecute = nameof(CanAdoptSelectedInstalledPackageSource))]
    private async Task AdoptSelectedInstalledPackageSourceAsync()
        => await _selectedOperationCommands.AdoptSelectedInstalledPackageSourceAsync();

    [RelayCommand(CanExecute = nameof(CanUpdateSelectedMarketplacePackage))]
    private Task UpdateSelectedMarketplacePackageAsync()
    {
        if (!CanUpdateSelectedMarketplacePackage || SelectedMarketplacePackage is not { } selected)
            return Task.CompletedTask;
        return SelectedMarketplaceUpdate is { } update
            ? _operationCommands.UpdateInstalledPackageAsync(update, selected.Name)
            : ApplySelectedMarketplaceReleaseAsync();
    }

    private Task ApplySelectedMarketplaceReleaseAsync()
    {
        if (SelectedMarketplacePackage is not { } package || SelectedMarketplaceVersion is not { } release || !TryResolveRegistryUrl(out var origin))
            return Task.CompletedTask;
        var source = SelectedManagedPackage?.Provenance;
        var tag = source?.VersionPolicy switch
        {
            InstalledPackageVersionPolicy.ExplicitVersion => null,
            _ when Marketplace.HasExplicitVersionSelection => release.FollowLatest ? "latest" : null,
            InstalledPackageVersionPolicy.FollowTag => source.RequestedTag,
            _ => "latest",
        };
        return _operationCommands.InstallMarketplacePackageAsync(package.PackageId, package.Name, release.Version, origin, _tasks.Token,
            tag, allowDowngrade: SelectedReleaseDirection < 0);
    }

    [RelayCommand(CanExecute = nameof(CanUninstallSelectedMarketplacePackage))]
    private async Task UninstallSelectedMarketplacePackageAsync()
        => await _selectedOperationCommands.UninstallSelectedMarketplacePackageAsync();

    [RelayCommand(CanExecute = nameof(CanUpdateAllPackages))]
    private async Task UpdateAllPackagesAsync()
        => await _selectedOperationCommands.UpdateAllPackagesAsync();

    [RelayCommand(CanExecute = nameof(CanRepairExecutionRuntime))]
    private async Task RepairExecutionRuntimeAsync(PackageExecutionRuntimeStatusViewModel? runtime)
    {
        if (runtime is null || !CanRepairExecutionRuntime(runtime))
        {
            return;
        }

        var cancellationToken = _tasks.Token;
        using var busy = Operations.EnterBusy();
        try
        {
            Operations.StatusText = $"Checking the impact of repairing {runtime.Title}...";
            var impact = await _runtimeApiClient.GetExecutionRuntimeImpactAsync(
                runtime.Identity,
                cancellationToken);
            if (impact.PackageReferenceCount > 1
                && (_confirmSharedRuntimeRepair is null
                    || !await _confirmSharedRuntimeRepair(runtime, impact, cancellationToken)))
            {
                Operations.StatusText = "Execution runtime repair cancelled.";
                return;
            }

            Operations.StatusText = $"Repairing {runtime.Title} for {runtime.Identity.Rid}...";
            var result = await _runtimeApiClient.RepairExecutionRuntimeAsync(
                runtime.Identity,
                impact,
                cancellationToken);
            Operations.StatusText = result.Message;
            if (result.Runtime is not null || result.Success)
            {
                await _installedPackages.RefreshExecutionRuntimesAsync(cancellationToken);
                if (Installed.SelectedPackage is { } selected)
                {
                    ApplySelectedPackageExecutionRuntimeState(selected.PackageId);
                }
            }
            if (!result.Success)
            {
                AddWarningLine(result.Message);
                return;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Operations.StatusText = ex.Message;
            AddWarningLine(ex.Message);
        }
        finally
        {
            NotifyCommandStateChanged();
        }
    }

    [RelayCommand]
    private void CancelSelectedPackageOperation()
        => _selectedOperationCommands.CancelSelectedPackageOperation();

    [RelayCommand(CanExecute = nameof(CanToggleSelectedMarketplacePackageStar))]
    private async Task ToggleSelectedMarketplacePackageStarAsync()
    {
        if (_disposed)
        {
            return;
        }

        var selectedPackage = SelectedMarketplacePackage;
        if (selectedPackage is null)
        {
            return;
        }

        if (!TryResolveRegistryUrl(out var registryUrl))
        {
            return;
        }

        var cancellationToken = _tasks.Token;
        using var busy = Operations.EnterBusy();
        try
        {
            var result = SelectedMarketplacePackageIsStarred
                ? await _runtimeApiClient.SetRegistryPackageStarAsync(new RuntimeRegistryStarRequest(registryUrl.AbsoluteUri, selectedPackage.PackageId, false), cancellationToken)
                : await _runtimeApiClient.SetRegistryPackageStarAsync(new RuntimeRegistryStarRequest(registryUrl.AbsoluteUri, selectedPackage.PackageId, true), cancellationToken);
            if (_disposed)
            {
                return;
            }
            if (!result.Success)
            {
                Operations.ReportError(result.Forbidden
                    ? "Sign in to the Registry before starring a package."
                    : result.Errors.FirstOrDefault() ?? "Registry package star update failed.");
                return;
            }

            selectedPackage.Stats = result.Stats;
            _marketplace.Catalog.InvalidateOverviews();
            Operations.StatusText = result.Message ?? "Updated package star.";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Operations.ReportError(ex.Message);
        }
        finally
        {
            if (!_disposed)
            {
                NotifyDetailsChanged();
                NotifyCommandStateChanged();
            }
        }
    }

}
