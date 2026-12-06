using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Hosting;

internal static class RegistryUpdateDiscovery
{
    // Older plan endpoints treat a range as a Stack requirement and keep a
    // satisfactory installed version without looking up its tag. Resolve the
    // tag, then enforce the recorded range on the returned selection.
    internal static IReadOnlyList<RuntimeRegistryPackageChangeRequest> SelectTrackedTags(IReadOnlyList<RuntimeRegistryPackageChangeRequest> roots)
        => roots.Select(root => root.VersionRange is null ? root : root with { VersionRange = null }).ToArray();

    internal static string[] TrackingRangeErrors(IReadOnlyList<RuntimeRegistryPackageChangeRequest> roots, Func<string, string?> selectedVersion)
        => roots.Where(root => root.VersionRange is { Length: > 0 } range
                && (selectedVersion(root.PackageId) is not { } version || !PackageVersionRange.IsSatisfiedBy(version, range)))
            .Select(root => $"Package '{root.PackageId}' has no selected release within its tracking range '{root.VersionRange}'.")
            .ToArray();

    // A chunk confirms only its own roots. Hold back bulk eligibility until
    // candidates spanning chunks can be checked together, even if a later read fails.
    internal static async Task CheckBatchesAsync(IEnumerable<RuntimeRegistryPackageChangeRequest> roots, IReadOnlySet<string> pins,
        Func<RuntimeRegistryPackageChangeRequest[], Task<IReadOnlyList<RegistryPackageUpdateObservation>>> check,
        Action<RegistryPackageUpdateObservation> observe)
    {
        var ordered = roots.OrderBy(root => pins.Contains(root.PackageId)).ToArray();
        var splitFollowers = ordered.Count(root => !pins.Contains(root.PackageId)) > RegistryDiscoverPackageUpdatesRequest.MaximumRoots;
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var batch in ordered.Chunk(RegistryDiscoverPackageUpdatesRequest.MaximumRoots))
        {
            foreach (var result in await check(batch).ConfigureAwait(false))
            {
                if (splitFollowers && result.BulkEligible)
                {
                    candidates.Add(result.PackageId);
                    observe(result with { BulkEligible = false });
                }
                else observe(result);
            }
        }
        if (candidates.Count is > 0 and <= RegistryDiscoverPackageUpdatesRequest.MaximumRoots)
        {
            var combined = ordered.Where(root => candidates.Contains(root.PackageId)).ToArray();
            foreach (var result in await check(combined).ConfigureAwait(false))
            {
                // Failure to confirm the combination doesn't retract the earlier
                // observation. Its bulk flag is already clear.
                if (result.Error is null) observe(result);
            }
        }
    }

    // Old registries return one verdict per plan. Prefer one joint plan for tracked
    // roots and one for pins; never accept a joint pin move as an individual update.
    internal static async Task<IReadOnlyList<RegistryPackageUpdateObservation>> CheckLegacyPlansAsync(
        RuntimeRegistryPackageBatchRequest request, IReadOnlyDictionary<string, RegistryInstalledPackageState> installed, IReadOnlySet<string> pins,
        Func<RuntimeRegistryPackageBatchRequest, CancellationToken, Task<RuntimeRegistryResolveInstallPlanResponse>> resolve,
        Action<string, string> rememberVersion, CancellationToken token)
    {
        var observations = new Dictionary<string, RegistryPackageUpdateObservation>(StringComparer.Ordinal);
        foreach (var cohort in request.Packages.GroupBy(root => pins.Contains(root.PackageId)))
        {
            var roots = cohort.ToArray();
            // Isolate a bad root by bisection, without turning an opaque failure
            // into a sweep of every package. Leave unverifiable roots explicit.
            var budget = 2 * (int)Math.Ceiling(Math.Log2(roots.Length)) + 2;
            var successfulGroups = 0;
            await CheckGroupAsync(roots);
            if (!cohort.Key && successfulGroups > 1)
            {
                var eligible = roots.Where(root => observations[root.PackageId].BulkEligible).ToArray();
                if (eligible.Length > 1) await CheckGroupAsync(eligible, final: true);
            }

            async Task CheckGroupAsync(RuntimeRegistryPackageChangeRequest[] group, bool final = false)
            {
                token.ThrowIfCancellationRequested();
                if (budget-- <= 0)
                {
                    Reject(group, "The older Registry could not confirm a compatible plan for these packages.");
                    return;
                }
                var batch = new RuntimeRegistryPackageBatchRequest(request.RegistryOrigin, SelectTrackedTags(group), request.IncludePrerelease)
                    { ReviewDependents = request.ReviewDependents };
                var plan = await resolve(batch, token).ConfigureAwait(false);
                if (plan.Success && TrackingRangeErrors(group, id => plan.Items.FirstOrDefault(item => item.PackageId == id)?.Version) is { Length: > 0 } errors)
                    plan = new(false, [], [], errors, [], []);
                if (plan.Success)
                {
                    var items = plan.Items.ToDictionary(item => item.PackageId, StringComparer.Ordinal);
                    var coupled = new HashSet<string>(StringComparer.Ordinal);
                    var firstPinByChange = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var root in group)
                    {
                        var id = root.PackageId;
                        if (!items.TryGetValue(id, out var item) || item.CurrentVersion != installed[id].Version || item.Version is null)
                            Reject([root], "No matching release in the plan.");
                        else
                        {
                            var changes = ChangedDependencies(id, items, installed, includeInstalledEdges: cohort.Key && group.Length > 1).ToArray();
                            if (cohort.Key && item.Version != installed[id].Version)
                            {
                                // Pins may both require a changed third package even
                                // if neither has a direct dependency on the other.
                                foreach (var change in changes)
                                {
                                    if (firstPinByChange.TryAdd(change, id)) continue;
                                    coupled.Add(id);
                                    coupled.Add(firstPinByChange[change]);
                                }
                            }
                            if (changes.Any(dependency => dependency != id && pins.Contains(dependency)))
                            {
                                Reject([root], "This plan would also change another explicitly pinned package.");
                                continue;
                            }
                            var newer = item.ActionKind == RegistryPackageActionKinds.PackageUpdate
                                && SemanticVersion.TryParse(item.Version, out var target) && (request.IncludePrerelease || target.Prerelease is null)
                                && target.ComparePrecedenceTo(SemanticVersion.Parse(installed[id].Version)) > 0;
                            observations[id] = new(id, installed[id].Version, newer ? item.Version : null, null, newer && !cohort.Key);
                        }
                    }
                    // A later subgroup or the final confirmation may go offline.
                    // Retain settled versions now; only the completed pass grants bulk eligibility.
                    foreach (var root in group)
                        if (!coupled.Contains(root.PackageId) && observations[root.PackageId].AvailableVersion is { } version)
                            rememberVersion(root.PackageId, version);
                    if (coupled.Count > 1)
                    {
                        // A new edge, or one removed by a simultaneous replacement,
                        // can make both pins look independently installable.
                        var linked = group.Where(root => coupled.Contains(root.PackageId)).ToArray();
                        var middle = linked.Length / 2;
                        await CheckGroupAsync(linked[..middle]);
                        await CheckGroupAsync(linked[middle..]);
                    }
                    successfulGroups++;
                    return;
                }

                var error = plan.Errors.FirstOrDefault() ?? plan.Conflicts.FirstOrDefault()?.Message ?? "No compatible update plan.";
                var participants = plan.Conflicts.Select(conflict => conflict.RequiredByPackageId ?? conflict.PackageId).ToHashSet(StringComparer.Ordinal);
                var failed = group.Where(root => participants.Contains(root.PackageId)
                    || plan.Errors.Any(message => message.StartsWith($"Package '{root.PackageId}' ", StringComparison.Ordinal))).ToArray();
                if (failed.Length > 0 && failed.Length < group.Length)
                {
                    await CheckGroupAsync(group.Except(failed).ToArray(), final);
                    if (cohort.Key && failed.Length > 1) await CheckGroupAsync(failed);
                    else Reject(failed, error);
                }
                else if (final || group.Length == 1 || !cohort.Key && failed.Length == group.Length
                    || error.Contains("not reachable", StringComparison.OrdinalIgnoreCase)
                    || error.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
                    Reject(group, error);
                else
                {
                    var half = group.Length / 2;
                    await CheckGroupAsync(group[..half]);
                    await CheckGroupAsync(group[half..]);
                }
            }
        }
        return request.Packages.Select(root => observations[root.PackageId]).ToArray();

        void Reject(IEnumerable<RuntimeRegistryPackageChangeRequest> roots, string reason)
        {
            foreach (var root in roots)
                observations[root.PackageId] = observations.TryGetValue(root.PackageId, out var prior) && prior.AvailableVersion is not null && !pins.Contains(root.PackageId)
                    ? prior with { BulkEligible = false }
                    : new(root.PackageId, installed[root.PackageId].Version, null, reason);
        }
    }

    private static IEnumerable<string> ChangedDependencies(string root, IReadOnlyDictionary<string, RuntimeRegistryPackageInstallPlanItem> items,
        IReadOnlyDictionary<string, RegistryInstalledPackageState> installed, bool includeInstalledEdges)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var id))
        {
            if (!seen.Add(id)) continue;
            installed.TryGetValue(id, out var previous);
            if (items.TryGetValue(id, out var item))
            {
                if (item.Version != previous?.Version) yield return id;
                foreach (var dependency in item.DependsOn) pending.Push(dependency.PackageId);
            }
            if (includeInstalledEdges && previous is not null)
                foreach (var dependency in previous.DependsOn) pending.Push(dependency.PackageId);
        }
    }
}
