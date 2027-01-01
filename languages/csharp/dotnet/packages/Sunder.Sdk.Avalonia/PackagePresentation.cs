using Sunder.Sdk.Compatibility;

namespace Sunder.Sdk.Avalonia;

/// <summary>Describes the environment in which a package view is displayed.</summary>
[SunderSdkCapability(SunderSdkCapabilities.ViewsV1)]
public static class PackagePresentation
{
    /// <summary>Whether to show controls for the local Desktop workspace.</summary>
    /// <remarks>
    /// This hint grants no access. The Host checks Desktop-only services and settings
    /// against its authenticated connection. A Desktop view can still run in WebAssembly.
    /// </remarks>
    public static bool IsLocalDesktop => !OperatingSystem.IsBrowser()
        || Environment.GetEnvironmentVariable("SUNDER_UI_LOCAL_DESKTOP") == "1";
}
