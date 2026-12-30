using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Sunder.App.Views.Controls;

public partial class ShellWelcomePanel : UserControl
{
    public ShellWelcomePanel()
    {
        InitializeComponent();
    }

    private void OpenDevices(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is MainWindow window) window.ShellToolbar.Devices.OpenDevices();
    }
}
