using System.Collections.Frozen;
using Sunder.Sdk.Compatibility;

namespace Sunder.Package.Format;

// Build diagnoses role mistakes early. The installing Host still checks every
// required capability against its own complete, versioned implementation profile.
internal static class SunderManagedRoleCapabilities
{
    internal static readonly FrozenSet<string> WorkerOnly = new[]
    {
        SunderSdkCapabilities.BackgroundServicesV1,
        SunderSdkCapabilities.RuntimeGenerationsV1,
        SunderSdkCapabilities.DockerEnvironmentV1,
        SunderPackageFormat.ExecutionRuntimeV1Capability,
        SunderPackageFormat.WorkerFrameworkSelectionV1Capability,
        SunderPackageFormat.WorkerProtocolV2Capability,
    }.ToFrozenSet(StringComparer.Ordinal);

    internal static readonly FrozenSet<string> AppOnly = new[]
    {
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
    }.ToFrozenSet(StringComparer.Ordinal);
}
