using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Packaging;

namespace Sunder.Runtime.Host.Services;

internal sealed partial class RegistryPackageChangeOrchestrator
{
    private async Task<IReadOnlyList<RuntimePackageUpdateObservation>> SelectReviewedUpdatesAsync(
        Dictionary<(string Origin, bool IncludePrerelease), List<PackageUpdateSelection>> groups,
        IReadOnlyList<InstalledPackageRecord> catalog, List<string> skipped, bool discoverPins, CancellationToken token)
    {
        var installed = catalog.ToDictionary(package => package.PackageId, StringComparer.Ordinal);
        var inventory = new RegistryDiscoveryInventory(catalog);
        var unavailable = new Dictionary<string, RegistryResolveInstallPlanResponse>(StringComparer.Ordinal);
        var observations = new Dictionary<string, RuntimePackageUpdateObservation>(StringComparer.Ordinal);
        foreach (var (key, groupRoots) in groups.ToArray())
        {
            var roots = groupRoots;
            var eligible = new List<PackageUpdateSelection>();
            var plan = await PreviewAsync(key, roots);
            // A new release can introduce edges that aren't in the installed graph.
            // When the resolver names all conflicting roots, set those aside together
            // and solve the remaining roots jointly. Never choose a winner by order.
            while (!plan.Success && plan.Conflicts.Count > 0)
            {
                var participants = plan.Conflicts.Select(conflict => conflict.RequiredByPackageId ?? conflict.PackageId)
                    .ToHashSet(StringComparer.Ordinal);
                var conflicting = roots.Where(root => participants.Contains(root.Change.PackageId)).ToList();
                if (conflicting.Count != participants.Count || conflicting.Count == roots.Count) break;
                Collect(conflicting, plan, []);
                roots = roots.Except(conflicting).ToList();
                plan = await PreviewAsync(key, roots);
            }
            if (plan.Success) Collect(roots, plan, eligible);
            else if (roots.Count > 1 && !unavailable.ContainsKey(key.Origin))
            {
                // A bad tag or incompatible root must not suppress an independent group.
                // Preserve joint solutions, then reconfirm the union before exposing it.
                foreach (var component in ConnectedRoots(roots, catalog))
                {
                    var componentPlan = component.Count == roots.Count ? plan : await PreviewAsync(key, component);
                    if (componentPlan.Success || component.Count == 1) Collect(component, componentPlan, eligible);
                    else
                    {
                        var individual = new List<PackageUpdateSelection>();
                        foreach (var root in component) Collect([root], await PreviewAsync(key, [root]), individual);
                        if (individual.Count <= 1) eligible.AddRange(individual);
                        else
                        {
                            var together = await PreviewAsync(key, individual);
                            Collect(individual, together, eligible);
                        }
                    }
                }
                if (eligible.Count > 1)
                {
                    var joint = await PreviewAsync(key, eligible);
                    if (!joint.Success)
                    {
                        Collect(eligible, joint, []);
                        eligible.Clear();
                    }
                }
            }
            else Collect(roots, plan, eligible);
            if (eligible.Count == 0) groups.Remove(key);
            else groups[key] = eligible;
        }
        foreach (var package in catalog.Where(package => !observations.ContainsKey(package.PackageId)))
        {
            var policy = package.Provenance;
            if (discoverPins && policy.VersionPolicy == InstalledPackageVersionPolicy.ExplicitVersion && policy.RegistryOrigin is { } origin
                && policy.SourcePackageId == package.PackageId && policy.RequestedVersion == package.Version)
            {
                PackageUpdateSelection root = new(new(package.PackageId, null, [], "latest"), policy.IncludePrerelease);
                var lookup = await PreviewAsync((origin, policy.IncludePrerelease), [root]);
                Collect([root], lookup, []);
            }
            else Observe(package, null, false, policy.VersionPolicy switch
            {
                InstalledPackageVersionPolicy.ExplicitVersion => "Pinned; update individually.",
                InstalledPackageVersionPolicy.TransitiveDependency => "Managed by its dependent packages.",
                _ => "Not tracked at this Registry.",
            });
        }
        return observations.Values.OrderBy(value => value.PackageId, StringComparer.Ordinal).ToArray();

        async Task<RegistryResolveInstallPlanResponse> PreviewAsync((string Origin, bool IncludePrerelease) key, IReadOnlyList<PackageUpdateSelection> roots)
        {
            if (unavailable.TryGetValue(key.Origin, out var failure)) return failure;
            try
            {
                var batch = new RuntimeRegistryPackageBatchRequest(key.Origin, roots.Select(value => value.Change).ToArray(), key.IncludePrerelease) { ReviewDependents = true };
                var result = await planResolver.ResolveForExecutionAsync(batch, null, token, inventory);
                if (result.Plan.Success)
                {
                    var provenance = BuildProvenanceByPackageId(result.Origin, batch, NoSourceAdoptions, result.Plan.Items, installed);
                    _ = BuildReviewedMetadata([new(new(batch, NoSourceAdoptions, NoPrereleasePolicyOverrides), result.Origin, result.Plan, provenance)], installed);
                }
                return result.Plan;
            }
            catch (Exception error) when (error is HttpRequestException or TimeoutException || error is OperationCanceledException && !token.IsCancellationRequested)
            {
                return unavailable[key.Origin] = new(false, [], [], [$"Could not check {key.Origin}: {error.Message}"], [], []);
            }
            catch (Exception error) when (error is InvalidDataException or PackagePolicyDeniedException)
            {
                return new(false, [], [], [error.Message], [], []);
            }
        }

        void Collect(IReadOnlyList<PackageUpdateSelection> roots, RegistryResolveInstallPlanResponse plan, List<PackageUpdateSelection> eligible)
        {
            foreach (var root in roots)
            {
                var package = installed[root.Change.PackageId];
                var item = plan.Items.FirstOrDefault(item => item.PackageId == package.PackageId);
                if (!plan.Success || item?.Version is null || item.CurrentVersion != package.Version)
                {
                    var reason = plan.Errors.FirstOrDefault() ?? plan.Conflicts.FirstOrDefault()?.Message ?? "No matching release in the reviewed plan.";
                    Observe(package, null, false, reason);
                    if (!skipped.Contains(package.PackageId)) skipped.Add(package.PackageId);
                    continue;
                }
                var newer = item.ActionKind == RegistryPackageActionKinds.PackageUpdate && SemanticVersion.TryParse(item.Version, out var candidate)
                    && SemanticVersion.TryParse(package.Version, out var current) && candidate.ComparePrecedenceTo(current) > 0;
                var bulk = newer && package.Provenance.VersionPolicy == InstalledPackageVersionPolicy.FollowTag;
                if (bulk) eligible.Add(root);
                var reasonText = newer ? bulk ? "Update available." : "Pinned; an individual update is available."
                    : package.Provenance.VersionPolicy == InstalledPackageVersionPolicy.ExplicitVersion ? "Up to date; pinned." : "Up to date.";
                Observe(package, newer ? item.Version : null, bulk, reasonText);
            }
        }

        void Observe(InstalledPackageRecord package, string? version, bool bulk, string reason)
            => observations[package.PackageId] = new(package.PackageId, package.Version, package.InstalledAtUtc, package.Provenance.ToDescriptor(), version, bulk, reason);
    }

    private static IEnumerable<List<PackageUpdateSelection>> ConnectedRoots(List<PackageUpdateSelection> roots, IReadOnlyList<InstalledPackageRecord> installed)
    {
        var edges = installed.SelectMany(package => package.DependsOn.SelectMany(dependency => new[]
            { (From: package.PackageId, To: dependency.PackageId), (From: dependency.PackageId, To: package.PackageId) })).ToLookup(edge => edge.From);
        var remaining = roots.ToDictionary(root => root.Change.PackageId, StringComparer.Ordinal);
        while (remaining.Count > 0)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<string>();
            queue.Enqueue(remaining.Keys.First());
            var connected = new List<PackageUpdateSelection>();
            while (queue.TryDequeue(out var id))
            {
                if (!seen.Add(id)) continue;
                if (remaining.Remove(id, out var root)) connected.Add(root);
                foreach (var edge in edges[id]) queue.Enqueue(edge.To);
            }
            yield return connected;
        }
    }
}
