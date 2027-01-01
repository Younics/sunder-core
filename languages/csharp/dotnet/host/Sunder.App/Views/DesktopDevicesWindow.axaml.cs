using Avalonia.Controls;

namespace Sunder.App.Views;

public partial class DesktopDevicesWindow : Window
{
    internal bool ManageRequested { get; private set; }

    public DesktopDevicesWindow()
    {
        InitializeComponent();
        Picker.SetLocalContent((Control)Picker.Resources["LocalDetails"]!);
    }

    private void Manage(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        ManageRequested = true;
        Close();
    }
}
