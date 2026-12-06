using Sunder.Registry.Contracts;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Hosting;

public static class PackageUpdateDiscovery
{
    public static IReadOnlyList<RegistryPackageUpdateObservation> Validate(this RegistryDiscoverPackageUpdatesRequest request,
        IReadOnlyList<RegistryPackageUpdateObservation>? observations)
    {
        var roots = request.Selection.Packages.ToDictionary(value => value.PackageId, StringComparer.Ordinal);
        var pins = request.PinnedPackageIds.ToHashSet(StringComparer.Ordinal);
        var installed = request.Selection.InstalledPackages.ToDictionary(value => value.PackageId, StringComparer.Ordinal);
        if (observations is null || observations.Count != roots.Count)
            throw new InvalidDataException("Registry update observations did not cover the requested roots.");
        foreach (var item in observations)
        {
            if (item is null || string.IsNullOrEmpty(item.PackageId) || !roots.Remove(item.PackageId, out var root) || !installed.TryGetValue(item.PackageId, out var package)
                || item.BulkEligible && (item.AvailableVersion is null || pins.Contains(item.PackageId))
                || package.Version != item.CurrentVersion || item.AvailableVersion is { } version && (item.Error is not null
                    || !SemanticVersion.TryParse(version, out var target) || !SemanticVersion.TryParse(item.CurrentVersion, out var current)
                    || target.ComparePrecedenceTo(current) <= 0 || !request.Selection.IncludePrerelease && target.Prerelease is not null
                    || root.VersionRange is { } range && !PackageVersionRange.IsSatisfiedBy(version, range)))
                throw new InvalidDataException("Registry update observations did not match the requested inventory.");
        }
        return observations;
    }
}
