using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Sdk.Compatibility;
using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.Reflection;

namespace Sunder.Package.Hosting;

public static class PackageHostCompatibility
{
    private static readonly string[] SharedCapabilities =
    [
        SunderSdkCapabilities.DevelopmentToolchainV1,
        SunderSdkCapabilities.CoreV1,
        SunderSdkCapabilities.PackagingV1,
        SunderSdkCapabilities.ContributionsV1,
        SunderSdkCapabilities.SettingsSchemaV1,
        SunderSdkCapabilities.SettingsV1,
        SunderSdkCapabilities.StorageV1,
        SunderSdkCapabilities.StorageKeyMigrationV1,
        SunderSdkCapabilities.RoleLocalWorkspaceV1,
        SunderSdkCapabilities.SecretsV1,
        SunderSdkCapabilities.LoggingV1,
        SunderSdkCapabilities.RpcV1,
        SunderSdkCapabilities.RpcConsumerRequirementsV1,
        SunderSdkCapabilities.PackageApiSelectionV1,
        SunderSdkCapabilities.ManagedRpcClientV1,
        SunderSdkCapabilities.RpcCallOwnershipV1,
        SunderSdkCapabilities.RpcExtendedDeadlineV1,
        SunderSdkCapabilities.StacksV1,
        SunderSdkCapabilities.StacksRpcV1,
        SunderSdkCapabilities.CallbacksV1,
        SunderSdkCapabilities.AuthV1,
    ];

    private static readonly FrozenSet<string> WorkerCapabilities = SharedCapabilities
        .Concat(SunderManagedRoleCapabilities.WorkerOnly).ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> NativeWorkerCapabilities = WorkerCapabilities
        .Where(id => id is not (SunderPackageFormat.ExecutionRuntimeV1Capability
            or SunderPackageFormat.WorkerFrameworkSelectionV1Capability or SunderSdkCapabilities.ManagedRpcClientV1))
        .Append(SunderPackageFormat.NativeWorkerV1Capability).ToFrozenSet(StringComparer.Ordinal);

    public static IReadOnlyDictionary<string, bool> WorkerV2CapabilityClassification { get; } =
        new ReadOnlyDictionary<string, bool>(WorkerCapabilities.Concat(SunderManagedRoleCapabilities.AppOnly)
            .ToDictionary(static id => id, WorkerCapabilities.Contains, StringComparer.Ordinal));

    private static string Metadata(string name) => typeof(PackageHostCompatibility).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Single(value => value.Key == name).Value!;

    public static IReadOnlyList<PackageImplementationProfile> SupportedProfiles { get; } = Array.AsReadOnly<PackageImplementationProfile>(
    [
        new("runtime", "worker", new[] { 1 }.ToFrozenSet(), WorkerCapabilities,
            SunderToolchainPolicy.DotNetRuntimeMajors.Select(major => $"net{major}.0")
                .Concat(SunderToolchainPolicy.NodeRuntimeMajors.Select(major => $"node{major}"))
                .ToFrozenSet(StringComparer.Ordinal)),
        new("runtime", SunderPackageFormat.NativeWorkerTargetKind, new[] { 1 }.ToFrozenSet(),
            NativeWorkerCapabilities, Array.Empty<string>().ToFrozenSet(StringComparer.Ordinal)),
        new("app", "avalonia", new[] { 1 }.ToFrozenSet(),
            SharedCapabilities.Concat(SunderManagedRoleCapabilities.AppOnly).Append("app-bridge.v1").ToFrozenSet(StringComparer.Ordinal),
            new[] { Metadata("AppTargetFramework") }.ToFrozenSet(StringComparer.Ordinal), Metadata("AppAvaloniaVersion")),
        new("app", "web", new[] { 1 }.ToFrozenSet(),
            new[] { "core.v1", "views.v1", "web-bridge.v1", "rpc.v1", "rpc.consumer-requirements.v1", "rpc.call-ownership.v1",
                "rpc.extended-deadline.v1", SunderSdkCapabilities.PackageApiSelectionV1, SunderSdkCapabilities.SystemPermissionsV1 }.ToFrozenSet(StringComparer.Ordinal),
            Array.Empty<string>().ToFrozenSet(StringComparer.Ordinal)),
    ]);

    public static RegistryClientCompatibilityProfile CreateRegistryProfile(string rid)
        => new(SupportedProfiles.Select(profile => new RegistrySupportedPackageProfile(
            profile.Role, profile.Kind, profile.Kind switch
            {
                SunderPackageFormat.NativeWorkerTargetKind => [SunderPortableManifest.Version],
                SunderPackageFormat.WorkerTargetKind =>
                    [SunderPackageFormat.CurrentManifestVersion, SunderPackageFormat.BrowserManifestVersion, SunderPortableManifest.Version],
                _ => [SunderPackageFormat.CurrentManifestVersion, SunderPackageFormat.BrowserManifestVersion],
            },
            profile.SdkMajors.Order().ToArray(),
            profile.HostCapabilities.Order(StringComparer.Ordinal).ToArray(), profile.TargetFrameworks.Order(StringComparer.Ordinal).ToArray(),
            profile.AvaloniaVersion))
            .Append(new(SunderUiDeclaration.Role, SunderUiInventory.Protocol, [SunderPortableManifest.Version], [],
                SunderUiDeclaration.SupportedCapabilities.Order(StringComparer.Ordinal).ToArray(), []))
            .ToArray(), rid);

    public static IReadOnlyList<string> Validate(
        string? packageId,
        SunderPackageTargetKey targetKey,
        SunderPackageTargetManifest target)
        => Validate(packageId, targetKey, target, SupportedProfiles);

    public static IReadOnlyList<string> Validate(string? packageId, SunderPackageTargetKey targetKey,
        SunderPackageTargetManifest target, IReadOnlyList<PackageImplementationProfile> profiles)
    {
        IReadOnlyList<string>? closest = null;
        foreach (var profile in profiles.Where(profile => profile.Role == targetKey.Role && profile.Kind == target.Kind))
        {
            var errors = profile.Validate(target);
            if (errors.Count == 0) return errors;
            if (closest is null || errors.Count < closest.Count) closest = errors;
        }
        return closest ?? [$"Package '{packageId ?? "unknown"}' target '{targetKey}' has no supported SDK/protocol profile."];
    }

}
