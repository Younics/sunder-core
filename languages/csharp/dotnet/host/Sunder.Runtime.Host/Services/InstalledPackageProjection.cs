using Sunder.Package.Format;

namespace Sunder.Runtime.Host.Services;

internal static class InstalledPackageProjection
{
    // A Browser publication can appear in source metadata. It is never
    // acquired into a native installation or a source of local permissions.
    private static bool IsNative(string? role, string? rid)
        => SunderPackageFormat.IsHostRole(role) && SunderPackageFormat.IsRuntimeIdentifier(rid);

    internal static IReadOnlyList<SunderPackageTargetKey>? Keys(InstalledPackageRecord package)
    {
        if (package.AcquiredTargets is not { } targets) return null;
        if (targets.Count > SunderPackageFormat.MaxTargets
            || targets.Any(target => target is null || !IsNative(target.Role, target.Rid))
            || targets.Distinct().Count() != targets.Count)
            throw new InvalidDataException("Installed package acquisition scope is invalid or duplicated.");
        return targets.Select(target => target.ToKey()).ToArray();
    }

    internal static bool Includes(IReadOnlyList<SunderPackageTargetKey>? targets, string? role, string? rid)
        => IsNative(role, rid) && (targets is null || targets.Contains(new SunderPackageTargetKey(role!, rid!)));

    internal static bool IncludesRole(RuntimePackageSource source, string role)
        => source.AcquiredTargets is null || source.AcquiredTargets.Any(key => key.Role == role && IsNative(key.Role, key.Rid));

    internal static IEnumerable<SunderPackageTargetManifest> Targets(InstalledPackageRecord package, SunderPackageManifest manifest)
    {
        var acquired = Keys(package);
        return (manifest.Targets ?? []).OfType<SunderPackageTargetManifest>()
            .Where(target => Includes(acquired, target.Role, target.Rid));
    }

    internal static Task<SunderPackageArchiveValidationResult> ValidateAsync(InstalledPackageRecord package, CancellationToken token = default)
        => Keys(package) is { } keys
            ? SunderPackageArchiveInspector.ValidateExtractedProjectionSetAsync(package.InstallPath, keys, token)
             : SunderPackageArchiveInspector.ValidateExtractedPackageAsync(package.InstallPath, token);

    internal static async Task<SunderPackageManifest> VerifyRetainedManifestAsync(InstalledPackageRecord package, CancellationToken token)
    {
        var validation = await ValidateAsync(package, token);
        if (!validation.Success || validation.Manifest is not { } manifest || manifest.Id != package.PackageId || manifest.Version != package.Version
            || validation.ContentIndex is null || !PackageSessionPreparer.InventoryMatches(validation.ContentIndex, package.ContentInventory)
            || PackageSessionPreparer.ComputeContentIdentity(package.InstallPath) != package.ContentIdentity)
            throw new InvalidDataException($"Installed package '{package.PackageId}' differs from its retained content. {string.Join(" | ", validation.Errors)}");
        return manifest;
    }

    internal static void ValidateScope(IReadOnlyList<SunderPackageTargetKey>? keys, SunderPackageManifest manifest)
    {
        if (keys is null) return;
        if (keys.Count > SunderPackageFormat.MaxTargets || keys.Distinct().Count() != keys.Count
            || keys.Any(key => !IsNative(key.Role, key.Rid)
                || !SunderPackageTargetResolver.TryResolveTarget(manifest, key, out _)))
            throw new InvalidDataException("Installed projection acquisition targets do not match the complete source manifest.");
    }
}
