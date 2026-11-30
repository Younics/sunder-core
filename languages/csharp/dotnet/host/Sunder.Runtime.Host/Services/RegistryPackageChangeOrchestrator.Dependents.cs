using Sunder.Registry.Contracts;

namespace Sunder.Runtime.Host.Services;

internal sealed partial class RegistryPackageChangeOrchestrator
{
    private static IReadOnlyList<PackageRegistryMetadataMutation> BuildReviewedMetadata(
        IReadOnlyList<ResolvedPackageExecution> resolved, IReadOnlyDictionary<string, InstalledPackageRecord> installed)
    {
        var changes = new Dictionary<string, PackageRegistryMetadataMutation>(StringComparer.Ordinal);
        var selected = resolved.SelectMany(group => group.Plan.Items).Select(item => item.PackageId).ToHashSet(StringComparer.Ordinal);
        foreach (var group in resolved.Where(value => value.Execution.Request.ReviewDependents))
        {
            foreach (var item in group.Plan.Items.Where(item => item.ActionKind == RegistryPackageActionKinds.Keep))
            {
                if (!installed.TryGetValue(item.PackageId, out var record) || item.Version != record.Version
                    || item.PackageContentIdentity != InstalledPackagePolicyRecord.Subject(record).PackageContentIdentity)
                    throw new InvalidDataException($"The kept release of '{item.PackageId}' differs from the installed content.");
                var provenance = group.ProvenanceByPackageId[item.PackageId] with
                {
                    SourceIdentity = record.Provenance.SourceIdentity,
                    ProjectionFingerprint = record.Provenance.ProjectionFingerprint,
                };
                var desired = record with { Provenance = provenance };
                if (record.Compatibility is { } retained && group.Plan.ResolutionPolicy is { } policy)
                {
                    var previous = retained.Resolution.OptionalPackages.Where(value => value.ConsumerPackageId == record.PackageId).ToArray();
                    var current = policy.OptionalPackages.Where(value => value.ConsumerPackageId == record.PackageId).ToArray();
                    if (current.Any(next => !previous.Any(old => old.PackageId == next.PackageId && old.Disposition == next.Disposition)))
                        desired = desired with { Compatibility = retained with { Resolution = retained.Resolution with
                        { OptionalPackages = retained.Resolution.OptionalPackages.Except(previous).Concat(current).ToArray() } } };
                }
                if (desired != record) changes.Add(record.PackageId, new(record, desired));
            }
            foreach (var effects in (group.Plan.DependentChanges ?? []).GroupBy(value => value.Consumer.PackageId))
            {
                if (!installed.TryGetValue(effects.Key, out var record) || selected.Contains(record.PackageId)
                    || record.Provenance.RegistryOrigin != group.Origin.AbsoluteUri
                    || effects.Any(effect => effect.Consumer != InstalledPackagePolicyRecord.Subject(record)))
                    throw new InvalidDataException("A reviewed dependent change does not match unchanged installed content at this Registry.");
                var desired = record;
                var blockers = (record.DependencySuspension?.Blockers ?? []).ToHashSet(StringComparer.Ordinal);
                foreach (var effect in effects)
                {
                    if (effect.Action == RegistryDependentChange.Suspend) blockers.Add(effect.DependencyPackageId);
                    else if (effect.Action == RegistryDependentChange.OmitOptional
                        && desired.Compatibility is { } retained && group.Plan.ResolutionPolicy is { } policy
                        && policy.OptionalPackages.Distinct().SingleOrDefault(value => value.ConsumerPackageId == record.PackageId
                            && value.PackageId == effect.DependencyPackageId) is { Disposition: "omitted", SelectedPackage: null } decision)
                    {
                        var existing = retained.Resolution.OptionalPackages.Where(value => value.ConsumerPackageId == record.PackageId
                            && value.PackageId == decision.PackageId).ToArray();
                        if (existing is [var previous] && previous == decision) continue;
                        var updated = retained.Resolution.OptionalPackages.Except(existing).Append(decision).ToArray();
                        desired = desired with { Compatibility = retained with { Resolution = retained.Resolution with { OptionalPackages = updated } } };
                    }
                    else throw new InvalidDataException("Dependent change lacks a supported action and verified branch decision.");
                }
                if (blockers.Count > 0)
                    desired = desired with { IsEnabled = false, DependencySuspension = new(record.DependencySuspension?.WasEnabled ?? record.IsEnabled,
                        blockers.Order(StringComparer.Ordinal).ToArray()) };
                if (desired != record) changes.Add(record.PackageId, new(record, desired));
            }
        }
        return changes.Values.ToArray();
    }
}
