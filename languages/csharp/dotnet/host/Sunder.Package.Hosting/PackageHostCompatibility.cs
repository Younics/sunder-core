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
        SunderSdkCapabilities.RpcCallOwnershipV1,
        SunderSdkCapabilities.RpcExtendedDeadlineV1,
        SunderSdkCapabilities.StacksV1,
        SunderSdkCapabilities.StacksRpcV1,
        SunderSdkCapabilities.CallbacksV1,
        SunderSdkCapabilities.AuthV1,
    ];

    private static readonly FrozenSet<string> WorkerCapabilities = SharedCapabilities.Concat(
    [
        SunderSdkCapabilities.BackgroundServicesV1,
        SunderSdkCapabilities.RuntimeGenerationsV1,
        SunderSdkCapabilities.DockerEnvironmentV1,
        SunderPackageFormat.ExecutionRuntimeV1Capability,
        SunderPackageFormat.WorkerFrameworkSelectionV1Capability,
        SunderPackageFormat.WorkerProtocolV2Capability,
    ]).ToFrozenSet(StringComparer.Ordinal);

    private static readonly string[] AvaloniaCapabilities =
    [
        SunderSdkCapabilities.ViewsV1,
        SunderSdkCapabilities.SettingsViewsV1,
        SunderSdkCapabilities.SettingsNavigationV1,
        SunderSdkCapabilities.PackageDevelopmentV1,
        SunderSdkCapabilities.PackageDevelopmentRevisionsV1,
        SunderSdkCapabilities.PackageDevelopmentReloadV1,
        SunderSdkCapabilities.PackageDevelopmentLogsV1,
        SunderSdkCapabilities.PackageDevelopmentLogQueriesV1,
        SunderSdkCapabilities.PackageDevelopmentViewsV1,
        SunderSdkCapabilities.PackageDevelopmentFeedbackV1,
        SunderSdkCapabilities.WorkerExecutionObservationsV1,
        SunderSdkCapabilities.PackageLogNavigationV1,
        SunderSdkCapabilities.AppStateUpdatesV1,
        SunderSdkCapabilities.AppActivationServicesV1,
        SunderSdkCapabilities.NativeBrowserTabsV1,
        SunderSdkCapabilities.SystemPermissionsV1,
        SunderSdkCapabilities.BackgroundProcessesV1,
        SunderSdkCapabilities.NotificationsV1,
        SunderSdkCapabilities.ShellViewV1,
        SunderSdkCapabilities.ViewNavigationPreparationV1,
        SunderSdkCapabilities.ThemingV1,
    ];

    public static IReadOnlyDictionary<string, bool> WorkerV2CapabilityClassification { get; } =
        new ReadOnlyDictionary<string, bool>(WorkerCapabilities.Concat(AvaloniaCapabilities)
            .ToDictionary(static id => id, WorkerCapabilities.Contains, StringComparer.Ordinal));

    private static string Metadata(string name) => typeof(PackageHostCompatibility).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Single(value => value.Key == name).Value!;

    public static IReadOnlyList<PackageImplementationProfile> SupportedProfiles { get; } = Array.AsReadOnly<PackageImplementationProfile>(
    [
        new("runtime", "worker", new[] { 1 }.ToFrozenSet(), WorkerCapabilities,
            SunderToolchainPolicy.DotNetRuntimeMajors.Select(major => $"net{major}.0")
                .Concat(SunderToolchainPolicy.NodeRuntimeMajors.Select(major => $"node{major}"))
                .ToFrozenSet(StringComparer.Ordinal)),
        new("app", "avalonia", new[] { 1 }.ToFrozenSet(),
            SharedCapabilities.Concat(AvaloniaCapabilities).Append("app-bridge.v1").ToFrozenSet(StringComparer.Ordinal),
            new[] { Metadata("AppTargetFramework") }.ToFrozenSet(StringComparer.Ordinal), Metadata("AppAvaloniaVersion")),
        new("app", "web", new[] { 1 }.ToFrozenSet(),
            new[] { "core.v1", "views.v1", "web-bridge.v1", "rpc.v1", "rpc.consumer-requirements.v1", "rpc.call-ownership.v1",
                "rpc.extended-deadline.v1", SunderSdkCapabilities.SystemPermissionsV1 }.ToFrozenSet(StringComparer.Ordinal),
            Array.Empty<string>().ToFrozenSet(StringComparer.Ordinal)),
    ]);

    public static RegistryClientCompatibilityProfile CreateRegistryProfile(string rid)
        => new(SupportedProfiles.Select(profile => new RegistrySupportedPackageProfile(
            profile.Role, profile.Kind, [SunderPackageFormat.CurrentManifestVersion, SunderPackageFormat.BrowserManifestVersion],
            profile.SdkMajors.Order().ToArray(),
            profile.HostCapabilities.Order(StringComparer.Ordinal).ToArray(), profile.TargetFrameworks.Order(StringComparer.Ordinal).ToArray(),
            profile.AvaloniaVersion)).ToArray(), rid);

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
