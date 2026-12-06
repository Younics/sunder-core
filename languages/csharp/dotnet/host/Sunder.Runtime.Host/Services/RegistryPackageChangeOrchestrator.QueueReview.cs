using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using static Sunder.Runtime.Host.Services.ExecutionRuntimeManagementSupport;

namespace Sunder.Runtime.Host.Services;

internal sealed partial class RegistryPackageChangeOrchestrator
{
    private static RuntimeRegistryQueueReview BuildQueueReview(IReadOnlyList<ResolvedPackageExecution> groups,
        IReadOnlyDictionary<string, InstalledPackageRecord> installed, IReadOnlyDictionary<string, string> acquisitions)
    {
        var packages = new List<RuntimeRegistryReviewedPackage>();
        var impacts = new List<RuntimeRegistryReviewImpact>();
        foreach (var group in groups)
        {
            var origin = group.Origin.AbsoluteUri;
            var request = group.Execution.Request;
            var roots = request.Packages.ToDictionary(root => root.PackageId, StringComparer.Ordinal);
            var missing = roots.Values.Where(root => root.Required).Select(root => root.PackageId)
                .Except(group.Plan.Items.Select(item => item.PackageId), StringComparer.Ordinal).ToArray();
            if (missing.Length != 0)
                throw new InvalidDataException($"The plan omitted required packages: {string.Join(", ", missing)}.");
            foreach (var item in group.Plan.Items)
            {
                installed.TryGetValue(item.PackageId, out var existing);
                var requested = roots.TryGetValue(item.PackageId, out var root);
                packages.Add(new(item.PackageId, origin, requested, existing?.IsEnabled ?? true, acquisitions[item.PackageId]));
                if (!requested) continue;

                var tracking = group.ProvenanceByPackageId[item.PackageId].ToDescriptor() with { SourceIdentity = null };
                Add(item.PackageId, $"{item.PackageId}: {Describe(tracking)} at {origin}",
                    new { tracking, root, request.IncludePrerelease, request.AllowDowngrade, request.Reinstall });
                if (existing is null) continue;
                var previous = existing.Provenance.ToDescriptor() with { SourceIdentity = null };
                // Making a resolver-installed dependency a direct root completes the
                // original installation intent. Replacing a user's own pin or tag does not.
                if (previous != tracking && previous.VersionPolicy != InstalledPackageVersionPolicy.TransitiveDependency)
                    Add(item.PackageId, $"{item.PackageId}: change tracking from {Describe(previous)} to {Describe(tracking)}.", previous);
            }
            foreach (var change in group.Plan.DependentChanges ?? [])
            {
                var id = change.Consumer.PackageId;
                if (change.Action == RegistryDependentChange.Suspend)
                {
                    Add(id, $"{id} {change.Consumer.Version} cannot be enabled until {change.DependencyPackageId} is compatible.", change);
                    if (installed[id].IsEnabled)
                        Add(id, $"{change.DependencyPackageId}: disable {id} {change.Consumer.Version}.", new { Disable = change });
                }
                else Add(id, $"{id} {change.Consumer.Version} will lose its optional integration with {change.DependencyPackageId}.", change);
            }
            foreach (var decision in group.Plan.ResolutionPolicy?.OptionalPackages ?? [])
                Add(decision.ConsumerPackageId, $"{decision.ConsumerPackageId}: optional dependency {decision.PackageId} is {decision.Disposition}.",
                    new { decision.ConsumerPackageId, decision.PackageId, decision.Disposition, decision.SelectedPackage });
            foreach (var platform in group.Plan.ResolutionPolicy?.PlatformCatalogs ?? [])
                Add(platform.Catalog.AuthorityId, $"Platform catalog {platform.Catalog.AuthorityId} {platform.Catalog.ReleaseVersion}.", platform.Catalog);
            foreach (var trusted in group.Plan.TrustedArtifactOrigins)
                Add(origin, $"Allow package downloads from {trusted}.", trusted);

            void Add<T>(string id, string description, T value) => impacts.Add(new(id, description, Hash(new { origin, value })));
        }
        return new(packages, impacts.Distinct().ToArray());
    }

    private static string Describe(InstalledPackageProvenance selection) => selection.VersionPolicy switch
    {
        InstalledPackageVersionPolicy.ExplicitVersion => $"pin to {selection.RequestedVersion}",
        InstalledPackageVersionPolicy.FollowTag => $"follow {selection.RequestedTag}"
            + (selection.VersionRange is { } range ? $" within {range}" : "")
            + (selection.IncludePrerelease ? " including prereleases" : ""),
        _ => selection.VersionPolicy.ToString(),
    };
}
