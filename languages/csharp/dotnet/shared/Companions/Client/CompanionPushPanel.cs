using Avalonia;
using Avalonia.Controls;

namespace Sunder.App.Views;

// Arrange the drawer, page and shade together. A native child and the Browser
// iframe both track layout bounds. A render transform alone would leave their
// input regions at the old coordinates.
public sealed class CompanionPushPanel : Panel
{
    internal double Progress { get; private set; }
    internal double DrawerWidth => WidthFor(Bounds.Width);
    private static double WidthFor(double width) => Math.Min(332, width * .81);

    internal void Move(double progress)
    {
        Progress = Math.Clamp(progress, 0, 1);
        InvalidateArrange();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Children[0].Measure(new(WidthFor(availableSize.Width), availableSize.Height));
        Children[1].Measure(availableSize);
        Children[2].Measure(availableSize);
        return Children[1].DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var width = WidthFor(finalSize.Width);
        var shift = width * Progress;
        Children[0].Arrange(new(shift - width, 0, width, finalSize.Height));
        var page = new Rect(shift, 0, finalSize.Width, finalSize.Height);
        Children[1].Arrange(page);
        Children[2].Arrange(page);
        return finalSize;
    }
}
