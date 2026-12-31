using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sunder.App.ViewModels;

namespace Sunder.App.Views;

public partial class RemoteHostsView : UserControl
{
    private readonly CompanionPushPanel _push;
    private readonly Grid _stage;
    private readonly ContentControl _drawer;
    private readonly Border _shade;
    private readonly ScrollViewer _strip;
    private readonly SplineEasing _ease = new(.22, .84, .26, 1);
    private RemoteHostsViewModel? _model;
    private IPointer? _pointer;
    private Point _start;
    private bool _dragging;
    private bool _compactDetail;
    private int _animation;

    public RemoteHostsView()
    {
        AvaloniaXamlLoader.Load(this);
        _push = this.FindControl<CompanionPushPanel>("Push")!;
        _stage = this.FindControl<Grid>("Stage")!;
        _drawer = this.FindControl<ContentControl>("Drawer")!;
        _shade = this.FindControl<Border>("Shade")!;
        _strip = this.FindControl<ScrollViewer>("PinStrip")!;
        this.FindControl<CompanionWorkspace>("Wide")!.Modal = this.FindControl<Border>("Modal")!;
        DataContextChanged += (_, _) => Attach(DataContext as RemoteHostsViewModel);
        AttachedToVisualTree += (_, _) => Attach(DataContext as RemoteHostsViewModel);
        DetachedFromVisualTree += (_, _) => Attach(null);
        SizeChanged += (_, _) => Resize();
        AddHandler(PointerPressedEvent, StartDrag, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, MoveDrag, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, EndDrag, RoutingStrategies.Tunnel, handledEventsToo: true);
        PointerCaptureLost += (_, args) =>
        {
            if (_dragging && args.Pointer == _pointer && args.Source == this) FinishDrag(false);
        };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape || _model is not { } model) return;
            if (model.DrawerOpen) model.Dismiss();
            else if (model.PopupOpen) model.ClosePopup();
            else if (model.ModalOpen || model.ShowPresentationHeader || model.ShowHome && model.CanCloseHome) CloseModal(model);
            else return;
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    internal void SetWindowButtons(Control buttons) => this.FindControl<ContentControl>("WindowButtons")!.Content = buttons;
    internal void SetWideButtons(Control buttons) => this.FindControl<CompanionWorkspace>("Wide")!.SetWindowButtons(buttons);

    private void DismissModal(object? sender, PointerPressedEventArgs e)
    {
        if (_model is { ModalOpen: true } model) CloseModal(model);
        e.Handled = true;
    }

    private static void CloseModal(RemoteHostsViewModel model)
    {
        if (model.ShowPresentationHeader) model.CloseDetail();
        else model.ShowViews();
    }

    private void BarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.Handled && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed &&
            TopLevel.GetTopLevel(this) is Window window) window.BeginMoveDrag(e);
    }

    private void Attach(RemoteHostsViewModel? model)
    {
        if (_model == model) return;
        ++_animation;
        if (_model is not null)
        {
            _model.PackagesMarket?.ShowIcons(null);
            _model.PropertyChanged -= Changed;
            _model.DragRequested -= DragDrawer;
            _model.HomeScrollRequested -= ScrollHome;
            _model.Parking = null;
            _model.PresentationArea = null;
        }
        _model = model;
        _compactDetail = false;
        if (model is null) return;
        model.PropertyChanged += Changed;
        model.Parking = this.FindControl<Panel>("PreparedViews");
        model.PresentationArea = this.FindControl<Grid>("PresentationArea");
        model.DragRequested += DragDrawer;
        model.HomeScrollRequested += ScrollHome;
        Resize();
        UpdateIcons(model);
        Move(model.DrawerOpen ? 1 : 0);
    }

    private CompanionSettingsMenu? Menu => this.FindControl<ContentControl>("SettingsMenu")!
        .GetVisualChildren().OfType<CompanionSettingsMenu>().SingleOrDefault();

    private void ScrollHome() => this.FindControl<ContentControl>("Home")!
        .GetVisualChildren().OfType<CompanionHome>().SingleOrDefault()?.ScrollToTop();

    private void FocusDrawer(RemoteHostsViewModel model)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_model == model && model.DrawerOpen && model.CompactShell)
                _drawer.GetVisualChildren().OfType<CompanionDrawer>().SingleOrDefault()?.FocusMenu(model.DevicesOpen);
        }, DispatcherPriority.Background);
    }

    private static void UpdateIcons(RemoteHostsViewModel model)
    {
        model.PackagesMarket?.ShowIcons(model.ShowHome && model.OnPackages ? model.Catalog : null,
            model.SettingsArtwork);
    }

    private void Resize()
    {
        if (_model is null || Bounds.Width <= 0) return;
        _model.Compact = Bounds.Width <= 900;
        _stage.Classes.Set("narrow", Bounds.Width < 360);
        _stage.Classes.Set("tablet", Bounds.Width >= 550);
        KeepPinVisible();
    }

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (_model is not { } model) return;
        switch (e.PropertyName)
        {
            case nameof(model.ModalOpen):
            case nameof(model.PopupOpen):
            case nameof(model.WideShell):
                Dispatcher.UIThread.Post(() =>
                {
                    if (_model == model)
                        this.FindControl<CompanionWorkspace>("Wide")!.UpdateOverlayFocus();
                }, DispatcherPriority.Background);
                break;
            case nameof(model.CompactShell):
                if (model.CompactShell && model.DrawerOpen) break;
                ++_animation;
                _pointer = null;
                _dragging = false;
                Move(0);
                break;
            case nameof(model.DrawerOpen):
                Settle();
                if (model.DrawerOpen) FocusDrawer(model);
                else this.FindControl<Button>("MenuButton")!.Focus();
                break;
            case nameof(model.ReduceMotion):
                if (model.ReduceMotion && !_dragging) Settle();
                break;
            case nameof(model.DevicesOpen):
                if (model.DrawerOpen) FocusDrawer(model);
                break;
            case nameof(model.Pins):
            case nameof(model.PresentationTitle):
                KeepPinVisible();
                break;
            case nameof(model.PresentationContent):
                Move(_push.Progress);
                break;
            case nameof(model.ShowPresentationHeader):
                var detail = model.OnSettings && model.CompactConnected && model.ShowPresentationHeader;
                if (_compactDetail == detail) break;
                _compactDetail = detail;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_model != model || _compactDetail != detail || !model.CompactConnected
                        || !model.OnSettings || model.DrawerOpen) return;
                    if (detail) this.FindControl<Button>("DetailBack")!.Focus();
                    else Menu?.RestoreFocus();
                }, DispatcherPriority.Background);
                break;
            case nameof(model.Destination):
            case nameof(model.ShowHome):
                UpdateIcons(model);
                if (e.PropertyName == nameof(model.Destination))
                    Menu?.Reset();
                if (e.PropertyName == nameof(model.Destination) || !model.OnSettings) ScrollHome();
                break;
            case nameof(model.Catalog):
                UpdateIcons(model);
                if (model.OnPackages && model.PackagesMarket?.Active == true) ScrollHome();
                break;
            case nameof(model.FilteredSettings):
                UpdateIcons(model);
                break;
        }
    }

    private void KeepPinVisible()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_model is not { CompactConnected: true } || _strip.Bounds.Width <= 0) return;
            var button = _strip.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.DataContext is RemoteHostsViewModel.MenuRow { Current: true });
            if (button?.TranslatePoint(default, _strip) is not { } point) return;
            var extent = point.X + button.Bounds.Width - _strip.Bounds.Width;
            if (point.X < 0 || extent > 0)
                _strip.Offset += new Vector(point.X < 0 ? point.X - 6 : extent + 6, 0);
        }, DispatcherPriority.Background);
    }

    internal void DragDrawer(double distance, bool released)
    {
        if (_model is not { CompactShell: true, DrawerOpen: false, Busy: false } || _push.DrawerWidth <= 0) return;
        ++_animation;
        if (!released) Move(distance / _push.DrawerWidth);
        else if (distance > Math.Min(70, _push.DrawerWidth * .24)) _model.ToggleDrawer();
        else Settle();
    }

    private void StartDrag(object? sender, PointerPressedEventArgs e)
    {
        if (_model is not { CompactShell: true, Busy: false } model || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (model.DevicesOpen)
        {
            if (e.Source == _shade) model.Dismiss();
            return;
        }
        _start = e.GetPosition(this);
        if (!model.DrawerOpen && _start.X > 24) return;
        _pointer = e.Pointer;
    }

    private void MoveDrag(object? sender, PointerEventArgs e)
    {
        if (_pointer != e.Pointer || _model is null) return;
        var delta = e.GetPosition(this) - _start;
        if (!_dragging)
        {
            if (Math.Abs(delta.Y) > 8) { _pointer = null; return; }
            if ((_model.DrawerOpen ? -delta.X : delta.X) < 8) return;
            ++_animation;
            _dragging = true;
            e.Pointer.Capture(this);
        }
        Move((_model.DrawerOpen ? 1 : 0) + delta.X / _push.DrawerWidth);
        e.Handled = true;
    }

    private void EndDrag(object? sender, PointerReleasedEventArgs e)
    {
        if (_pointer != e.Pointer || _model is null) return;
        if (!_dragging)
        {
            _pointer = null;
            if (e.Source == _shade) _model.DrawerOpen = false;
            return;
        }
        var distance = (e.GetPosition(this).X - _start.X) * (_model.DrawerOpen ? -1 : 1);
        FinishDrag(distance > Math.Min(70, _push.DrawerWidth * .24));
        e.Handled = true;
    }

    private void FinishDrag(bool toggle)
    {
        _dragging = false;
        var pointer = _pointer;
        _pointer = null;
        pointer?.Capture(null);
        if (toggle) _model?.ToggleDrawer();
        else Settle();
    }

    private void Settle()
    {
        var epoch = ++_animation;
        var start = _push.Progress;
        var end = _model?.DrawerOpen == true ? 1 : 0;
        if (_model is not { CompactShell: true, ReduceMotion: false } || TopLevel.GetTopLevel(this) is not { } root || start == end)
        {
            Move(end);
            return;
        }
        var began = Stopwatch.GetTimestamp();
        Move(start);
        root.RequestAnimationFrame(Frame);
        void Frame(TimeSpan _)
        {
            if (epoch != _animation) return;
            var elapsed = Stopwatch.GetElapsedTime(began).TotalMilliseconds / 270;
            if (elapsed >= 1) { Move(end); return; }
            Move(start + (end - start) * _ease.Ease(elapsed));
            root.RequestAnimationFrame(Frame);
        }
    }

    private void Move(double progress)
    {
        _push.Move(progress);
        var blocked = _push.Progress > 0 || _model?.DrawerOpen == true;
        _stage.IsHitTestVisible = !blocked;
        _drawer.IsVisible = blocked && _model?.CompactShell == true;
        _drawer.IsHitTestVisible = _model?.DrawerOpen == true;
        _drawer.IsEnabled = _drawer.IsHitTestVisible || _push.Progress > 0;
        _shade.IsVisible = blocked;
        _shade.Opacity = .55 * _push.Progress;
        _model?.MoveSurface(_push.Progress, blocked);
    }
}
