using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Sunder.App.Services;
using Sunder.App.Views;
using Xunit;

namespace Sunder.App.Tests;

[Collection(HeadlessAppCollection.Name)]
public sealed class MacOsAppManagementGuideTests
{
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
            var guide = new MacOsAppManagementGuide(() => null, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
            var window = new MacOsAppManagementWindow(guide);
            window.Show();
            try
            {
                var opened = false;
                await window.OpenHelperAsync(guide.VerifyBundleAsync, () => Task.FromResult(opened = true));
                Assert.False(opened);
                Assert.False(window.Topmost);
                Assert.True(window.FindControl<TextBlock>("Problem")!.IsVisible);
                Assert.True(window.FindControl<Button>("OpenButton")!.IsEnabled);
                Assert.False(window.FindControl<Border>("DragTarget")!.IsEffectivelyVisible);
                Assert.True(guide.ShouldOffer);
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
            var guide = new MacOsAppManagementGuide(() => null, root);
            var window = new MacOsAppManagementWindow(guide);
            window.Show();
            var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var opened = false;
            var opening = window.OpenHelperAsync(_ => ready.Task, () => Task.FromResult(opened = true));
            window.Close();
            ready.SetResult(root);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
            Assert.False(opened);
            Assert.True(guide.ShouldOffer);
            return true;
        }, default);
    }

    [Theory]
    [InlineData("EnabledButton")]
    [InlineData("SkipButton")]
    [InlineData("DoneButton")]
    public async Task OnlyExplicitChoicesSuppressTheGuideAcrossLaunches(string choice)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            await HeadlessAppCollection.Session.Dispatch(async () =>
            {
                var guide = new MacOsAppManagementGuide(() => null, root.FullName);
                var window = new MacOsAppManagementWindow(guide);
                window.Show();
                try
                {
                    Assert.True(guide.ShouldOffer);
                    Assert.True(window.FindControl<Button>("OpenButton")!.IsEffectivelyVisible);
                    if (choice == "DoneButton")
                    {
                        var opened = false;
                        await window.OpenHelperAsync(_ => Task.FromResult(root.FullName), () => Task.FromResult(opened = true));
                        Assert.True(opened);
                        Assert.True(window.Topmost);
                        Assert.False(window.FindControl<Button>("OpenButton")!.IsEffectivelyVisible);
                        Assert.True(window.FindControl<Border>("DragTarget")!.IsEffectivelyVisible);
                        Assert.True(guide.ShouldOffer);
                    }
                    window.UpdateLayout();
                    foreach (var button in window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible))
                    {
                        var right = button.TranslatePoint(new Point(button.Bounds.Width, 0), window)!.Value.X;
                        Assert.InRange(right, 1, window.Bounds.Width + 1);
                    }
                    var action = window.FindControl<Button>(choice)!;
                    Assert.True(action.IsEffectivelyVisible);
                    action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.False(window.IsVisible);
                    Assert.False(new MacOsAppManagementGuide(() => null, root.FullName).ShouldOffer);
                }
                finally { if (window.IsVisible) window.Close(); }
                return true;
            }, default);
        }
        finally { root.Delete(recursive: true); }
    }
}
