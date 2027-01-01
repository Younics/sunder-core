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
    internal async Task ApplyPackageSnapshotAsync(
        RuntimePackageSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        await _installedPackageGate.WaitAsync(cancellationToken);
        try
        {
            if (_disposed
                || _latestPackageSnapshot is { } latest
                && latest.RuntimeInstanceId == snapshot.RuntimeInstanceId
                && latest.EventSequence >= snapshot.EventSequence)
            {
                return;
            }
            if (snapshot.BootstrapState == RuntimeBootstrapState.Ready
                && (_latestPackageSnapshot?.RuntimeInstanceId != snapshot.RuntimeInstanceId
                    || _latestPackageSnapshot.SessionGeneration != snapshot.SessionGeneration
                    || _latestPackageSnapshot.BootstrapState != RuntimeBootstrapState.Ready))
            {
                // A session snapshot does not include installed-only packages. Read the local
                // catalog before projecting rows so removed packages cannot be reselected.
                try
                {
                    await _installedPackages.Catalog.RefreshInstalledRecordsAsync(cancellationToken);
                    NotifyUpdateStateChanged();
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    AppSessionLog.WriteError("Could not refresh installed packages for the Packages window.", error);
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (_disposed) return;
            }
            _latestPackageSnapshot = snapshot;
            ApplyLatestSessionPackages();
            RebuildInstalledPackageList(
                Installed.SelectedPackage?.PackageId,
                updateSelection: IsInstalledMode);
            RefreshMarketplaceInstalledBadges();
        }
        finally
        {
            _installedPackageGate.Release();
        }
    }

    private async Task RefreshInstalledAsync(string? preferredPackageId = null, CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _tasks.Token);
        cancellationToken = lifetime.Token;
        await _installedPackageGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed)
            {
                return;
            }

            using var busy = Operations.EnterBusy();
            try
            {
                await _installedPackages.RefreshAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (_disposed)
                {
                    return;
                }

                ApplyLatestSessionPackages();
                NotifyUpdateStateChanged();
                Operations.StatusText = PackageOperationMessageFormatter.BuildInstalledStatusText(
                    null,
                    InstalledPackageCount,
                    ActivePackageCount,
                    DisabledPackageCount,
                    FailedPackageCount,
                    AvailableUpdateCount);
                RebuildInstalledPackageList(Installed.SelectedPackage?.PackageId ?? preferredPackageId, IsInstalledMode);
                RefreshMarketplaceInstalledBadges();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                if (!_disposed)
                {
                    Operations.ReportError(ex.Message);
                }
            }
        }
        finally
        {
            _installedPackageGate.Release();
        }
    }

    private Task RefreshMarketplaceAsync(CancellationToken cancellationToken = default)
        => SearchAndSelectMarketplaceAsync(null, false, cancellationToken);

    private async Task<RegistryPackageSearchItemViewModel?> SearchAndSelectMarketplaceAsync(
        string? preferredPackageId, bool exactMatchOnly, CancellationToken cancellationToken, string? requestedVersion = null)
    {
        if (_disposed)
        {
            return null;
        }

        using var lifetimeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _tasks.Token);
        cancellationToken = lifetimeCancellation.Token;
        cancellationToken.ThrowIfCancellationRequested();
        var searchVersion = ++_marketplaceSearchVersion;
        using var busy = Operations.EnterBusy();
        try
        {
            Operations.StatusText = "Searching marketplace...";
            var searchResult = await _marketplace.Catalog.SearchAsync(
                Marketplace.SearchText,
                SelectedMarketplaceSortOption?.Sort ?? RegistrySearchSort.Downloads,
                _installedPackages.Catalog,
                item => SelectMarketplacePackageAsync(item),
                cancellationToken,
                exactPackageId: exactMatchOnly ? preferredPackageId : null);
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed || !IsMarketplaceMode || searchVersion != _marketplaceSearchVersion)
            {
                foreach (var row in searchResult.Packages) row.Dispose();
                return null;
            }

            if (!searchResult.Success)
            {
                Operations.ReportError(searchResult.ErrorMessage ?? "Marketplace search failed.");
                return null;
            }

            var previous = Marketplace.SelectedPackage?.PackageId;
            ObserveSelectedMarketplacePackage(null);
            _marketplace.ReplacePackages(searchResult.Packages);
            _nextMarketplaceOffset = searchResult.Packages.Count;
            HasMoreMarketplacePackages = !exactMatchOnly && _nextMarketplaceOffset == PackagesMarketplaceCatalog.PageSize;
            var selected = _marketplace.ResolvePackageSelection(preferredPackageId ?? previous);
            if (exactMatchOnly)
            {
                if (!string.Equals(selected?.PackageId, preferredPackageId, StringComparison.Ordinal)) selected = null;
                _marketplace.KeepOnlyPackage(selected);
            }
            RefreshPackageOperationState();
            OnPropertyChanged(nameof(HasMarketplacePackages));
            OnPropertyChanged(nameof(ShowNoMarketplacePackages));

            if (selected is null)
            {
                ClearMarketplaceSelection();
                if (exactMatchOnly) Operations.ReportError($"Package '{preferredPackageId}' was not found in the Registry.");
                else Operations.StatusText = "No marketplace packages matched the search.";
                return null;
            }

            await SelectMarketplacePackageAsync(selected, cancellationToken, requestedVersion);
            if (!IsMarketplaceMode || searchVersion != _marketplaceSearchVersion || !ReferenceEquals(Marketplace.SelectedPackage, selected)
                || HasMarketplacePackageDetailsError) return null;
            Operations.StatusText = Marketplace.Packages.Count == 1 ? "1 package found." : $"{Marketplace.Packages.Count} packages found.";
            return selected;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!_disposed && searchVersion == _marketplaceSearchVersion)
            {
                Operations.ReportError(ex.Message);
            }
        }
        return null;
    }

    private async Task RefreshMarketplaceBadgesAsync(CancellationToken cancellationToken)
    {
        await _installedPackageGate.WaitAsync(cancellationToken);
        try
        {
            if (_disposed)
            {
                return;
            }
            await _installedPackages.Catalog.RefreshInstalledRecordsAsync(cancellationToken);
            if (_disposed) return;
            NotifyUpdateStateChanged();
            RebuildInstalledPackageList(Installed.SelectedPackage?.PackageId, IsInstalledMode);
            RefreshMarketplaceInstalledBadges();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            AppSessionLog.WriteError("Could not refresh installed Marketplace badges.", error);
        }
        finally
        {
            _installedPackageGate.Release();
        }
    }

    private void ApplyLatestSessionPackages()
    {
        if (_latestPackageSnapshot is { } snapshot)
        {
            _installedPackages.Catalog.ApplySessionPackages(snapshot.SessionPackages);
        }
    }

    private void RebuildInstalledPackageList(string? preferredPackageId = null, bool updateSelection = true)
    {
        var previous = Installed.SelectedPackage?.PackageId;
        _installedPackages.RebuildList(Installed.SearchText);
        RefreshPackageOperationState();
        NotifyListVisibilityChanged();
        NotifyPackageCountsChanged();

        var selectedItem = _installedPackages.ResolveSelection(preferredPackageId, previous);

        if (!updateSelection)
        {
            Installed.SelectedPackage = selectedItem;
            OnPropertyChanged(nameof(SelectedInstalledPackage));
            return;
        }

        if (selectedItem is null)
        {
            ClearInstalledSelection();
            return;
        }

        SelectInstalledPackage(selectedItem);
    }

    private void SelectInstalledPackage(PackageCatalogItemViewModel item)
    {
        if (!IsInstalledMode || !Installed.Packages.Contains(item)) return;
        if (Installed.SelectedPackage?.PackageId != item.PackageId) InstalledTabIndex = 0;
        item.EnsureIconLoaded();
        InvalidateMarketplaceSelectionLoad();
        foreach (var package in Installed.Packages)
        {
            package.IsSelected = ReferenceEquals(package, item);
        }

        Installed.SelectedPackage = item;
        OnPropertyChanged(nameof(SelectedInstalledPackage));
        ObserveSelectedMarketplacePackage(null);
        ObserveSelectedInstalledPackage(item);
        ApplySelectedPackageDetails(PackageSelectionDetails.FromInstalled(item));
        ApplySelectedPackageExecutionRuntimeState(item.PackageId);
        RefreshSelectedPackageOperationState();
        NotifyDetailsChanged();
        NotifyCommandStateChanged();
        if (IsInstalledMode) _tasks.Observe(LoadInstalledInformationAsync(item), "loading installed package information");
    }

    private void ClearInstalledSelection()
    {
        if (Installed.SelectedPackage is { } previous) previous.IsSelected = false;
        LocalDetails = null;
        _informationRequest.Invalidate();
        Information = PackageInformationViewModel.Unavailable();
        Platforms = PackagePlatformsViewModel.Unavailable();
        InvalidateMarketplaceSelectionLoad();
        Installed.SelectedPackage = null;
        OnPropertyChanged(nameof(SelectedInstalledPackage));
        ObserveSelectedMarketplacePackage(null);
        ObserveSelectedInstalledPackage(null);
        ApplySelectedPackageDetails(PackageSelectionDetails.NoInstalledMatch());
        ClearSelectedPackageExecutionRuntimeState();
        RefreshSelectedPackageOperationState();
        NotifyDetailsChanged();
        NotifyCommandStateChanged();
    }

    private async Task SelectMarketplacePackageAsync(RegistryPackageSearchItemViewModel item, CancellationToken cancellationToken = default,
        string? requestedVersion = null)
    {
        if (!IsMarketplaceMode || !Marketplace.Packages.Contains(item)) return;
        var samePackage = Marketplace.SelectedPackage?.PackageId == item.PackageId;
        Marketplace.HasExplicitVersionSelection = requestedVersion is not null || samePackage && Marketplace.HasExplicitVersionSelection;
        var selectedVersion = requestedVersion ?? (Marketplace.HasExplicitVersionSelection ? Marketplace.SelectedVersion?.Version : null);
        if (!samePackage) MarketplaceTabIndex = 0;
        item.EnsureIconLoaded();
        _informationSource = null;
        _informationRequest.Invalidate();
        Information = PackageInformationViewModel.Loading();
        Platforms = PackagePlatformsViewModel.Loading();
        cancellationToken.ThrowIfCancellationRequested();
        var selectionVersion = _marketplace.SelectionLoader.StartSelection();
        foreach (var package in Marketplace.Packages)
        {
            package.IsSelected = ReferenceEquals(package, item);
        }

        Marketplace.SelectedPackage = item;
        OnPropertyChanged(nameof(SelectedMarketplacePackage));
        ObserveSelectedInstalledPackage(null);
        ObserveSelectedMarketplacePackage(item);
        BeginMarketplacePackageDetailsLoad(item, selectionVersion);
        ClearWarnings();
        RefreshSelectedPackageOperationState();
        NotifyDetailsChanged();
        NotifyCommandStateChanged();

        try
        {
            Operations.StatusText = $"Loading {item.PackageId}...";
            var details = await _marketplace.SelectionLoader.LoadDetailsAsync(
                selectionVersion,
                item.PackageId,
                selectedVersion,
                SelectMarketplaceVersion,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (details is null)
            {
                return;
            }

            if (!IsCurrentMarketplaceSelection(item, selectionVersion))
            {
                return;
            }

            if (!details.Success)
            {
                CompleteMarketplacePackageDetailsLoad(details.ErrorMessage ?? "Package details failed to load.");
                Operations.StatusText = MarketplacePackageDetailsError;
                return;
            }

            if (!details.PackageFound || details.Package is null)
            {
                CompleteMarketplacePackageDetailsLoad($"Package '{item.PackageId}' was not found.");
                Operations.StatusText = MarketplacePackageDetailsError;
                return;
            }

            ApplySelectedPackageDetails(PackageSelectionDetails.FromMarketplaceDetails(item, details.Package));
            _marketplaceOverviewSummary = string.IsNullOrWhiteSpace(details.Profile?.ShortDescription)
                ? details.Package.Summary?.Trim() ?? string.Empty
                : details.Profile.ShortDescription.Trim();
            ApplyMarketplaceProfile(details.Profile);
            item.DeviceCompatibility = details.Package.DeviceCompatibility;
            item.Stats = details.Stats;
            ApplyMarketplaceAttributions(details.Creator, details.Maintainers);
            _marketplace.ReplaceVersions(details.Versions);
            var release = details.Package.SelectedRelease;
            var inspectedVersion = release?.Version ?? selectedVersion;
            ApplyMarketplaceVersionSelection(Marketplace.Versions.FirstOrDefault(version => version.Version == inspectedVersion), release);
            CompleteMarketplacePackageDetailsLoad();
            Operations.StatusText = $"Loaded {item.Name}.";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (IsCurrentMarketplaceSelection(item, selectionVersion))
            {
                CompleteMarketplacePackageDetailsLoad(ex.Message);
                Operations.StatusText = ex.Message;
            }
        }
    }

    private void BeginMarketplacePackageDetailsLoad(RegistryPackageSearchItemViewModel item, int selectionVersion)
    {
        CancelMarketplacePackageDetailsSpinnerDelay();
        ShowMarketplacePackageDetailsSpinner = false;
        _marketplaceOverviewSummary = string.Empty;
        Marketplace.SelectedVersion = null;
        OnPropertyChanged(nameof(SelectedMarketplaceVersion));
        _marketplace.ClearVersions();
        _marketplaceVersionDetailsRequest.Invalidate();
        Marketplace.SetRelease(null);
        ApplyMarketplaceProfile(null);
        ApplyMarketplaceAttributions(null, []);
        ApplySelectedPackageDetails(PackageSelectionDetails.FromMarketplaceLoading(item));
        SetMarketplacePackageDetailsState(PresentationOperationState.Running);
        QueueMarketplacePackageDetailsSpinner(item, selectionVersion);
        NotifyMarketplacePackageDetailsStateChanged();
    }

    private void CompleteMarketplacePackageDetailsLoad(string? errorMessage = null)
    {
        CancelMarketplacePackageDetailsSpinnerDelay();
        ShowMarketplacePackageDetailsSpinner = false;
        if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            SelectedPackageSummary = "Package details could not be loaded.";
            Information = PackageInformationViewModel.Unavailable();
            Platforms = PackagePlatformsViewModel.Unavailable();
        }

        SetMarketplacePackageDetailsState(string.IsNullOrWhiteSpace(errorMessage)
            ? PresentationOperationState.Succeeded
            : PresentationOperationState.Failed(errorMessage));
        NotifyMarketplacePackageDetailsStateChanged();
    }

    private void QueueMarketplacePackageDetailsSpinner(RegistryPackageSearchItemViewModel item, int selectionVersion)
    {
        var spinnerCancellation = CancellationTokenSource.CreateLinkedTokenSource(_tasks.Token);
        _marketplacePackageDetailsSpinnerCancellation = spinnerCancellation;
        _tasks.Observe(
            ShowMarketplacePackageDetailsSpinnerAfterDelayAsync(item, selectionVersion, spinnerCancellation),
            "delaying marketplace details spinner");
    }

    private async Task ShowMarketplacePackageDetailsSpinnerAfterDelayAsync(
        RegistryPackageSearchItemViewModel item,
        int selectionVersion,
        CancellationTokenSource spinnerCancellation)
    {
        try
        {
            await Task.Delay(_marketplaceDetailSpinnerDelay, spinnerCancellation.Token);
            if (IsCurrentMarketplaceSelection(item, selectionVersion)
                && IsMarketplacePackageDetailsLoading
                && !MarketplacePackageDetailsLoaded)
            {
                ShowMarketplacePackageDetailsSpinner = true;
                OnPropertyChanged(nameof(ShowMarketplacePackageDetailsLoading));
            }
        }
        catch (OperationCanceledException) when (spinnerCancellation.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_marketplacePackageDetailsSpinnerCancellation, spinnerCancellation))
            {
                _marketplacePackageDetailsSpinnerCancellation = null;
            }

            spinnerCancellation.Dispose();
        }
    }

    private void CancelMarketplacePackageDetailsSpinnerDelay()
    {
        var spinnerCancellation = _marketplacePackageDetailsSpinnerCancellation;
        if (spinnerCancellation is null)
        {
            return;
        }

        _marketplacePackageDetailsSpinnerCancellation = null;
        spinnerCancellation.Cancel();
    }

    private void SelectMarketplaceVersion(RegistryPackageVersionItemViewModel? item)
    {
        if (item is null || !Marketplace.Versions.Contains(item)) return;
        Marketplace.HasExplicitVersionSelection = true;
        ApplyMarketplaceVersionSelection(item, null);
    }

    private void ApplyMarketplaceVersionSelection(RegistryPackageVersionItemViewModel? item, RegistryPackageDeviceRelease? release)
    {
        if (!IsMarketplaceMode || item is not null && !Marketplace.Versions.Contains(item)) return;
        SelectedPackageSummary = _marketplaceOverviewSummary;
        _marketplaceVersionDetailsRequest.Invalidate();
        Marketplace.SetRelease(null);
        Information = item is null ? PackageInformationViewModel.Unavailable() : PackageInformationViewModel.Loading();
        Platforms = item is null ? PackagePlatformsViewModel.Unavailable() : PackagePlatformsViewModel.Loading();
        foreach (var version in Marketplace.Versions)
        {
            version.IsSelected = ReferenceEquals(version, item);
        }

        Marketplace.SelectedVersion = item;
        OnPropertyChanged(nameof(SelectedMarketplaceVersion));
        MarketplaceSelectedVersion = item?.Version ?? string.Empty;
        if (item is not null && Marketplace.SelectedPackage is { } selected)
        {
            if (release is not null) ApplyDeviceRelease(release);
            else _tasks.Observe(
                LoadSelectedMarketplaceVersionDetailsAsync(selected, item),
                "loading selected marketplace package version details");
        }

        ClearWarnings();
        if (release is { IsYanked: true })
        {
            AddWarningLine($"Version {release.Version} was yanked and cannot be selected for installation.");
        }

        if (!string.IsNullOrWhiteSpace(item?.DeprecatedMessage))
        {
            AddWarningLine($"Selected version is deprecated: {item.DeprecatedMessage}");
        }

        NotifyCommandStateChanged();
    }

    private void ApplyDeviceRelease(RegistryPackageDeviceRelease release)
    {
        Marketplace.SetRelease(release);
        Platforms = PackagePlatformsViewModel.Create(release.Platforms.Select(target => (target.Role, target.Rid)), release.Rid,
            release.Version, portableUi: release.Information?.HasPortableUi == true);
        Information = CreateDeviceInformation(release);
        SelectedPackageSummary = _marketplaceOverviewSummary.Length > 0 ? _marketplaceOverviewSummary : release.Summary?.Trim() ?? string.Empty;
    }

    private PackageInformationViewModel CreateDeviceInformation(RegistryPackageDeviceRelease release)
        => release.Information is null ? PackageInformationViewModel.Unavailable()
            : PackageInformationViewModel.Create(PackageInformationViewModel.FromRegistry(release.Information), release.Rid,
                ResolveDependencyState, NavigateToDependency, release.Platforms.Where(target => target.Rid == release.Rid).Select(target => target.Role));

    private async Task LoadSelectedMarketplaceVersionDetailsAsync(
        RegistryPackageSearchItemViewModel package,
        RegistryPackageVersionItemViewModel version)
    {
        using var request = _marketplaceVersionDetailsRequest.Start(_tasks.Token);
        try
        {
            var overview = await Marketplace.Catalog.LoadVersionDetailsAsync(
                package.PackageId,
                version.Version,
                request.Token);
            if (!request.IsCurrent
                || !ReferenceEquals(Marketplace.SelectedPackage, package)
                || !ReferenceEquals(Marketplace.SelectedVersion, version))
            {
                return;
            }

            if (overview is not null)
            {
                package.DeviceCompatibility = overview.DeviceCompatibility;
                var latest = overview.DeviceCompatibility?.LatestTagVersion;
                foreach (var row in Marketplace.Versions) row.IsLatest = row.Version == latest;
            }
            version.DeviceCompatibility = overview is null ? null : PackagesMarketplaceCatalog.VersionCompatibility(overview, version.Version);
            var details = overview?.SelectedRelease;
            if (details is null && overview is not null && version.DeviceCompatibility?.IsCompatible != true)
            {
                Information = PackageInformationViewModel.Unavailable();
                Platforms = PackagePlatformsViewModel.Unavailable();
            }
            else if (details is null
                || !string.Equals(details.PackageId, package.PackageId, StringComparison.Ordinal)
                || !string.Equals(details.Version, version.Version, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Registry details for '{package.PackageId}' version '{version.Version}' were unavailable or mismatched.");
            }
            else if (details.IsYanked)
            {
                Marketplace.Versions.Remove(version);
                ApplyMarketplaceVersionSelection(null, details);
            }
            else ApplyDeviceRelease(details);
            request.Complete();
            NotifyCommandStateChanged();
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            request.Fail(ex);
            if (request.IsCurrent
                && ReferenceEquals(Marketplace.SelectedPackage, package)
                && ReferenceEquals(Marketplace.SelectedVersion, version))
            {
                if (!Marketplace.VersionDetailsLoaded)
                {
                    Information = PackageInformationViewModel.Unavailable();
                    Platforms = PackagePlatformsViewModel.Unavailable();
                }
                AddWarningLine(ex.Message);
                NotifyCommandStateChanged();
            }
            AppSessionLog.WriteError(
                $"Failed to load marketplace compatibility details for package '{package.PackageId}' version '{version.Version}'.",
                ex);
        }
    }

    private void ClearMarketplaceSelection()
    {
        if (Marketplace.SelectedPackage is { } previous) previous.IsSelected = false;
        Information = PackageInformationViewModel.Unavailable();
        Platforms = PackagePlatformsViewModel.Unavailable();
        InvalidateMarketplaceSelectionLoad();
        Marketplace.SelectedPackage = null;
        OnPropertyChanged(nameof(SelectedMarketplacePackage));
        Marketplace.SelectedVersion = null;
        OnPropertyChanged(nameof(SelectedMarketplaceVersion));
        ObserveSelectedInstalledPackage(null);
        ObserveSelectedMarketplacePackage(null);
        _marketplace.ClearVersions();
        _marketplaceVersionDetailsRequest.Invalidate();
        Marketplace.SetRelease(null);
        ApplyMarketplaceProfile(null);
        ApplyMarketplaceAttributions(null, []);
        SetMarketplacePackageDetailsState(PresentationOperationState.Idle);
        ShowMarketplacePackageDetailsSpinner = false;
        ApplySelectedPackageDetails(PackageSelectionDetails.NoMarketplaceMatch());
        ClearWarnings();
        RefreshSelectedPackageOperationState();
        NotifyMarketplacePackageDetailsStateChanged();
        NotifyDetailsChanged();
        NotifyCommandStateChanged();
    }

    private void QueueMarketplaceSearch(TimeSpan? delay = null)
    {
        ++_marketplaceSearchVersion;
        HasMoreMarketplacePackages = false;
        _marketplaceSearchScheduler.Queue(delay);
    }

    private void SetMarketplacePackageDetailsState(PresentationOperationState state)
    {
        if (_marketplacePackageDetailsState == state)
        {
            return;
        }

        _marketplacePackageDetailsState = state;
        OnPropertyChanged(nameof(IsMarketplacePackageDetailsLoading));
        OnPropertyChanged(nameof(MarketplacePackageDetailsLoaded));
        OnPropertyChanged(nameof(MarketplacePackageDetailsError));
    }

}
