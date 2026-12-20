using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Sunder.App.Services;
using Sunder.App.Views;
using Sunder.Sdk.Abstractions;
using Xunit;

namespace Sunder.App.Tests;

[Collection(HeadlessAppCollection.Name)]
public sealed class MacOsAppManagementGuideTests
{
    private static (SystemPermissionsWindow Window, SystemPermissionPlatform Platform, PermissionRow Row) CreateGuide(string root)
    {
        var guide = new MacOsAppManagementGuide(() => null);
        var platform = new SystemPermissionPlatform(PermissionDesktop.Mac, root, () => guide, _ => Task.FromResult(false),
            (_, _) => Task.FromResult<bool?>(null));
        var window = new SystemPermissionsWindow(platform);
        window.UpdateRequests([new("example.package", [new(new(SystemPermission.AppManagement),
            SystemPermissionStatus.Unknown, false, true)], default)]);
        var row = Assert.Single(window.FindControl<ItemsControl>("Rows")!.Items.OfType<PermissionRow>());
        return (window, platform, row);
    }

    [Fact]
    public void SupervisorRequiresTheAppsDeveloperIdPolicyWithItsOwnIdentifier()
    {
        const string policy = "anchor apple generic and certificate 1[field.1.2.840.113635.100.6.2.6] exists and certificate leaf[subject.OU] = ABC1234567";
        const string app = "designated => identifier \"com.younics.sunder\" and ";
        Assert.Equal($"identifier \"dev.sunder.supervisor\" and {policy}",
            MacOsAppManagementGuide.SupervisorRequirement($"Executable=/Applications/Sunder.app\n{app}{policy}\n"));
        Assert.Null(MacOsAppManagementGuide.SupervisorRequirement(app + "anchor apple generic"));
        Assert.Null(MacOsAppManagementGuide.SupervisorRequirement(app + policy + " and cdhash H\"1234\""));
        Assert.Null(MacOsAppManagementGuide.SupervisorRequirement($"designated => identifier \"other\" and {policy}"));
    }

    [Theory]
    [InlineData(180, 60, 480, 450, 220, 520, 0)] // below
    [InlineData(20, 50, 520, 700, 550, 630, -90)] // right
    [InlineData(460, 50, 520, 700, 50, 630, 90)] // left
    [InlineData(180, 200, 640, 550, 300, 70, 180)] // above
    [InlineData(0, 20, 1000, 780, 10, 670, 0)] // maximized
    public void HelperFitsOnTheSettingsDisplay(int x, int y, int width, int height, int left, int top, int angle)
    {
        var (origin, arrow) = MacOsSettingsPlacement.Place(
            new PixelRect(-1000, 20, 1000, 780), new PixelRect(x - 1000, y, width, height), new PixelSize(400, 120));
        Assert.Equal(new PixelPoint(left - 1000, top), origin);
        Assert.Equal(angle, arrow);
        Assert.Equal(new PixelPoint(-700, 670), MacOsSettingsPlacement.Place(
            new PixelRect(-1000, 20, 1000, 780), null, new PixelSize(400, 120)).Origin);
    }

    [Fact]
    public async Task UnverifiedSupervisorCannotBeDraggedAndDoesNotOpenSettings()
    {
        await HeadlessAppCollection.Session.Dispatch(async () =>
        {
            var (window, platform, row) = CreateGuide(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
            window.Show();
            try
            {
                var opened = false;
                await window.OpenHelperAsync(row, platform.Supervisor!.VerifyBundleAsync, () => Task.FromResult(opened = true));
                Assert.False(opened);
                Assert.False(window.Topmost);
                Assert.True(window.FindControl<TextBlock>("Problem")!.IsVisible);
                Assert.True(window.FindControl<ItemsControl>("Rows")!.IsEnabled);
                Assert.False(window.FindControl<Border>("DragTarget")!.IsEffectivelyVisible);
                Assert.False((await platform.CheckAsync(row.Target, default)).SetupAcknowledged);
            }
            finally { window.Close(); }
            return true;
        }, default);
    }

    [Fact]
    public async Task ClosingDuringVerificationCancelsWithoutOpeningSettingsOrRememberingCompletion()
    {
        await HeadlessAppCollection.Session.Dispatch(async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            var (window, platform, row) = CreateGuide(root);
            window.Show();
            var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var opened = false;
            var opening = window.OpenHelperAsync(row, _ => ready.Task, () => Task.FromResult(opened = true));
            window.Close();
            ready.SetResult(root);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
            Assert.False(opened);
            Assert.False((await platform.CheckAsync(row.Target, default)).SetupAcknowledged);
            return true;
        }, default);
    }

    [Theory]
    [InlineData("Close", false)]
    [InlineData("Done", true)]
    public async Task OnlyExplicitCompletionSuppressesTheGuideAcrossLaunches(string choice, bool remembered)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            await HeadlessAppCollection.Session.Dispatch(async () =>
            {
                var (window, platform, row) = CreateGuide(root.FullName);
                window.Show();
                try
                {
                    Assert.False((await platform.CheckAsync(row.Target, default)).SetupAcknowledged);
                    Assert.True(window.FindControl<ItemsControl>("Rows")!.IsEffectivelyVisible);
                    if (choice == "Done")
                    {
                        var opened = false;
                        await window.OpenHelperAsync(row, _ => Task.FromResult(root.FullName), () => Task.FromResult(opened = true));
                        Assert.True(opened);
                        Assert.True(window.Topmost);
                        Assert.False(window.FindControl<ItemsControl>("Rows")!.IsEffectivelyVisible);
                        Assert.True(window.FindControl<Border>("DragTarget")!.IsEffectivelyVisible);
                        Assert.False((await platform.CheckAsync(row.Target, default)).SetupAcknowledged);
                    }
                    window.UpdateLayout();
                    foreach (var button in window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible))
                    {
                        var right = button.TranslatePoint(new Point(button.Bounds.Width, 0), window)!.Value.X;
                        Assert.InRange(right, 1, window.Bounds.Width + 1);
                    }
                    var buttons = window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();
                    if (choice == "Done")
                    {
                        Assert.Equal(["Show in Finder", "Done"], buttons.Select(b => b.Content));
                        window.FindControl<Button>("DoneButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    else
                    {
                        Assert.Single(buttons, button => Equals("Open Settings", button.Content));
                        Assert.DoesNotContain(buttons, button => Equals("Already enabled", button.Content));
                        window.Close();
                    }
                    Assert.False(window.IsVisible);
                    var fresh = new SystemPermissionPlatform(PermissionDesktop.Mac, root.FullName,
                        () => platform.Supervisor, _ => Task.FromResult(false), (_, _) => Task.FromResult<bool?>(null));
                    var result = await fresh.CheckAsync(row.Target, default);
                    Assert.Equal(remembered, result.SetupAcknowledged);
                    Assert.Equal(SystemPermissionStatus.Unknown, result.Status);
                }
                finally { if (window.IsVisible) window.Close(); }
                return true;
            }, default);
        }
        finally { root.Delete(recursive: true); }
    }
}
