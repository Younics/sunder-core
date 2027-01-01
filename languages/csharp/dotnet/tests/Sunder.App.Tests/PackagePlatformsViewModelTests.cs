using Sunder.App.ViewModels;
using Xunit;

namespace Sunder.App.Tests;

public sealed class PackagePlatformsViewModelTests
{
    [Fact]
    public void PortableViewsArePlatformIndependentAndKeepWorkerRequirements()
    {
        var ui = PackagePlatformsViewModel.Create([], "linux-arm64", "1.0.0", portableUi: true);
        Assert.True(ui.SupportsCurrentPlatform);
        Assert.Equal("Desktop and Browser UI", ui.DeviceComponents);
        Assert.Equal("All supported devices", ui.Summary);
        var hybrid = PackagePlatformsViewModel.Create([("runtime", "linux-arm64")], "linux-arm64", "1.0.0", portableUi: true);
        Assert.True(hybrid.SupportsCurrentPlatform);
        Assert.Equal("Background worker + Desktop and Browser UI", hybrid.DeviceComponents);
        var foreign = PackagePlatformsViewModel.Create([("runtime", "win-x64")], "linux-arm64", "1.0.0", portableUi: true);
        Assert.False(foreign.SupportsCurrentPlatform);
        Assert.Equal("No components for this device", foreign.DeviceComponents);
    }

    [Theory]
    [InlineData("win-x64", "Windows x64")]
    [InlineData("win-arm64", "Windows ARM64")]
    [InlineData("linux-x64", "Linux x64")]
    [InlineData("linux-arm64", "Linux ARM64")]
    [InlineData("osx-x64", "macOS Intel")]
    [InlineData("osx-arm64", "macOS Apple Silicon")]
    public void DisplaysExactPlatformNamesForSingleRolePackages(string rid, string expected)
    {
        foreach (var role in new[] { "app", "runtime" })
        {
            var view = PackagePlatformsViewModel.Create([(role, rid)], rid, "2.0.0");
            Assert.Equal(expected, view.Summary);
            Assert.True(view.SupportsCurrentPlatform);
            Assert.Contains(rid, Assert.Single(view.Roles).Platforms, StringComparison.Ordinal);
            Assert.Equal("For version 2.0.0", view.VersionText);
        }
    }

    [Fact]
    public void RequiresEveryDeclaredRoleWithoutArchitectureFallback()
    {
        var view = PackagePlatformsViewModel.Create(
            [("runtime", "win-x64"), ("runtime", "osx-arm64"), ("app", "win-x64")], "osx-arm64", "1.0.0");
        Assert.Equal("Windows x64", view.Summary);
        Assert.True(view.IsUnsupported);
        Assert.Contains("partial platform support", view.DeviceSummary, StringComparison.Ordinal);
        Assert.Equal(2, view.Roles.Count);
        Assert.Contains("macOS Apple Silicon", view.Roles.Single(role => role.Role == "Background worker").Platforms, StringComparison.Ordinal);
        Assert.False(PackagePlatformsViewModel.Create([("app", "osx-x64")], "osx-arm64", "1.0.0").SupportsCurrentPlatform);
        Assert.Equal("No platform includes all declared roles.",
            PackagePlatformsViewModel.Create([("app", "win-x64"), ("runtime", "osx-arm64")], "win-x64", "1.0.0").Summary);
    }

    [Fact]
    public void BrowserPresentationIsSeparateFromNativePlatformSupport()
    {
        var targets = new[] { ("app", "osx-arm64"), ("app", "browser-wasm") };
        var view = PackagePlatformsViewModel.Create(targets, "osx-x64", "2.0.0");
        Assert.True(view.IsUnsupported);
        Assert.Equal("macOS Apple Silicon", view.Summary);
        Assert.Equal(["Desktop UI", "Browser UI"], view.Roles.Select(r => r.Role));
        Assert.DoesNotContain("browser-wasm", view.Roles[0].Platforms);
        Assert.Null(PackagePlatformsViewModel.Create([("app", "browser-wasm")], "linux-arm64", "2.0.0").SupportsCurrentPlatform);
    }

    [Fact]
    public void MissingInformationDoesNotClaimPlatformIndependence()
    {
        var unknown = PackagePlatformsViewModel.Create(null, "linux-arm64", "1.0.0");
        Assert.Null(unknown.SupportsCurrentPlatform);
        Assert.Equal("Platform information unavailable.", unknown.Summary);
        Assert.False(unknown.HasDeviceSummary);
        var shared = PackagePlatformsViewModel.Create([], "linux-arm64", "1.0.0");
        Assert.True(shared.SupportsCurrentPlatform);
        Assert.Equal("Platform-independent — shared contracts only.", shared.Summary);
    }
}
