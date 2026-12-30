using Sunder.Runtime.Contracts;

namespace Sunder.Runtime.Client;

public sealed partial class RuntimeManagementClient
{
    public Task<RuntimePackageSnapshot> GetPackageSnapshotAsync(CancellationToken token = default)
        => GetRequiredAsync<RuntimePackageSnapshot>(
            "packages/snapshot",
            RuntimeProtocolFeatures.AtomicPackageSnapshotV1,
            token);

    public Task<RuntimeCompanionPackagePage> GetCompanionPackagesAsync(
        int page, CancellationToken token = default, Func<RuntimeConnectionInfo>? expectedConnection = null)
        => GetRequiredAsync<RuntimeCompanionPackagePage>(
            $"packages/companion/{page}", RuntimeProtocolFeatures.CompanionPackagesV1, token, expectedConnection);

    public Task<RuntimeCompanionMenuPage> ReadCompanionMenuAsync(RuntimeCompanionMenuRequest request,
        CancellationToken token = default, Func<RuntimeConnectionInfo>? expectedConnection = null)
        => PostAsync<RuntimeCompanionMenuRequest, RuntimeCompanionMenuPage>(
            "packages/companion/menu", request, request.IncludeSettingsGroups
                ? RuntimeProtocolFeatures.CompanionSettingsGroupsV1 : RuntimeProtocolFeatures.CompanionMenuV1,
            token, expectedConnection);

    public Task<RuntimeCompanionManagementResult> ManageCompanionAsync(RuntimeCompanionManagementCall request,
        CancellationToken token, Func<RuntimeConnectionInfo> expectedConnection)
        => PostAsync<RuntimeCompanionManagementCall, RuntimeCompanionManagementResult>(
            "packages/companion/manage", request, RuntimeProtocolFeatures.CompanionManagementV1, token, expectedConnection);

    public Task<RuntimeBrowserPage> ReadBrowserPageAsync(RuntimeBrowserPageRequest request,
        CancellationToken token = default, Func<RuntimeConnectionInfo>? expectedConnection = null)
        => PostAsync<RuntimeBrowserPageRequest, RuntimeBrowserPage>(
            "packages/companion/browser/page", request, request.BatchFiles
                ? RuntimeProtocolFeatures.CompanionBrowserFileBatchesV1 : RuntimeProtocolFeatures.CompanionBrowserV1,
            token, expectedConnection);

    public Task<RuntimeBrowserChunk> ReadBrowserChunkAsync(RuntimeBrowserChunkRequest request,
        CancellationToken token = default, Func<RuntimeConnectionInfo>? expectedConnection = null)
        => PostAsync<RuntimeBrowserChunkRequest, RuntimeBrowserChunk>(
            "packages/companion/browser/chunk", request, request.AcceptZlib
                ? RuntimeProtocolFeatures.CompanionBrowserZlibV1 : RuntimeProtocolFeatures.CompanionBrowserV1,
            token, expectedConnection);

    public Task<RuntimeBrowserServiceFrame> ExchangeBrowserServiceAsync(RuntimeBrowserServiceRequest request,
        CancellationToken token, Func<RuntimeConnectionInfo> expectedConnection)
        => PostAsync<RuntimeBrowserServiceRequest, RuntimeBrowserServiceFrame>(
            "packages/companion/browser/service", request, RuntimeProtocolFeatures.CompanionServicesV1, token, expectedConnection);

    public Task<RuntimePackageStageStatus> GetPackageStageStatusAsync(
        string stageId,
        CancellationToken token = default)
        => GetRequiredAsync<RuntimePackageStageStatus>(
            $"packages/stages/{Uri.EscapeDataString(stageId)}",
            RuntimeProtocolFeatures.PackageStageStatusV1,
            token);
}
