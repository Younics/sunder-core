using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Sunder.App.Services;
using Sunder.App.ViewModels;

namespace Sunder.App.Views;

public partial class CompanionAccessWindow : Window
{
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(1) };

    public CompanionAccessWindow() => InitializeComponent();

    internal CompanionAccessWindow(CompanionAccessViewModel access) : this()
    {
        access.Authenticate = (challenge, token) => NativeHubSignIn.ReceiveAsync(challenge, uri => Launcher.LaunchUriAsync(uri), token);
        DataContext = access;
        Opened += async (_, _) =>
        {
            _refresh.Start();
            await access.RefreshAsync();
        };
        _refresh.Tick += async (_, _) => await access.TickAsync();
        Closed += (_, _) => _refresh.Stop();
    }

    private async void Copy_OnClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is CompanionAccessViewModel access)
            await access.CopyAsync(text => (Clipboard ?? throw new InvalidOperationException()).SetTextAsync(text));
    }

    private async void Hub_OnClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is CompanionAccessViewModel access)
            await access.OpenHubAsync(uri => Launcher.LaunchUriAsync(uri));
    }

    private async void Browser_OnClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is CompanionAccessViewModel access &&
            await access.OpenBrowserAsync(uri => Launcher.LaunchUriAsync(uri)) && access.InstalledShell && IsVisible)
            Close();
    }

    private void Done_OnClick(object? sender, RoutedEventArgs e) => Close();
}
