using Sunder.Package.Hosting;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;

namespace Sunder.App.Services;

// Hosts predating bulk discovery still own review and apply. Use their installed
// source identities for advisory checks, and send only same-origin inventory.
internal static class LegacyPackageUpdateDiscovery
{
    internal static async Task<IReadOnlyList<RuntimePackageUpdateObservation>> CheckAsync(IRuntimePackageUpdateClient host,
        Func<Uri, IRegistryPackageBrowseClient> createClient, CancellationToken token)
    {
        var catalog = await host.GetInstalledPackagesAsync(token).ConfigureAwait(false);
        var packages = catalog.ToDictionary(package => package.PackageId, StringComparer.Ordinal);
        var device = PackageHostCompatibility.CreateRegistryProfile(AppPackageTargetEnvironment.CurrentRid);
        RegistryPackageTargetRequest[] targets = [new("runtime", device.Rid), new("app", device.Rid)];
        var results = new Dictionary<string, RuntimePackageUpdateObservation>(StringComparer.Ordinal);
        var reviewed = host is IRuntimeHandshakeClient connection && (await connection.GetRuntimeHandshakeAsync(token).ConfigureAwait(false))
            .SupportedFeatures.Contains(RuntimeProtocolFeatures.ReviewedPackageUpdatesV1);
        foreach (var origin in catalog.Where(package => package.Provenance is { SourceKind: InstalledPackageSourceKind.Registry, RegistryOrigin: not null })
                     .GroupBy(package => package.Provenance.RegistryOrigin!).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            using var registry = createClient(new Uri(origin.Key));
            var inventory = origin.Select(package => new RegistryInstalledPackageState(package.PackageId, package.Version,
                package.DependsOn.Select(value => new RegistryPackageDependency(value.PackageId, value.VersionRange)).ToArray(), [],
                package.Provenance.SourceIdentity ?? "")).ToArray();
            var bulkSupported = inventory.All(package => !string.IsNullOrEmpty(package.PackageContentIdentity));
            var installed = inventory.ToDictionary(package => package.PackageId, StringComparer.Ordinal);
            var pins = origin.Where(IsPin).Select(package => package.PackageId).ToHashSet(StringComparer.Ordinal);
            string? unavailable = null;
            foreach (var policy in origin.Where(IsTrackedRoot).GroupBy(package => package.Provenance.IncludePrerelease).OrderBy(group => group.Key))
            {
                try
                {
                    if (unavailable is null)
                    {
                        var roots = policy.Select(package => new RuntimeRegistryPackageChangeRequest(package.PackageId, null, [],
                            IsPin(package) ? "latest" : package.Provenance.RequestedTag, IsPin(package) ? null : package.Provenance.VersionRange));
                        await RegistryUpdateDiscovery.CheckBatchesAsync(roots, pins, CheckBatchAsync,
                            result => Add(packages[result.PackageId], result.AvailableVersion, result.Error, result.BulkEligible)).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    unavailable = $"Could not check {origin.Key}: {error.Message}";
                }
                if (unavailable is not null)
                    foreach (var package in policy.Where(package => !results.ContainsKey(package.PackageId))) Add(package, null, unavailable);

                async Task<IReadOnlyList<RegistryPackageUpdateObservation>> CheckBatchAsync(RuntimeRegistryPackageChangeRequest[] roots)
                {
                    var changes = roots.Select(root => new RegistryPackageChangeRequest(root.PackageId, null, targets, root.Tag, root.VersionRange)).ToArray();
                    var request = new RegistryDiscoverPackageUpdatesRequest(new(changes, inventory, device, IncludePrerelease: policy.Key), pins.ToArray());
                    var discovered = bulkSupported ? await registry.DiscoverUpdatesAsync(request, token).ConfigureAwait(false) : null;
                    if (discovered is null)
                    {
                        bulkSupported = false;
                        var batch = new RuntimeRegistryPackageBatchRequest(origin.Key, roots, policy.Key)
                            { ReviewDependents = reviewed };
                        discovered = await RegistryUpdateDiscovery.CheckLegacyPlansAsync(batch, installed, pins, host.ResolveRegistryPackagePlanAsync,
                                (id, version) => Add(packages[id], version, null), token)
                            .ConfigureAwait(false);
                    }
                    return request.Validate(discovered);
                }
            }
        }
        return results.Values.ToArray();

        void Add(InstalledPackageDescriptor package, string? version, string? error, bool bulk = false)
            => results[package.PackageId] = new(package.PackageId, package.Version, package.InstalledAtUtc, package.Provenance, version,
                bulk, error ?? (version is null ? "Up to date." : bulk || IsPin(package) ? "Update available." : "Review individually; a joint update has not been confirmed."));
    }

    private static bool IsPin(InstalledPackageDescriptor package)
        => package.Provenance.VersionPolicy == InstalledPackageVersionPolicy.ExplicitVersion;

    private static bool IsTrackedRoot(InstalledPackageDescriptor package)
        => (package.Provenance.SourcePackageId is null || package.Provenance.SourcePackageId == package.PackageId)
            && (IsPin(package) ? package.Provenance.RequestedVersion == package.Version && package.Provenance.SourcePackageId == package.PackageId
                : package.Provenance.VersionPolicy == InstalledPackageVersionPolicy.FollowTag && !string.IsNullOrWhiteSpace(package.Provenance.RequestedTag));
}
