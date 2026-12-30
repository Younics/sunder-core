using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using Sunder.App.ViewModels;

namespace Sunder.App.Views;

public partial class CompanionSettingsMenu : UserControl
{
    private RemoteHostsViewModel.MenuRow? _launcher;
    private bool _appearance;

    public CompanionSettingsMenu()
    {
        AvaloniaXamlLoader.Load(this);
        AddHandler(Button.ClickEvent, (_, e) =>
        {
            if (e.Source is not Button button || DataContext is not RemoteHostsViewModel model
                || button.Command != model.OpenAppearanceCommand && button.Command != model.SelectViewCommand) return;
            _appearance = button.Command == model.OpenAppearanceCommand;
            _launcher = button.CommandParameter as RemoteHostsViewModel.MenuRow;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        DataContextChanged += (_, _) => Reset();
    }

    internal void Reset()
    {
        _launcher = null;
        _appearance = false;
        this.FindControl<ScrollViewer>("MenuScroll")!.Offset = default;
    }

    internal void RestoreFocus()
    {
        // Field discovery can reparent an editor and replace its button
        // while the compact detail is open. The authenticated row survives.
        var button = _appearance ? this.FindControl<Button>("Appearance")
            : _launcher is { } row ? this.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.CommandParameter == row)
            : null;
        _launcher = null;
        _appearance = false;
        if (button is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true }) button.Focus();
    }
}
