using Sunder.App.Bridge;
using Sunder.Sdk.Compatibility;

namespace Sunder.Sdk.Avalonia;

/// <summary>Opens activation-owned native browser tabs for managed App package views.</summary>
[SunderSdkCapability(SunderSdkCapabilities.NativeBrowserTabsV1)]
public interface IPackageNativeBrowser
{
    /// <summary>Creates an isolated tab with no package web bridge.</summary>
    Task<IAppNativeBrowserTabV1> CreateTabAsync(CancellationToken cancellationToken = default);
}
