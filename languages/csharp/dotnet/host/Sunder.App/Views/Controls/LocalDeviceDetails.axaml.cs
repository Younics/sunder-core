using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Sunder.App.Views.Controls;

public partial class LocalDeviceDetails : UserControl
{
    public LocalDeviceDetails() => InitializeComponent();
    internal event Action? RemoteAccess;
    private void RemoteAccess_OnClick(object? sender, RoutedEventArgs e) => RemoteAccess?.Invoke();
}
