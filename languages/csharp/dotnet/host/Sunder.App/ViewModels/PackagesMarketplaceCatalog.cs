using Sunder.App.Services;
using Sunder.Registry.Contracts;

namespace Sunder.App.ViewModels;

internal sealed class PackagesMarketplaceCatalog(
    PackageRegistryClientProvider registryClientProvider,
    RemoteImageService? remoteImageService)
{
    internal const int PageSize = 30;
    private readonly Dictionary<(Uri Origin, string Id, string? Version), (DateTimeOffset Expires, RegistryPackageDetails Package)> _overviews = [];

    internal void InvalidateOverviews()
    {
        lock (_overviews) _overviews.Clear();
    }

    public async Task<PackagesMarketplaceSearchResult> SearchAsync(
        string searchText,
        RegistrySearchSort sort,
        PackagesInstalledCatalog installedCatalog,
        Func<RegistryPackageSearchItemViewModel, Task> selectPackageAsync,
        CancellationToken cancellationToken,
        int skip = 0,
        string? exactPackageId = null)
    {
        if (!registryClientProvider.TryCreate(out var registryClient, out var errorMessage))
        {
            return PackagesMarketplaceSearchResult.Failed(errorMessage ?? "Enter a valid HTTP or HTTPS registry URL.");
        }

        using (registryClient)
        {
            var query = string.IsNullOrWhiteSpace(searchText) ? null : searchText.Trim();
            var packages = await registryClient.SearchAsync(query, skip, PageSize, sort, cancellationToken);
            // An exact link can point past a full page of higher-ranked matches.
            if (exactPackageId is not null && packages.Count == PageSize && !packages.Any(item => item.PackageId == exactPackageId))
            {
                var linked = await LoadOverviewAsync(registryClient, exactPackageId, null, cancellationToken);
                if (linked is not null)
                {
                    packages = [new RegistryPackageSummary(linked.PackageId, linked.Name, linked.Summary, linked.LatestVersion,
                        linked.IconUrl, linked.Versions.Any(row => row.Version == linked.LatestVersion && row.IsYanked),
                        linked.CreatedAtUtc, linked.UpdatedAtUtc, linked.Stats, linked.Creator) { DeviceCompatibility = linked.DeviceCompatibility }];
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            lock (_overviews)
            {
                foreach (var package in packages)
                    InvalidateChangedAssessment(registryClient.RegistryUrl, package.PackageId, package.DeviceCompatibility);
            }
            var packageItems = MarketplacePackageSearchProjector.Build(
                packages,
                installedCatalog.InstalledPackages,
                installedCatalog.AvailableUpdates,
                selectPackageAsync,
                registryClient.RegistryUrl,
                remoteImageService);
            return PackagesMarketplaceSearchResult.Succeeded(packageItems);
        }
    }

    public async Task<PackagesMarketplaceDetailsResult> LoadDetailsAsync(
        string packageId,
        string? version,
        Action<RegistryPackageVersionItemViewModel> selectVersion,
        CancellationToken cancellationToken)
    {
        if (!registryClientProvider.TryCreate(out var registryClient, out var errorMessage))
        {
            return PackagesMarketplaceDetailsResult.Failed(errorMessage ?? "Enter a valid HTTP or HTTPS registry URL.");
        }

        using (registryClient)
        {
            var package = await LoadOverviewAsync(registryClient, packageId, version, cancellationToken).ConfigureAwait(false);
            IEnumerable<RegistryPackageVersionSummary> history = package?.Versions ?? [];
            if (package?.SelectedRelease is { } selected)
            {
                // The selected release can fall outside the Registry's bounded version history.
                history = history.Where(row => row.Version != selected.Version).Append(
                    new(selected.Version, selected.IsYanked, selected.DeprecatedMessage, selected.PublishedAtUtc)
                    { DeviceCompatibility = VersionCompatibility(package, selected.Version) });
            }
            var versions = history
                .Where(version => !version.IsYanked)
                .OrderByDescending(version => version.Version, RegistryPackageVersionOrdering.Comparer)
                .Select(version => new RegistryPackageVersionItemViewModel(version, selectVersion, package?.DeviceCompatibility?.LatestTagVersion))
                .ToArray();
            return PackagesMarketplaceDetailsResult.Succeeded(package, versions);
        }
    }

    public async Task<RegistryPackageDetails?> LoadVersionDetailsAsync(
        string packageId,
        string version,
        CancellationToken cancellationToken)
    {
        if (!registryClientProvider.TryCreate(out var registryClient, out _))
        {
            return null;
        }

        using (registryClient)
        {
            return await LoadOverviewAsync(registryClient, packageId, version, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<RegistryPackageDetails?> LoadOverviewAsync(IRegistryPackageBrowseClient client, string id, string? version, CancellationToken token)
    {
        var rid = AppPackageTargetEnvironment.CurrentRid;
        var key = (client.RegistryUrl, id, version);
        lock (_overviews)
        {
            if (_overviews.TryGetValue(key, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
                return cached.Package;
        }
        var overview = await client.GetPackageOverviewAsync(id, version, rid, token).ConfigureAwait(false);
        // Older Hubs return 404 for the whole overview if the selected historical release is unreadable.
        var package = overview ?? await client.GetPackageAsync(id, token).ConfigureAwait(false);
        if (package is null) return null;
        var device = package.DeviceCompatibility;
        var expected = version ?? (device is null ? package.LatestVersion ?? package.Versions.FirstOrDefault()?.Version : device.RecommendedVersion);
        var inHistory = package.Versions.Any(row => row.Version == expected);
        if (overview is null && (device is not null || version is not null && !inHistory)) return null;
        var release = package.SelectedRelease;
        if (overview is not null && device is null && expected is not null && release is null)
        {
            // Registries predating device overviews ignore the rid query. Keep both reads in the same selection.
            var details = await client.GetVersionAsync(id, expected, token).ConfigureAwait(false);
            if (details is not null) release = RegistryPackageDeviceRelease.From(details, rid);
        }
        var status = expected is null ? null : VersionCompatibility(package, expected);
        var missingAssessment = device is not null && expected is not null && status is null;
        var missingRelease = release is null && (status?.IsCompatible == true || device is null && expected is not null && !inHistory);
        if (package.PackageId != id || missingAssessment || missingRelease
            || release is not null && (release.PackageId != id || release.Version != expected || release.Rid != rid))
            throw new InvalidDataException($"Registry details for '{id}' version '{expected}' were unavailable or mismatched.");
        package = package with { SelectedRelease = release };
        lock (_overviews)
        {
            token.ThrowIfCancellationRequested();
            InvalidateChangedAssessment(client.RegistryUrl, id, device);
            _overviews[key] = (DateTimeOffset.UtcNow.AddMinutes(2), package);
            while (_overviews.Count > 32) _overviews.Remove(_overviews.MinBy(entry => entry.Value.Expires).Key);
        }
        return package;
    }

    private void InvalidateChangedAssessment(Uri origin, string id, RegistryPackageDeviceCompatibility? device)
    {
        var stale = _overviews.Where(entry => entry.Key.Origin == origin && entry.Key.Id == id
            && entry.Value.Package.DeviceCompatibility != device).Select(entry => entry.Key).ToArray();
        foreach (var key in stale) _overviews.Remove(key);
    }

    internal static RegistryPackageVersionCompatibility? VersionCompatibility(RegistryPackageDetails package, string version)
        => package.DeviceCompatibility is not { } device ? null
            : package.Versions.FirstOrDefault(row => row.Version == version)?.DeviceCompatibility
                ?? (device.RecommendedVersion == version ? new(true) : null);
}

internal sealed record PackagesMarketplaceSearchResult(
    bool Success,
    IReadOnlyList<RegistryPackageSearchItemViewModel> Packages,
    string? ErrorMessage)
{
    public static PackagesMarketplaceSearchResult Succeeded(IReadOnlyList<RegistryPackageSearchItemViewModel> packages)
        => new(true, packages, null);

    public static PackagesMarketplaceSearchResult Failed(string errorMessage)
        => new(false, [], errorMessage);
}

internal sealed record PackagesMarketplaceDetailsResult(
    bool Success,
    RegistryPackageDetails? Package,
    RegistryPackageProfile? Profile,
    RegistryPackageStats? Stats,
    RegistryUserAttribution? Creator,
    IReadOnlyList<RegistryUserAttribution> Maintainers,
    IReadOnlyList<RegistryPackageVersionItemViewModel> Versions,
    bool PackageFound,
    string? ErrorMessage)
{
    public static PackagesMarketplaceDetailsResult Succeeded(
        RegistryPackageDetails? package,
        IReadOnlyList<RegistryPackageVersionItemViewModel> versions,
        bool packageFound)
        => new(true, package, package?.Profile, package?.Stats, package?.Creator, package?.Maintainers ?? [], versions, packageFound, null);

    public static PackagesMarketplaceDetailsResult Succeeded(
        RegistryPackageDetails? package,
        IReadOnlyList<RegistryPackageVersionItemViewModel> versions)
        => Succeeded(package, versions, package is not null);

    public static PackagesMarketplaceDetailsResult Failed(string errorMessage)
        => new(false, null, null, null, null, [], [], false, errorMessage);
}
