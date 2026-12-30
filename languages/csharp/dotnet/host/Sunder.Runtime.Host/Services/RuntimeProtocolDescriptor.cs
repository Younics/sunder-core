using System.Reflection;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.LocalState;

namespace Sunder.Runtime.Host.Services;

internal sealed class RuntimeProtocolDescriptor
{
    private static readonly IReadOnlyList<string> Features = Array.AsReadOnly(new[]
    {
        RuntimeProtocolFeatures.VersionedApiV1,
        RuntimeProtocolFeatures.PackageSessionDrainingV1,
        RuntimeProtocolFeatures.AtomicPackageSnapshotV1,
        RuntimeProtocolFeatures.PackageStageStatusV1,
        RuntimeProtocolFeatures.DevPackageOwnerLeasesV1,
        RuntimeProtocolFeatures.DevPackageOwnerReleasePreflightV1,
        RuntimeProtocolFeatures.DevPackageImportsV1,
        RuntimeProtocolFeatures.TargetAwarePackageSnapshotsV1,
        RuntimeProtocolFeatures.StartupDiagnosticsV1,
        RuntimeProtocolFeatures.SchemaFirstRpcV1,
        RuntimeProtocolFeatures.RpcPermissionsV1,
        RuntimeProtocolFeatures.AppWebRpcV1,
        RuntimeProtocolFeatures.WorkerExecutionObservationsV1,
        RuntimeProtocolFeatures.RuntimeResourcePolicyV1,
        RuntimeProtocolFeatures.PackageRuntimeRecoveryV1,
        RuntimeProtocolFeatures.OfficialRuntimeDownloadsV1,
        RuntimeProtocolFeatures.PackageInstallResumptionV1,
        RuntimeProtocolFeatures.ReviewedPackageUpdatesV1,
        RuntimeProtocolFeatures.QueuedPackageApprovalsV1,
        RuntimeProtocolFeatures.BulkPackageUpdateDiscoveryV1,
        RuntimeProtocolFeatures.AppSessionReconnectV1,
        RuntimeProtocolFeatures.ShellNavigationV1,
        RuntimeProtocolFeatures.CompanionPackagesV1,
        RuntimeProtocolFeatures.CompanionBrowserV1,
        RuntimeProtocolFeatures.CompanionBrowserFileBatchesV1,
        RuntimeProtocolFeatures.CompanionBrowserZlibV1,
        RuntimeProtocolFeatures.CompanionServicesV1,
        RuntimeProtocolFeatures.CompanionMenuV1,
        RuntimeProtocolFeatures.CompanionSettingsGroupsV1,
        RuntimeProtocolFeatures.CompanionManagementV1,
        RuntimeProtocolFeatures.CompanionStacksV1,
        RuntimeProtocolFeatures.CompanionWorkerSettingsV1,
        RuntimeProtocolFeatures.StackLibraryV1,
    });

    public RuntimeProtocolDescriptor(RuntimeResourcePolicy? resourcePolicy = null)
    {
        resourcePolicy ??= RuntimeResourcePolicies.Standard;
        var assembly = typeof(RuntimeProtocolDescriptor).Assembly;
        var informationalVersion = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        var productVersion = RuntimeHostVersion.Current;

        Handshake = new RuntimeHandshakeResponse(
            RuntimeProtocol.Identity,
            RuntimeProtocol.CurrentRevision,
            RuntimeProtocol.MinimumSupportedRevision,
            RuntimeProtocol.MaximumSupportedRevision,
            Guid.NewGuid(),
            Features,
            new RuntimeProductVersionDiagnostics(
                assembly.GetCustomAttribute<AssemblyTitleAttribute>()?.Title ?? "Sunder Runtime",
                productVersion,
                string.IsNullOrWhiteSpace(informationalVersion) ? productVersion : informationalVersion),
            new RuntimeResourceProfileDescriptor(
                RuntimeResourcePolicyContract.GetEffectiveProfileHash(resourcePolicy),
                resourcePolicy.MaximumRpcValueBytes,
                resourcePolicy.MaximumValueDepth,
                resourcePolicy.MaximumValueNodes,
                resourcePolicy.MaximumObjectMembers,
                resourcePolicy.MaximumInlineDecodedBytes,
                resourcePolicy.MaximumContentReferenceBytes));
    }

    public RuntimeHandshakeResponse Handshake { get; }

    public Guid RuntimeInstanceId => Handshake.RuntimeInstanceId;
}
