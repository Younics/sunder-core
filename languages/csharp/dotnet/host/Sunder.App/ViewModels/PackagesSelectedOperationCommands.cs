using Sunder.Registry.Contracts;

namespace Sunder.App.ViewModels;

internal sealed class PackagesSelectedOperationCommands(
    PackagesOperationCommandCoordinator operationCommands,
    PackageOperationPresentationViewModel operationState,
    Func<PackageWindowMode> getMode,
    Func<PackageCatalogItemViewModel?> getSelectedInstalledPackage,
    Func<RegistryPackageSearchItemViewModel?> getSelectedMarketplacePackage,
    Func<bool> hasBulkUpdates,
    Func<RegistryPackageUpdate?> getSelectedInstalledPackageUpdate,
    Action refreshPackageOperationState,
    Action<string> setStatusText)
{
    public async Task InstallPackageAsync()
    {
        await operationCommands.InstallFromDiskAsync();
    }

    public async Task EnableSelectedPackageAsync()
    {
        var selectedPackage = getSelectedInstalledPackage();
        var packageId = selectedPackage?.PackageId;
        if (string.IsNullOrWhiteSpace(packageId))
        {
            return;
        }

        await operationCommands.EnableInstalledPackageAsync(packageId, selectedPackage?.DisplayName ?? packageId);
    }

    public async Task DisableSelectedPackageAsync()
    {
        var selectedPackage = getSelectedInstalledPackage();
        var packageId = selectedPackage?.PackageId;
        if (string.IsNullOrWhiteSpace(packageId))
        {
            return;
        }

        await operationCommands.DisableInstalledPackageAsync(packageId, selectedPackage?.DisplayName ?? packageId);
    }

    public async Task UninstallSelectedPackageAsync()
    {
        var selectedPackage = getSelectedInstalledPackage();
        var packageId = selectedPackage?.PackageId;
        if (string.IsNullOrWhiteSpace(packageId))
        {
            return;
        }

        await operationCommands.UninstallPackageAsync(packageId, selectedPackage?.DisplayName ?? packageId);
    }

    public async Task UpdateSelectedInstalledPackageAsync()
    {
        var update = getSelectedInstalledPackageUpdate();
        if (update is null)
        {
            return;
        }

        await operationCommands.UpdateInstalledPackageAsync(update, getSelectedInstalledPackage()?.DisplayName ?? update.PackageId);
    }

    public async Task AdoptSelectedInstalledPackageSourceAsync()
    {
        var selectedPackage = getSelectedInstalledPackage();
        if (selectedPackage?.CanAdoptRegistrySource != true)
        {
            return;
        }

        await operationCommands.AdoptRegistrySourceAsync(
            selectedPackage.PackageId,
            selectedPackage.DisplayName);
    }

    public async Task UninstallSelectedMarketplacePackageAsync()
    {
        var selectedPackage = getSelectedMarketplacePackage();
        var packageId = selectedPackage?.PackageId;
        if (string.IsNullOrWhiteSpace(packageId))
        {
            return;
        }

        await operationCommands.UninstallPackageAsync(packageId, selectedPackage?.Name ?? packageId);
    }

    public async Task UpdateAllPackagesAsync()
    {
        if (!hasBulkUpdates())
        {
            return;
        }

        await operationCommands.UpdateAllPackagesAsync();
    }

    public void CancelSelectedPackageOperation()
    {
        var packageId = getMode() == PackageWindowMode.Marketplace
            ? getSelectedMarketplacePackage()?.PackageId
            : getSelectedInstalledPackage()?.PackageId;
        if (string.IsNullOrWhiteSpace(packageId))
        {
            return;
        }

        if (operationState.CancelActiveOperationForPackage(packageId))
        {
            refreshPackageOperationState();
            setStatusText($"Cancelling package operation for {packageId}...");
        }
    }
}
