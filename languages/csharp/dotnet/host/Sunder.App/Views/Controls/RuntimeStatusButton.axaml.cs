using Avalonia.Controls;
using Avalonia.Interactivity;
using Sunder.App.ViewModels;

namespace Sunder.App.Views.Controls;

public partial class RuntimeStatusButton : UserControl
{
    public RuntimeStatusButton()
    {
        InitializeComponent();
    }

    private async void RemoteAccess_OnClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window window || DataContext is not MainWindowViewModel shell) return;
        if (Content is Button button) button.Flyout?.Hide();
        await using var access = shell.CreateCompanionAccess();
        if (access is not null) await new CompanionAccessWindow(access).ShowDialog(window);
    }

    private async void RemoteHosts_OnClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window window) return;
        if (Content is Button button) button.Flyout?.Hide();
        await RemoteHostsWindow.ChangeModeAsync(window, remote: true);
    }
}
