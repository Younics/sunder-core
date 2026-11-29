using System.Runtime.CompilerServices;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Packaging;

namespace Sunder.App.Services;

internal static class InstalledPackageUpdateRequestBuilder
{
    public static async IAsyncEnumerable<RuntimeRegistryPackageBatchRequest> BuildAsync(
        IReadOnlyList<InstalledPackageDescriptor> installedPackages,
        Func<Uri, IRegistryPackageBrowseClient> createRegistryClient,
        [EnumeratorCancellation] CancellationToken token)
    {
        var groups = installedPackages.Where(package => package.Provenance is
            { SourceKind: InstalledPackageSourceKind.Registry, RegistryOrigin: not null })
            .GroupBy(package => (Origin: package.Provenance.RegistryOrigin!, package.Provenance.IncludePrerelease))
            .OrderBy(group => group.Key.Origin, StringComparer.Ordinal).ThenBy(group => group.Key.IncludePrerelease);
        foreach (var group in groups)
        {
            var changes = new List<RuntimeRegistryPackageChangeRequest>();
            using var registry = createRegistryClient(new Uri(group.Key.Origin));
            foreach (var package in group)
            {
                var source = package.Provenance;
                if (source.VersionPolicy == InstalledPackageVersionPolicy.FollowTag && !string.IsNullOrWhiteSpace(source.RequestedTag))
                {
                    changes.Add(new(source.SourcePackageId ?? package.PackageId, null, [], source.RequestedTag, source.VersionRange));
                }
                else if (source.VersionPolicy == InstalledPackageVersionPolicy.ExplicitVersion && source.RequestedVersion == package.Version
                    && source.SourcePackageId == package.PackageId)
                {
                    // Browse at the recorded source. Only the exact newer release goes into the
                    // Runtime compatibility check; observing latest never changes the installed pin.
                    var details = await registry.GetPackageAsync(package.PackageId, token).ConfigureAwait(false);
                    if (details?.PackageId == package.PackageId && SemanticVersion.TryParse(details.LatestVersion, out var latest)
                        && SemanticVersion.TryParse(package.Version, out var current) && latest.ComparePrecedenceTo(current) > 0
                        && (latest.Prerelease is null || source.IncludePrerelease))
                        changes.Add(new(package.PackageId, details.LatestVersion, []));
                }
            }
            if (changes.Count > 0)
                yield return new(group.Key.Origin, changes, group.Key.IncludePrerelease);
        }
    }
}
