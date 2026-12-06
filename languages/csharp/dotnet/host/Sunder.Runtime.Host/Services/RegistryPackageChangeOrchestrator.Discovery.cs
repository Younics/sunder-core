using System.Text.Json;
using Sunder.Package.Hosting;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;

namespace Sunder.Runtime.Host.Services;

internal sealed partial class RegistryPackageChangeOrchestrator
{
    private static bool IsDiscoveryFailure(Exception error, CancellationToken token)
        => error is HttpRequestException or TimeoutException or IOException or InvalidDataException or JsonException or PackagePolicyDeniedException
            || error is OperationCanceledException && !token.IsCancellationRequested;

    private async Task<IReadOnlyList<RuntimePackageUpdateObservation>> SelectReviewedUpdatesAsync(
        Dictionary<(string Origin, bool IncludePrerelease), List<PackageUpdateSelection>> groups,
        IReadOnlyList<InstalledPackageRecord> catalog, List<string> skipped, bool advisory, CancellationToken token)
    {
        var installed = catalog.ToDictionary(package => package.PackageId, StringComparer.Ordinal);
        var pins = catalog.Where(package => package.Provenance.VersionPolicy == InstalledPackageVersionPolicy.ExplicitVersion)
            .Select(package => package.PackageId).ToHashSet(StringComparer.Ordinal);
        var inventory = new RegistryDiscoveryInventory(catalog);
        var observations = new Dictionary<string, RuntimePackageUpdateObservation>(StringComparer.Ordinal);
        var oldRegistries = new HashSet<string>(StringComparer.Ordinal);
        var unavailable = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, roots) in groups.ToArray())
        {
            try
            {
                if (!unavailable.ContainsKey(key.Origin))
                {
                    await RegistryUpdateDiscovery.CheckBatchesAsync(roots.Select(root => root.Change), pins, CheckAsync,
                        result => Observe(result.PackageId, result.AvailableVersion, result.Error, result.BulkEligible));
                }
            }
            catch (Exception error) when (advisory && IsDiscoveryFailure(error, token))
            {
                unavailable[key.Origin] = $"Could not check {key.Origin}: {error.Message}";
            }
            if (unavailable.TryGetValue(key.Origin, out var reason))
                foreach (var root in roots.Where(root => !observations.ContainsKey(root.Change.PackageId))) Observe(root.Change.PackageId, null, reason);
            var eligible = roots.Where(root => observations[root.Change.PackageId].BulkEligible).ToList();
            if (eligible.Count == 0) groups.Remove(key);
            else groups[key] = eligible;

            async Task<IReadOnlyList<RegistryPackageUpdateObservation>> CheckAsync(RuntimeRegistryPackageChangeRequest[] batchRoots)
            {
                var batch = new RuntimeRegistryPackageBatchRequest(key.Origin, batchRoots, key.IncludePrerelease) { ReviewDependents = true };
                if (!oldRegistries.Contains(key.Origin))
                {
                    var results = await planResolver.DiscoverAsync(batch, inventory, token);
                    if (results is not null) return results;
                    oldRegistries.Add(key.Origin);
                }
                return await RegistryUpdateDiscovery.CheckLegacyPlansAsync(batch, inventory.Verified, pins, LegacyPlanAsync,
                    (id, version) => Observe(id, version, null), token);
            }

            async Task<RuntimeRegistryResolveInstallPlanResponse> LegacyPlanAsync(RuntimeRegistryPackageBatchRequest batch, CancellationToken cancellation)
            {
                var result = await planResolver.ResolveForExecutionAsync(batch, null, cancellation, inventory);
                try
                {
                    var plan = result.Plan;
                    if (plan.Success)
                    {
                        var provenance = BuildProvenanceByPackageId(result.Origin, batch, NoSourceAdoptions, plan.Items, installed);
                        _ = BuildReviewedMetadata([new(new(batch, NoSourceAdoptions, NoPrereleasePolicyOverrides), result.Origin, plan, provenance)], installed);
                    }
                    return RuntimeRegistryContractMapper.ToRuntime(plan);
                }
                catch (InvalidDataException error)
                {
                    return new(false, [], [], [error.Message], [], []);
                }
            }
        }
        foreach (var package in catalog.Where(package => !observations.ContainsKey(package.PackageId)))
            Observe(package.PackageId, null, package.Provenance.VersionPolicy switch
            {
                InstalledPackageVersionPolicy.ExplicitVersion => "Pinned; update individually.",
                InstalledPackageVersionPolicy.TransitiveDependency => "Managed by its dependent packages.",
                _ => "Not tracked at this Registry.",
            });
        return observations.Values.OrderBy(value => value.PackageId, StringComparer.Ordinal).ToArray();

        void Observe(string id, string? version, string? error, bool bulk = false)
        {
            var package = installed[id];
            var pinned = package.Provenance.VersionPolicy == InstalledPackageVersionPolicy.ExplicitVersion;
            if (error is not null && !skipped.Contains(id)) skipped.Add(id);
            var reason = error ?? (version is null ? pinned ? "Up to date; pinned." : "Up to date."
                : pinned ? "Pinned; an individual update is available." : bulk ? "Update available." : "Review individually; a joint update has not been confirmed.");
            observations[id] = new(id, package.Version, package.InstalledAtUtc, package.Provenance.ToDescriptor(),
                version, bulk, reason);
        }
    }
}
