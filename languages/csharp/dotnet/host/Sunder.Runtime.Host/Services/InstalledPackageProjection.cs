using Sunder.Package.Format;
using Sunder.Runtime.Contracts;

namespace Sunder.Runtime.Host.Services;

internal static class InstalledPackageProjection
{
    // Neither V2 Browser targets nor V3 UI declarations are native targets.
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
        => role == SunderUiDeclaration.Role
            ? source.Manifest?.Ui is not null && (source.HostRoles & PackageHostRoles.Ui) != 0
            : source.AcquiredTargets is null || source.AcquiredTargets.Any(key => key.Role == role && IsNative(key.Role, key.Rid));

    internal static IEnumerable<SunderPackageTargetManifest> Targets(InstalledPackageRecord package, SunderPackageManifest manifest)
    {
        var acquired = Keys(package);
        return (manifest.Targets ?? []).OfType<SunderPackageTargetManifest>()
            .Where(target => Includes(acquired, target.Role, target.Rid));
    }

    internal static async Task<SunderPackageArchiveValidationResult> ValidateAsync(
        RuntimePackagePaths paths, InstalledPackageRecord package, CancellationToken token,
        IReadOnlyDictionary<InstalledPackageContentRecord, string>? replacements = null)
    {
        var result = Keys(package) is { } keys
            ? await SunderPackageArchiveInspector.ValidateExtractedProjectionSetAsync(package.InstallPath, keys, token,
                installedContentIdentity: package.ContentIdentity,
                installedUiObjects: LocalBrowserProjectionStore.InstalledObjects(paths, package, replacements))
            : await SunderPackageArchiveInspector.ValidateExtractedPackageAsync(package.InstallPath, token);
        if (result.Manifest is { } manifest) ValidateReceipt(package, manifest);
        return result;
    }

    internal static void ValidateReceipt(InstalledPackageRecord package, SunderPackageManifest manifest)
    {
        if (manifest.ManifestVersion != SunderPortableManifest.Version) return;
        if (package.SourcePackageContentIdentity != package.ContentIdentity
            || package.LocalBrowserArchiveSha256 is not null || package.RegistryBrowserSourceArchiveSha256 is not null
            || package.Provenance.SourceKind is not (InstalledPackageSourceKind.LocalArchive or InstalledPackageSourceKind.Registry)
            || package.Provenance.SourceKind == InstalledPackageSourceKind.Registry
                && (package.Provenance.SourceIdentity != package.ContentIdentity
                    || package.Provenance.SourcePackageId != package.PackageId
                    || string.IsNullOrEmpty(package.Provenance.RegistryOrigin)
                    || !PackageSensitiveCapabilityPolicy.IsSha256(package.Provenance.ProjectionFingerprint))
            || !PackageSensitiveCapabilityPolicy.IsSha256(package.Provenance.SourceIdentity)
            || package.AcquiredTargets is null)
            throw new InvalidDataException("Invalid portable release or installation evidence.");
        ValidateScope(Keys(package), manifest);
    }

    internal static async Task<SunderPackageManifest> VerifyRetainedManifestAsync(
        RuntimePackagePaths paths, InstalledPackageRecord package, CancellationToken token,
        IReadOnlyDictionary<InstalledPackageContentRecord, string>? replacements)
    {
        var validation = await ValidateAsync(paths, package, token, replacements);
        if (!validation.Success || validation.Manifest is not { } manifest || manifest.Id != package.PackageId || manifest.Version != package.Version
            || validation.ContentIndex is null || !PackageSessionPreparer.InventoryMatches(validation.ContentIndex, package.ContentInventory)
            || PackageSessionPreparer.ComputeContentIdentity(package.InstallPath) != package.ContentIdentity)
            throw new InvalidDataException($"Installed package '{package.PackageId}' differs from its retained content. {string.Join(" | ", validation.Errors)}");
        return manifest;
    }

    internal static void ValidateScope(IReadOnlyList<SunderPackageTargetKey>? keys, SunderPackageManifest manifest)
    {
        if (keys is null) return;
        if (manifest.ManifestVersion == SunderPortableManifest.Version &&
            (keys.Count != (manifest.Targets!.Count == 0 ? 0 : 1) ||
             keys.Any(key => key.Role != SunderPackageFormat.RuntimeHostRole || key.Rid != PackageTargetSelection.GetCurrentRuntimeIdentifier())))
            throw new InvalidDataException("The portable acquisition must include its exact current Worker.");
        if (keys.Count > SunderPackageFormat.MaxTargets || keys.Distinct().Count() != keys.Count
            || keys.Any(key => !IsNative(key.Role, key.Rid)
                || !SunderPackageTargetResolver.TryResolveTarget(manifest, key, out _)))
            throw new InvalidDataException("Installed projection acquisition targets do not match the complete source manifest.");
    }
}
