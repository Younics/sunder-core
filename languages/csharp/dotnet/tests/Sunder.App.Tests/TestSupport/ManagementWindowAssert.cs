using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sunder.App.Services;
using Sunder.App.Themes;
using Sunder.App.Views.Controls;
using Xunit;

namespace Sunder.App.Tests.TestSupport;

internal static class ManagementWindowAssert
{
    public static async Task CheckLayoutsAsync(Window window, Action? checkContent = null, string? state = null,
        Action<SunderThemeDefinition>? selectTheme = null)
    {
        var themes = new ThemeManager(Application.Current!);
        foreach (var theme in themes.AvailableThemes)
        {
            if (selectTheme is null) themes.ApplyTheme(theme.Id);
            else selectTheme(theme);
            foreach (var width in new[] { 1040, 360 })
            {
                window.Width = width;
                window.Height = width == 360 ? 580 : 760;
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                Assert.Equal(width, window.Bounds.Width);
                Assert.Equal(theme.Variant, window.ActualThemeVariant);
                var footer = window.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("window-footer"));
                Assert.Same(Application.Current!.Resources["Sunder.Brush.Surface.Base"], footer.Background);
                foreach (var button in footer.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible))
                {
                    var origin = button.TranslatePoint(default, window)!.Value;
                    Assert.True(origin.X >= 0 && origin.Y >= 0 && origin.X + button.Bounds.Width <= width + 1
                        && origin.Y + button.Bounds.Height <= window.Bounds.Height + 1,
                        $"{window.Title}: footer action '{button.Content}' is outside the window at {origin}, {button.Bounds.Size}.");
                }
                foreach (var scroll in window.GetVisualDescendants().OfType<ScrollViewer>().Where(scroll =>
                             scroll.IsEffectivelyVisible && scroll.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled
                             && !scroll.GetVisualAncestors().OfType<ScrollViewer>().Any()))
                {
                    Assert.True(scroll.Extent.Width <= scroll.Viewport.Width + 1,
                        $"{window.Title} at {width}: {scroll.Name} extent {scroll.Extent}, viewport {scroll.Viewport}.");
                }
                checkContent?.Invoke();
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                if (Environment.GetEnvironmentVariable("SUNDER_LAYOUT_CAPTURE_DIRECTORY") is { Length: > 0 } directory)
                {
                    Directory.CreateDirectory(directory);
                    var name = string.Join("-", new[] { window.GetType().Name, state, theme.Id, width.ToString() }.OfType<string>());
                    frame.Save(Path.Combine(directory, name + ".png"), new PngBitmapEncoderOptions());
                }
            }
        }
    }

    public static void CheckMarketplaceSidebar(Window window, ColumnDefinition sidebar, System.Windows.Input.ICommand refreshCommand)
    {
        window.UpdateLayout();
        var controls = window.GetVisualDescendants().OfType<Control>().Where(control => control.IsEffectivelyVisible).ToList();
        var refresh = controls.OfType<Button>().Single(button => button.Command == refreshCommand);
        var tabs = controls.OfType<Button>().Where(button => button.Classes.Contains("settings-nav-button")).ToArray();
        var sort = controls.OfType<SunderComboBox>().Single();
        var registry = controls.OfType<Expander>().Single(expander => Equals(expander.Header, "Registry"));
        var sortArrow = sort.GetVisualDescendants().OfType<PathIcon>().Single(icon => icon.Name == "DropDownGlyph");
        var registryArrow = registry.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single(icon => icon.Name == "ExpandCollapseChevron");
        var arrowBorder = Assert.IsType<Border>(registryArrow.GetVisualParent());
        Point Center(Control control) => control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        double Right(Control control) => control.TranslatePoint(new Point(control.Bounds.Width, 0), window)!.Value.X;
        Assert.Equal(2, tabs.Length);
        var originalWidth = sidebar.Width;
        foreach (var width in new[] { new GridLength(sidebar.MinWidth), originalWidth })
        {
            sidebar.Width = width;
            window.UpdateLayout();
            Assert.All(tabs, tab =>
            {
                Assert.True(tab.Bounds.Width > 0);
                Assert.InRange(Math.Abs(Center(tab).Y - Center(refresh).Y), 0, 1);
                Assert.True(Right(tab) <= Right(refresh) - refresh.Bounds.Width);
            });
            Assert.InRange(Math.Abs(Right(refresh) - Right(sort)), 0, 1);
            Assert.InRange(Math.Abs(Center(sortArrow).X - Center(registryArrow).X), 0, 0.5);
        }
        window.MouseMove(Center(registryArrow));
        Assert.True(arrowBorder.IsPointerOver);
        Assert.Equal(0, Assert.IsAssignableFrom<ISolidColorBrush>(arrowBorder.Background).Color.A);
        var header = registry.GetVisualDescendants().OfType<ToggleButton>().Single();
        Click(window, header);
        Assert.True(registry.IsExpanded);
        Assert.True(Assert.IsType<TextBox>(registry.Content).IsEffectivelyVisible);
        Click(window, header);
    }

    public static void Click(Window window, Control control)
    {
        control.BringIntoView();
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        Assert.True(control.IsEffectivelyVisible && control.IsEffectivelyEnabled && new Rect(window.Bounds.Size).Contains(center));
        window.MouseMove(center);
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        window.UpdateLayout();
    }
}
