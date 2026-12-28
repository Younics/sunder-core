using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Sunder.App.ViewModels;

namespace Sunder.App.Views;

public partial class CompanionSettingsMenu : UserControl
{
    private Button? _launcher;

    public CompanionSettingsMenu()
    {
        AvaloniaXamlLoader.Load(this);
        AddHandler(Button.ClickEvent, (_, e) =>
        {
            if (e.Source is Button button && DataContext is RemoteHostsViewModel model
                && (button.Command == model.OpenAppearanceCommand || button.Command == model.SelectViewCommand))
                _launcher = button;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        DataContextChanged += (_, _) => _launcher = null;
    }

    internal void Reset()
    {
        _launcher = null;
        this.FindControl<ScrollViewer>("MenuScroll")!.Offset = default;
    }

    internal void RestoreFocus()
    {
        var button = _launcher;
        _launcher = null;
        if (button is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true }) button.Focus();
    }
}
