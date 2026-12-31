using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using Sunder.App.ViewModels;
using Pane = Sunder.App.ViewModels.RemoteHostsViewModel.WorkspacePane;
using Row = Sunder.App.ViewModels.RemoteHostsViewModel.MenuRow;

namespace Sunder.App.Views;

public partial class CompanionWorkspace : UserControl
{
    private readonly Border _popover;
    private readonly Border[] _bars;
    private Button? _opener;
    private IPointer? _pointer;
    private Row? _item;
    private Point _origin;
    private bool _dragging;
    private bool _resizing;
    private RemoteHostsViewModel? Model => DataContext as RemoteHostsViewModel;

    public CompanionWorkspace()
    {
        AvaloniaXamlLoader.Load(this);
        _popover = this.FindControl<Border>("Popover")!;
        _bars = new[] { "CenterBar", "LeftBar", "RightBar", "LowerLeftBar", "LowerRightBar" }
            .Select(name => this.FindControl<Border>(name)!).ToArray();
        // Only remember launchers on the workspace. A button inside a flyout
        // or a nested settings view must not replace the original launcher.
        this.FindControl<Grid>("Workspace")!.AddHandler(Button.ClickEvent, (_, e) =>
        {
            if (e.Source is Button { CommandParameter: string } button
                && Model is { } model && (button.Command == model.NavigateCommand || button.Command == model.TogglePopupCommand))
                _opener = button;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        DataContextChanged += (_, _) => _opener = null;
        DetachedFromVisualTree += (_, _) => _opener = null;
        this.FindControl<CompanionPanePanel>("Panes")!.Resizing += active =>
        {
            _resizing = active;
            UpdateCover();
        };
        LayoutUpdated += (_, _) => UpdateCover();
        SizeChanged += (_, _) =>
        {
            var narrow = Bounds.Width < 1050;
            var toolbar = this.FindControl<Grid>("Toolbar")!;
            toolbar.Margin = new Thickness(narrow ? 12 : 16, 0);
            toolbar.ColumnSpacing = narrow ? 8 : 12;
            this.FindControl<StackPanel>("Tools")!.Spacing = narrow ? 8 : 14;
            this.FindControl<StackPanel>("Account")!.Spacing = narrow ? 5 : 8;
        };
        AddHandler(PointerPressedEvent, Press, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, Move, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, Release, RoutingStrategies.Tunnel, handledEventsToo: true);
        PointerCaptureLost += (_, e) => { if (e.Source == this && _pointer == e.Pointer) ResetDrag(); };
    }

    private void PaneSizeChanged(object? sender, SizeChangedEventArgs args)
    {
        if (sender is Grid { DataContext: Pane pane }) pane.Viewport = args.NewSize;
    }

    internal void SetWindowButtons(Control buttons)
    {
        var mac = OperatingSystem.IsMacOS();
        this.FindControl<Image>("Brand")!.IsVisible = !mac;
        var host = this.FindControl<ContentControl>(mac ? "MacButtons" : "WindowButtons")!;
        host.IsVisible = true;
        host.Content = buttons;
    }

    internal Border? Modal { get; set; }
    internal void UpdateOverlayFocus()
    {
        if (Model is not { WideShell: true } model)
        {
            _opener = null;
            return;
        }
        if (!model.PopupOpen && !model.ModalOpen)
        {
            var button = _opener;
            _opener = null;
            if (button is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } && !IsKeyboardFocusWithin)
                button.Focus();
            return;
        }
        var overlay = model.PopupOpen ? _popover : Modal;
        if (overlay?.IsEffectivelyVisible == true && !overlay.IsKeyboardFocusWithin)
            overlay.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled)?.Focus();
    }

    private void UpdateCover()
    {
        if (Model is not { WideConnected: true } model || TopLevel.GetTopLevel(this) is not { } root) return;
        var modal = model.ShowHome || model.ShowingPresentation;
        var target = modal ? Modal : model.PopupOpen ? _popover : null;
        var rect = target?.TranslatePoint(default, root) is { } point ? new Rect(point, target.Bounds.Size) : (Rect?)null;
        model.CoverPanes(rect, modal, _dragging || _resizing);
    }

    private void DismissPopup(object? sender, PointerPressedEventArgs e)
    {
        Model?.ClosePopup();
        e.Handled = true;
    }

    private void DragWindow(object? sender, PointerPressedEventArgs e)
    {
        if (!e.Handled && _pointer is null && TopLevel.GetTopLevel(this) is Window window
            && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) window.BeginMoveDrag(e);
    }

    private void Press(object? sender, PointerPressedEventArgs e)
    {
        if (_pointer is not null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            || (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not { DataContext: Row row } button
            || !button.Classes.Contains("package")) return;
        _pointer = e.Pointer;
        _origin = e.GetPosition(this);
        _item = row;
    }

    private Border? FindBar(Point point)
        => _bars.FirstOrDefault(bar => bar.TranslatePoint(default, this) is { } p
            && new Rect(p, bar.Bounds.Size).Contains(point));

    private void Move(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _pointer) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) { ResetDrag(); return; }
        var point = e.GetPosition(this);
        if (!_dragging)
        {
            if (Math.Abs(point.X - _origin.X) + Math.Abs(point.Y - _origin.Y) < 6) return;
            _dragging = true;
            e.Pointer.Capture(this);
            UpdateCover();
        }
        var target = FindBar(point);
        foreach (var bar in _bars) bar.Classes.Set("drop", bar == target);
        e.Handled = true;
    }

    private async void Release(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _pointer) return;
        if (!_dragging || _item is not { } row || Model is not { WideConnected: true } model)
        {
            ResetDrag();
            return;
        }
        var point = e.GetPosition(this);
        var target = FindBar(point);
        e.Handled = true;
        ResetDrag();
        e.Pointer.Capture(null);
        if (target is null) return;
        var region = new Pane[] { model.Middle, model.Left, model.Right, model.LowerLeft, model.LowerRight }[Array.IndexOf(_bars, target)];
        var before = target.GetVisualDescendants().OfType<Button>().FirstOrDefault(button =>
            button.TranslatePoint(new Rect(button.Bounds.Size).Center, this) is { } center &&
            (region == model.Middle ? point.X < center.X : point.Y < center.Y))?.DataContext as Row;
        await model.MoveViewAsync(row, region, before);
    }

    private void ResetDrag()
    {
        _pointer = null;
        _item = null;
        _dragging = false;
        foreach (var bar in _bars) bar.Classes.Remove("drop");
        UpdateCover();
    }
}
