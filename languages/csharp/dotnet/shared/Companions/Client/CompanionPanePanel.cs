using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Sunder.App.ViewModels;
using Sunder.Companions;

namespace Sunder.App.Views;

// The five presenters stay mounted when a neighbouring pane opens or closes.
// Resize preferences belong to this screen; compression never overwrites them.
public sealed class CompanionPanePanel : Panel
{
    internal readonly record struct Sizes(double Left, double Right, double Height, double Lower);
    private IPointer? _pointer;
    private int _split;
    private Point _origin;
    private Sizes _start;
    private Sizes _visible;
    private CompanionDimensions? _pending;
    private RemoteHostsViewModel? Model => DataContext as RemoteHostsViewModel;
    internal event Action<bool>? Resizing;

    internal static Sizes Fit(Size size, CompanionDimensions preferred, bool left, bool right, bool lowerLeft, bool lowerRight)
    {
        var w = size.Width;
        var h = size.Height;
        var count = (left ? 1 : 0) + (right ? 1 : 0);
        var space = w - 4 * count - 320;
        var l = left ? preferred.Left ?? Math.Min(280, Math.Round(w * .233, MidpointRounding.AwayFromZero)) : 0;
        var r = right ? preferred.Right ?? Math.Min(280, Math.Round(w * .25, MidpointRounding.AwayFromZero)) : 0;
        if (l + r > space)
        {
            var range = l + r - 180 * count;
            var factor = Math.Max(0, (space - 180 * count) / Math.Max(1, range));
            if (left) l = Math.Round(180 + (l - 180) * factor);
            if (right) r = Math.Max(180, Math.Min(space - l, Math.Round(180 + (r - 180) * factor)));
        }
        var bottom = lowerLeft || lowerRight ? Math.Min(Math.Max(0, h - 4),
            Math.Max(96, Math.Min(h - 225, Math.Round(preferred.Height * h)))) : 0;
        var lower = lowerLeft && lowerRight ? Math.Max(0, Math.Round((w - 4) * preferred.Lower, MidpointRounding.AwayFromZero)) : lowerLeft ? w : 0;
        return new(l, r, bottom, lower);
    }

    private Rect[] Layout(Size size)
    {
        var left = Children[0].IsVisible;
        var right = Children[2].IsVisible;
        var lo = Children[3].IsVisible;
        var ro = Children[4].IsVisible;
        var (l, r, b, d) = _visible = Fit(size, _pending ?? Model?.Dimensions ?? new(), left, right, lo, ro);
        var x = l + (left ? 4 : 0);
        var end = size.Width - r;
        var y = size.Height - b;
        var top = Math.Max(0, y - (lo || ro ? 4 : 0));
        var start = d + (lo && ro ? 4 : 0);
        return [
            new(0, 0, l, top), new(x, 0, Math.Max(0, end - x - (right ? 4 : 0)), top),
            new(end, 0, r, top), new(0, y, Math.Max(0, d), b), new(start, y, Math.Max(0, size.Width - start), b),
            new(l, 0, left ? 4 : 0, top), new(end - 4, 0, right ? 4 : 0, top),
            new(0, top, size.Width, lo || ro ? 4 : 0), new(d, y, lo && ro ? 4 : 0, b),
        ];
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count != 9 || !double.IsFinite(availableSize.Width + availableSize.Height)) return default;
        var boxes = Layout(availableSize);
        for (var i = 0; i < boxes.Length; ++i) Children[i].Measure(boxes[i].Size);
        return availableSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count != 9) return finalSize;
        var boxes = Layout(finalSize);
        for (var i = 0; i < boxes.Length; ++i) Children[i].Arrange(boxes[i]);
        return finalSize;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_pointer is not null || e.Source is not Control target || Children.IndexOf(target) is not (>= 5 and <= 8)
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        target.Focus();
        _split = Children.IndexOf(target);
        if (e.ClickCount == 2 && Model is { } model)
        {
            var size = model.Dimensions;
            model.ResizePanes(_split switch
            {
                5 => size with { Left = null },
                6 => size with { Right = null },
                7 => size with { Height = .28 },
                _ => size with { Lower = .5 },
            });
            InvalidateMeasure();
            e.Handled = true;
            return;
        }
        _start = _visible;
        _origin = e.GetPosition(this);
        _pointer = e.Pointer;
        _pointer.Capture(this);
        target.Classes.Add("resizing");
        Resizing?.Invoke(true);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (e.Pointer != _pointer) return;
        var delta = e.GetPosition(this) - _origin;
        Resize(_split, _start, _split == 7 ? delta.Y : delta.X);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.Pointer != _pointer) return;
        if (_pending is { } value) Model?.ResizePanes(value);
        _pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (e.Pointer != _pointer || e.Source != this) return;
        _pointer = null;
        _pending = null;
        Children[_split].Classes.Remove("resizing");
        Resizing?.Invoke(false);
        InvalidateMeasure();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_pointer is not null || e.Source is not Control target || Children.IndexOf(target) is not (>= 5 and <= 8)) return;
        var index = Children.IndexOf(target);
        var step = (index, e.Key) switch
        {
            (7, Key.Up) or (not 7, Key.Left) => -12, (7, Key.Down) or (not 7, Key.Right) => 12, _ => 0,
        };
        if (step == 0) return;
        Resize(index, _visible, step);
        if (_pending is { } value) Model?.ResizePanes(value);
        _pending = null;
        e.Handled = true;
    }

    private void Resize(int index, Sizes initial, double delta)
    {
        if (Model is not { WideConnected: true } model || Bounds.Width < 688 || Bounds.Height <= 0) return;
        var preferred = model.Dimensions;
        var (left, right, height, lower) = initial;
        var spare = Bounds.Width - 320 - (left > 0 ? 4 : 0) - (right > 0 ? 4 : 0);
        _pending = index switch
        {
            5 => preferred with { Left = Math.Clamp(left + delta, 180, Math.Max(180, spare - right)) },
            6 => preferred with { Right = Math.Clamp(right - delta, 180, Math.Max(180, spare - left)) },
            7 => preferred with { Height = Math.Clamp((height - delta) / Bounds.Height, .1, .9) },
            _ => preferred with { Lower = Math.Clamp((lower + delta) / (Bounds.Width - 4), .08, .92) },
        };
        InvalidateMeasure();
    }
}
