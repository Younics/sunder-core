using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;

namespace Sunder.App.Services;

public interface IRuntimeClient : IDisposable;

public interface IRuntimeConnectionClient : IRuntimeClient
{
    Task<SystemStatusResponse?> GetSystemStatusAsync(CancellationToken cancellationToken = default);
    Task<bool> IsRuntimeHealthyAsync(CancellationToken cancellationToken = default);
    Task ShutdownAsync(CancellationToken cancellationToken = default);
}

public interface IRuntimeEventClient : IRuntimeClient
{
    Task<RuntimeEventSnapshot> GetRuntimeEventSnapshotAsync(long afterSequenceId = 0, CancellationToken cancellationToken = default);
    IAsyncEnumerable<RuntimeEventDescriptor> StreamRuntimeEventsAsync(long afterSequenceId, CancellationToken cancellationToken = default);
}

public interface IRuntimeHandshakeClient : IRuntimeClient
{
    Task<RuntimeHandshakeResponse> GetRuntimeHandshakeAsync(CancellationToken cancellationToken = default);
}

public interface IRuntimeDevPackageOwnerClient : IRuntimeHandshakeClient
{
    Task<DevPackageOwnerLeaseResponse> ReplaceDevPackageOwnerAsync(string ownerId, DevPackageOwnerMutationRequest request, CancellationToken cancellationToken = default);
    Task<DevPackageOwnerLeaseResponse> HeartbeatDevPackageOwnerAsync(string ownerId, DevPackageOwnerHeartbeatRequest request, CancellationToken cancellationToken = default);
    Task ReleaseDevPackageOwnerAsync(string ownerId, DevPackageOwnerReleaseRequest request, CancellationToken cancellationToken = default);
}

public interface IRuntimeSnapshotClient : IRuntimeClient
{
    Task<RuntimePackageSnapshot> GetRuntimePackageSnapshotAsync(CancellationToken cancellationToken = default);
}

public interface IRuntimeStartupClient :
    IRuntimeConnectionClient,
    IRuntimeSnapshotClient,
    IRuntimeDevPackageOwnerClient,
    IRuntimePackageUiClient;

public interface IRuntimeLogClient : IRuntimeClient
{
    Task<PackageLogSnapshot> GetPackageLogSnapshotAsync(long afterSequenceId = 0, int limit = 500, CancellationToken cancellationToken = default);
    IAsyncEnumerable<PackageLogEntryDescriptor> StreamPackageLogsAsync(long afterSequenceId, CancellationToken cancellationToken = default);
}

public interface IRuntimePackageSessionClient : IRuntimeClient
{
    Task<IReadOnlyList<ActivePackageDescriptor>> GetActivePackagesAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SessionPackageDescriptor>> GetSessionPackagesAsync(CancellationToken cancellationToken = default);
}

public interface IRuntimePackageUiClient : IRuntimeClient
{
    Task<IReadOnlyList<PackageUiSnapshotDescriptor>> GetActivePackageUiSnapshotsAsync(string appRid, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PackageUiSnapshotDescriptor>> GetStagedPackageUiSnapshotsAsync(string stageId, string appRid, CancellationToken cancellationToken = default);
    Task DownloadPackageUiSnapshotAsync(PackageUiSnapshotDescriptor snapshot, Stream destination, CancellationToken cancellationToken = default);
    Uri CreatePackageAssetUri(string packageId, string assetPath);
}

public interface IRuntimeContentTransferClient : IRuntimeClient
{
    Task<ContentUploadDescriptor> UploadPackageAsync(string packagePath, CancellationToken cancellationToken = default);
    Task<ContentUploadDescriptor> UploadStackAsync(string stackPath, CancellationToken cancellationToken = default);
    Task<ContentUploadDescriptor> UploadStackMediaAsync(string mediaPath, string contentType, CancellationToken cancellationToken = default);
    Task DownloadContentAsync(ContentDownloadDescriptor download, string destinationPath, CancellationToken cancellationToken = default);
}

public interface IRuntimePackageStoreClient : IRuntimeClient
{
    Task<IReadOnlyList<InstalledPackageDescriptor>> GetInstalledPackagesAsync(CancellationToken cancellationToken = default);
    Task<PackageUninstallPlan> GetPackageUninstallPlanAsync(string packageId, CancellationToken cancellationToken = default);
    Task<PackageStoreStageResult> StagePackageStoreChangesAsync(PackageStoreStageRequest request, CancellationToken cancellationToken = default);
    Task<PackageOperationResult> CommitPackageStoreStageAsync(string stageId, CancellationToken cancellationToken = default);
    Task<RuntimePackageStageStatus> GetPackageStoreStageStatusAsync(string stageId, CancellationToken cancellationToken = default);
    Task DiscardPackageStoreStageAsync(string stageId, CancellationToken cancellationToken = default);
}

public interface IRuntimeExecutionRuntimeClient : IRuntimeClient
{
    Task<IReadOnlyList<InstalledExecutionRuntimeSummary>> GetExecutionRuntimesAsync(
        CancellationToken cancellationToken = default);
    Task<RuntimeExecutionRuntimeImpact> GetExecutionRuntimeImpactAsync(
        RuntimeExecutionRuntimeIdentity identity,
        CancellationToken cancellationToken = default);
    Task<RuntimeExecutionRuntimeOperationResult> RepairExecutionRuntimeAsync(
        RuntimeExecutionRuntimeIdentity identity,
        RuntimeExecutionRuntimeImpact impact,
        CancellationToken cancellationToken = default);
}

public interface IRuntimePackageSettingsClient : IRuntimeClient
{
    Task<IReadOnlyList<PackageSettingsSchemaDescriptor>> GetPackageSettingsSchemasAsync(CancellationToken cancellationToken = default);
    Task<PackageSettingsValuesResponse?> GetPackageSettingsValuesAsync(string packageId, CancellationToken cancellationToken = default);
    Task SavePackageSettingsValuesAsync(string packageId, IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken = default);
}

public interface IRuntimePackageAuthClient : IRuntimeClient
{
    Task<PackageAuthStatusResponse?> GetPackageAuthStatusAsync(string packageId, CancellationToken cancellationToken = default);
    Task<PackageAuthSessionStartResponse?> StartPackageAuthAsync(string packageId, CancellationToken cancellationToken = default);
    Task<PackageAuthSessionStatusResponse?> GetPackageAuthSessionStatusAsync(string packageId, string authSessionId, CancellationToken cancellationToken = default);
    Task<PackageAuthStatusResponse?> DisconnectPackageAuthAsync(string packageId, CancellationToken cancellationToken = default);
}

public interface IRuntimeRpcManagementClient : IRuntimeClient
{
    Task<RuntimeRpcCatalogSnapshot> GetRpcCatalogAsync(CancellationToken cancellationToken = default);
    Task<RuntimeRpcCatalogEventPage> GetRpcCatalogEventsAsync(long afterRevision, long afterSequence, CancellationToken cancellationToken = default);
    Task<RuntimeRpcPermissionSnapshot> GetRpcPermissionsAsync(CancellationToken cancellationToken = default);
    Task<RuntimeRpcPermissionSnapshot> GrantRpcPermissionAsync(RuntimeRpcPermissionKey key, CancellationToken cancellationToken = default);
    Task<RuntimeRpcPermissionSnapshot> RevokeRpcPermissionAsync(RuntimeRpcPermissionKey key, CancellationToken cancellationToken = default);
}

public interface IRuntimeStackClient : IRuntimeClient
{
    Task<RuntimeStackExportDiscoveryResponse> ListStackExportItemsAsync(CancellationToken cancellationToken = default);
    Task<RuntimeStackExportResponse> ExportStackAsync(RuntimeStackExportRequest request, CancellationToken cancellationToken = default);
    Task<RuntimeStackImportPreviewResponse> PreviewStackImportAsync(RuntimeStackImportPreviewRequest request, CancellationToken cancellationToken = default);
    Task<RuntimeStackImportResponse> ImportStackAsync(RuntimeStackImportRequest request, CancellationToken cancellationToken = default);
    Task DiscardStackImportPlanAsync(string planId, CancellationToken cancellationToken = default);
}

public interface IRuntimeRegistryAuthClient : IRuntimeClient
{
    Task<RuntimeRegistryAuthStartResponse> StartRegistryAuthAsync(RuntimeRegistryAuthStartRequest request, CancellationToken cancellationToken = default);
    Task<RuntimeRegistryAuthSessionStatus?> GetRegistryAuthSessionAsync(string sessionId, CancellationToken cancellationToken = default);
    Task<RuntimeRegistryAuthStatus> GetRegistryAuthStatusAsync(string registryOrigin, CancellationToken cancellationToken = default);
    Task<RuntimeRegistryAuthStatus> LogoutRegistryAsync(string registryOrigin, CancellationToken cancellationToken = default);
}

public interface IRuntimeRegistryPackageClient : IRuntimePackageRuntimePrerequisiteClient
{
    Task<RuntimeRegistryResolveInstallPlanResponse> ResolveRegistryPackagePlanAsync(RuntimeRegistryPackageBatchRequest request, CancellationToken cancellationToken = default);
    Task<RuntimeRegistryPackageChangeResult> InstallRegistryPackageAsync(RuntimeRegistryPackageRequest request, CancellationToken cancellationToken = default);
    Task<RuntimeRegistryPackageChangeResult> ApplyRegistryPackagePlanAsync(RuntimeRegistryPackageBatchRequest request, CancellationToken cancellationToken = default);
    Task<RuntimeRegistryPackageChangeResult> UpdateRegistryPackagesAsync(RuntimeRegistryUpdateRequest request, CancellationToken cancellationToken = default);
    Task<RuntimeRegistryPackageChangeResult> AdoptRegistryPackageSourceAsync(RuntimeRegistrySourceAdoptionRequest request, CancellationToken cancellationToken = default);
    Task<RegistryPackageStarResponse> SetRegistryPackageStarAsync(RuntimeRegistryStarRequest request, CancellationToken cancellationToken = default);
}

public interface IRuntimeRegistryStackClient : IRuntimeClient
{
    Task<RegistryStackStarResponse> SetRegistryStackStarAsync(RuntimeRegistryStarRequest request, CancellationToken cancellationToken = default);
    Task<RegistryPublishStackResponse> PublishRegistryStackAsync(RuntimeRegistryPublishRequest request, CancellationToken cancellationToken = default);
    Task<RegistryStackManagementOperationResponse> SetRegistryStackVisibilityAsync(RuntimeRegistryStackVisibilityRequest request, CancellationToken cancellationToken = default);
}

public interface IRuntimeShellClient :
    IRuntimeConnectionClient,
    IRuntimeSnapshotClient,
    IRuntimePackageSessionClient,
    IRuntimePackageUiClient;

public interface IRuntimePackageChangeClient :
    IRuntimePackageUploadRetentionClient,
    IRuntimeContentTransferClient,
    IRuntimePackageStoreClient,
    IRuntimeRegistryPackageClient;

public interface IRuntimePackageUpdateClient : IRuntimeClient
{
    Task<IReadOnlyList<RuntimePackageUpdateObservation>?> DiscoverPackageUpdatesAsync(CancellationToken token);
    Task<IReadOnlyList<InstalledPackageDescriptor>> GetInstalledPackagesAsync(CancellationToken cancellationToken = default);
    Task<RuntimeRegistryResolveInstallPlanResponse> ResolveRegistryPackagePlanAsync(RuntimeRegistryPackageBatchRequest request, CancellationToken cancellationToken = default);
}

public interface IRuntimePackagesClient :
    IRuntimePackageSessionClient,
    IRuntimePackageUiClient,
    IRuntimePackageChangeClient,
    IRuntimeExecutionRuntimeClient
{
    Task<PackageInformationDescriptor?> GetPackageInformationAsync(string packageId, CancellationToken cancellationToken = default);
}

public interface IRuntimeStacksClient :
    IRuntimeStackClient,
    IRuntimeContentTransferClient,
    IRuntimePackageSessionClient,
    IRuntimePackageUiClient,
    IRuntimePackageStoreClient,
    IRuntimeRegistryPackageClient,
    IRuntimeRegistryStackClient;

public interface IRuntimeApiClient :
    IRuntimeExecutionRuntimeManagementClient,
    IRuntimeStartupClient,
    IRuntimeConnectionClient,
    IRuntimeSnapshotClient,
    IRuntimeEventClient,
    IRuntimeDevPackageOwnerClient,
    IRuntimeLogClient,
    IRuntimePackageSessionClient,
    IRuntimePackageUiClient,
    IRuntimeContentTransferClient,
    IRuntimePackageStoreClient,
    IRuntimePackageSettingsClient,
    IRuntimePackageAuthClient,
    IRuntimeStackClient,
    IRuntimeRegistryAuthClient,
    IRuntimeRegistryPackageClient,
    IRuntimeRegistryStackClient,
    IRuntimeShellClient,
    IRuntimePackageChangeClient,
    IRuntimePackageUpdateClient,
    IRuntimePackagesClient,
    IRuntimeStacksClient;
