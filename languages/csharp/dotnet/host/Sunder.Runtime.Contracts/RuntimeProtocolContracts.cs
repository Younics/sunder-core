using System.Text.Json.Serialization;

namespace Sunder.Runtime.Contracts;

public static class RuntimeProtocol
{
    public const string Identity = "dev.sunder.runtime";
    public const int CurrentRevision = 1;
    public const int MinimumSupportedRevision = 1;
    public const int MaximumSupportedRevision = 1;
}

public static class RuntimeProtocolFeatures
{
    public const string VersionedApiV1 = "api.v1";
    public const string PackageSessionDrainingV1 = "package-session-draining.v1";
    public const string AtomicPackageSnapshotV1 = "atomic-package-snapshot.v1";
    public const string PackageStageStatusV1 = "package-stage-status.v1";
    public const string DevPackageOwnerLeasesV1 = "dev-package-owner-leases.v1";
    public const string DevPackageOwnerReleasePreflightV1 = "dev-package-owner-release-preflight.v1";
    public const string DevPackageImportsV1 = "dev-package-imports.v1";
    public const string TargetAwarePackageSnapshotsV1 = "target-aware-package-snapshots.v1";
    public const string StartupDiagnosticsV1 = "startup-diagnostics.v1";
    public const string SchemaFirstRpcV1 = "schema-first-rpc.v1";
    public const string RpcPermissionsV1 = "rpc-permissions.v1";
    public const string AppWebRpcV1 = "app-web-rpc.v1";
    public const string WorkerExecutionObservationsV1 = "worker-execution-observations.v1";
    public const string RuntimeResourcePolicyV1 = "runtime-resource-policy.v1";
    public const string PackageRuntimeRecoveryV1 = "package-runtime-recovery.v1";
    public const string OfficialRuntimeDownloadsV1 = "official-runtime-downloads.v1";
    public const string PackageInstallResumptionV1 = "package-install-resumption.v1";
    public const string ReviewedPackageUpdatesV1 = "reviewed-package-updates.v1";
    public const string QueuedPackageApprovalsV1 = "queued-package-approvals.v1";
    public const string BulkPackageUpdateDiscoveryV1 = "bulk-package-update-discovery.v1";
    public const string AppSessionReconnectV1 = "app-session-reconnect.v1";
    public const string ShellNavigationV1 = "shell-navigation.v1";
    public const string CompanionPackagesV1 = "companion-packages.v1";
    public const string CompanionBrowserV1 = "companion-browser.v1";
    public const string CompanionBrowserFileBatchesV1 = "companion-browser-file-batches.v1";
    public const string CompanionBrowserZlibV1 = "companion-browser-zlib.v1";
    public const string CompanionServicesV1 = "companion-services.v1";
    public const string CompanionMenuV1 = "companion-menu.v1";
    public const string CompanionSettingsGroupsV1 = "companion-settings-groups.v1";
    public const string CompanionManagementV1 = "companion-management.v1";
    public const string CompanionStacksV1 = "companion-stacks.v1";
    public const string CompanionWorkerSettingsV1 = "companion-worker-settings.v1";
    public const string StackLibraryV1 = "stack-library.v1";
}

public sealed record RuntimeProductVersionDiagnostics(
    string ProductName,
    string ProductVersion,
    string InformationalVersion);

public sealed record RuntimeResourceProfileDescriptor(
    string EffectiveProfileHash,
    int MaximumRpcValueBytes,
    int MaximumValueDepth,
    int MaximumValueNodes,
    int MaximumObjectMembers,
    int MaximumInlineDecodedBytes,
    int MaximumContentReferenceBytes);

public sealed record RuntimeHandshakeResponse(
    string ProtocolIdentity,
    int ProtocolRevision,
    int MinimumSupportedRevision,
    int MaximumSupportedRevision,
    Guid RuntimeInstanceId,
    IReadOnlyList<string> SupportedFeatures,
    [property: JsonPropertyOrder(2)] RuntimeProductVersionDiagnostics Product,
    [property: JsonPropertyOrder(3), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    RuntimeResourceProfileDescriptor? ResourceProfile = null)
{
    private IReadOnlyList<string> _supportedFeatures = RuntimeContractCollections.Freeze(SupportedFeatures);

    [JsonPropertyOrder(1)]
    public IReadOnlyList<string> SupportedFeatures
    {
        get => _supportedFeatures;
        init => _supportedFeatures = RuntimeContractCollections.Freeze(value);
    }
}
