using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;

namespace Sunder.App.Services;

internal static class QueuedRegistryApproval
{
    internal static RuntimeRegistryQueueReview ValidateEvidence(RuntimeRegistryResolveInstallPlanResponse plan)
    {
        var review = plan.QueueReview;
        var ids = plan.Items.Select(item => item.PackageId).ToHashSet(StringComparer.Ordinal);
        if (review is null || review.Packages.Count != plan.Items.Count || ids.Count != plan.Items.Count
            || !ids.SetEquals(review.Packages.Select(item => item.PackageId))
            || review.Packages.Any(item => string.IsNullOrEmpty(item.RegistryOrigin)
                || !RuntimeManagementUi.IsFingerprint(item.AcquisitionFingerprint))
            || review.Impacts.Any(effect => string.IsNullOrWhiteSpace(effect.PackageId) || string.IsNullOrWhiteSpace(effect.Description)
                || !RuntimeManagementUi.IsFingerprint(effect.Identity)))
            throw new InvalidDataException("The Host did not verify the complete queued package plan.");
        return review;
    }

    internal static IReadOnlyList<string> Changes(RegistryInstallationPreview approved, RegistryInstallationPreview current)
    {
        var before = ValidateEvidence(approved.Plan);
        var after = ValidateEvidence(current.Plan);
        var oldItems = approved.Plan.Items.ToDictionary(item => item.PackageId, StringComparer.Ordinal);
        var oldPackages = before.Packages.ToDictionary(item => item.PackageId, StringComparer.Ordinal);
        var packages = after.Packages.ToDictionary(item => item.PackageId, StringComparer.Ordinal);
        var changes = new List<string>();
        foreach (var item in current.Plan.Items)
        {
            var package = packages[item.PackageId];
            if (!oldItems.Remove(item.PackageId, out var old))
            {
                changes.Add($"{item.ActionKind}: {item.PackageId} {item.Version} from {package.RegistryOrigin}.");
                continue;
            }
            var previous = oldPackages[item.PackageId];
            if (previous.Enabled != package.Enabled)
                changes.Add($"{item.PackageId} will now be {(package.Enabled ? "enabled" : "disabled")}.");
            if (previous.RegistryOrigin != package.RegistryOrigin || old.Version != item.Version)
            {
                changes.Add($"{item.PackageId}: {old.Version} at {previous.RegistryOrigin} → {item.Version} at {package.RegistryOrigin}.");
                continue;
            }
            // Same publication: a different verified identity is not a consent question.
            if (old.PackageContentIdentity != item.PackageContentIdentity || previous.AcquisitionFingerprint != package.AcquisitionFingerprint)
                throw new InvalidDataException($"The verified files, targets or grants for {item.PackageId} {item.Version} at {package.RegistryOrigin} do not match the approved acquisition.");
            var fulfilled = item.ActionKind == RegistryPackageActionKinds.Keep && item.Artifacts.Count == 0 && item.CurrentVersion == item.Version
                && old.ActionKind is RegistryPackageActionKinds.PackageInstall or RegistryPackageActionKinds.PackageUpdate
                && old.CurrentVersion != old.Version && old.Artifacts.Count > 0;
            if (!fulfilled && (old.ActionKind != item.ActionKind || old.CurrentVersion != item.CurrentVersion))
                changes.Add($"{item.PackageId}: now {item.ActionKind} from {item.CurrentVersion ?? "not installed"} to {item.Version}.");
            if (previous.Requested != package.Requested)
                changes.Add($"{item.PackageId} is now {(package.Requested ? "a requested package" : "a dependency")}.");
            foreach (var dependency in item.DependsOn.Except(old.DependsOn))
                changes.Add($"{item.PackageId} now depends on {dependency.PackageId} {dependency.VersionRange}.");
            foreach (var dependency in old.DependsOn.Except(item.DependsOn))
                changes.Add($"{item.PackageId} no longer uses {dependency.PackageId} {dependency.VersionRange}.");
        }
        changes.AddRange(oldItems.Keys.Select(id => $"{id} is no longer in the plan."));
        changes.AddRange(after.Impacts.Except(before.Impacts).Select(effect => effect.Description));
        changes.AddRange(current.Plan.Warnings.Except(approved.Plan.Warnings, StringComparer.Ordinal));
        var oldConsents = approved.Plan.RequiredCapabilityConsents.ToDictionary(item => item.PackageId, StringComparer.Ordinal);
        foreach (var consent in current.Plan.RequiredCapabilityConsents)
        {
            oldConsents.TryGetValue(consent.PackageId, out var old);
            if (old is null || old.PackageVersion != consent.PackageVersion || old.ManifestSha256 != consent.ManifestSha256
                || old.SourcePackageContentIdentity != consent.SourcePackageContentIdentity || consent.Capabilities.Except(old.Capabilities, StringComparer.Ordinal).Any())
                changes.Add($"{consent.PackageId} {consent.PackageVersion} requires permission: {string.Join(", ", consent.Capabilities)}.");
        }
        var oldRuntimes = approved.Runtimes.Requirements.ToDictionary(item => (item.Package.PackageId, item.Package.Role, item.Package.Rid));
        foreach (var runtime in current.Runtimes.Requirements)
        {
            var identity = RuntimeIdentity(runtime) ?? throw new InvalidDataException(runtime.Installation?.Message ?? current.Runtimes.Message);
            oldRuntimes.Remove((runtime.Package.PackageId, runtime.Package.Role, runtime.Package.Rid), out var old);
            var previous = old is null ? null : RuntimeIdentity(old);
            if (previous is not null && previous != identity && previous with { VendorChecksumDigest = identity.VendorChecksumDigest,
                    VendorChecksumAlgorithm = identity.VendorChecksumAlgorithm } == identity)
                throw new InvalidDataException($"The vendor checksum for {RuntimeManagementUi.Identity(identity)} ({identity.Rid}) changed.");
            if (old is null || previous != identity || old.Requirement != runtime.Requirement || old.Satisfied && !runtime.Satisfied)
                changes.Add($"{runtime.Package.PackageId}: {(runtime.Satisfied ? "use" : "download and install")} {RuntimeManagementUi.Identity(identity)} ({identity.Rid}).");
        }
        changes.AddRange(oldRuntimes.Values.Select(item => $"{item.Package.PackageId} no longer requires {item.Requirement.RuntimeId} for {item.Package.Role}."));
        return changes.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static RuntimeExecutionRuntimeIdentity? RuntimeIdentity(RuntimePackageRuntimePrerequisite item)
        => item.InstalledRuntime ?? item.Installation?.Resolution?.Artifact.Identity;
}
