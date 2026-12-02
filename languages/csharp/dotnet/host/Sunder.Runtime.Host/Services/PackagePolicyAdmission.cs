using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;

namespace Sunder.Runtime.Host.Services;

internal sealed record PackagePolicySubjects(string Origin, IReadOnlyList<RegistryPackageVersionIdentity> Packages,
    IReadOnlyList<RegistryPlatformCatalogIdentity> Platforms);

internal static class PackagePolicyAdmission
{
    internal static RuntimePackageSource WithProvenance(RuntimePackageSource source, InstalledPackageRecord package)
        => source with
        {
            RegistryPolicyOrigin = package.Provenance.RegistryOrigin,
            RegistryPolicyContentIdentity = InstalledPackagePolicyRecord.Subject(package).PackageContentIdentity,
            Compatibility = package.Compatibility,
            DevelopmentImports = package.LocalImports,
            DevelopmentOmittedPackages = package.LocalImports is null ? [] : (source.Manifest?.DependsOn ?? [])
                .Where(edge => edge.Presence == "optional" && !package.DependsOn.Any(retained => retained.PackageId == edge.PackageId))
                .Select(edge => edge.PackageId!).ToArray(),
            AcquiredTargets = InstalledPackageProjection.Keys(package),
            HostRoles = source.Manifest is null ? source.HostRoles : PackageTargetSelection.GetHostRoles(source.Manifest, InstalledPackageProjection.Keys(package)),
            Dependencies = package.DependsOn.Select(value => new PackageDependencyDescriptor(value.PackageId, value.VersionRange)).ToArray(),
        };

    internal static RegistryPlatformCatalogIdentity[] Platforms(SunderPackageManifest manifest) => (manifest.ContractBundles ?? [])
        .Where(value => value?.AuthorityKind == "platform")
        .Select(value => new RegistryPlatformCatalogIdentity(value!.AuthorityId!, value.SelectedAuthorityRelease!, value.SelectedAuthorityContentIdentity!))
        .Distinct().OrderBy(RegistryActivePolicyClient.PlatformKey, StringComparer.Ordinal).ToArray();
}
