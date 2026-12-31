using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Media;
using Sunder.App.Services;
using Sunder.App.ViewModels;
using Sunder.Companions;

namespace Sunder.App.Views.Controls;

public partial class RuntimeStatusButton : UserControl
{
    private DevicePickerViewModel? _picker;
    private Task _pending = Task.CompletedTask;
    private MainWindowViewModel? _shell;
    internal ICompanionConnections? Connections { get; set; }

    public RuntimeStatusButton()
    {
        InitializeComponent();
        LocalName.Text = Environment.MachineName;
    }

    internal void OpenDevices()
    {
        if (Content is Button { Flyout: { } picker } trigger) picker.ShowAt(trigger);
    }

    private void Opened(object? sender, EventArgs args)
    {
        if (sender is not Flyout { Content: DevicePicker picker } || DataContext is not MainWindowViewModel shell) return;
        var details = new LocalDeviceDetails { DataContext = shell };
        details.RemoteAccess += async () =>
        {
            if (_picker is { } current) await ChooseAsync(current, "access", null);
        };
        picker.SetLocalContent(details);
        ((Button)Content!).Classes.Add("open");
        Arrow.RenderTransform = new RotateTransform(180);
        // Reopening the flyout replaces its rows, but keeps the same profile
        // gate while any cancelled native credential prompt drains.
        Connections ??= new CompanionConnections(new NativeCompanionProfiles(AppLocalState.RootPath));
        picker.DataContext = _picker = new DevicePickerViewModel(Connections, null, Environment.MachineName, ChooseAsync)
            { NativeWorkspace = true, WorkspaceOpen = DesktopBrowser.IsOpen };
        _shell = shell;
        shell.PropertyChanged += ShellChanged;
        UpdateLocalDevice(shell);
        _pending = _picker.StartAsync(_pending);
    }

    private void ShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is MainWindowViewModel shell && e.PropertyName is nameof(shell.RuntimeStatusText)
            or nameof(shell.IsRuntimeReady) or nameof(shell.ShowRemoteAccessButton) or nameof(shell.CanManageRuntime))
            UpdateLocalDevice(shell);
    }

    private void UpdateLocalDevice(MainWindowViewModel shell)
    {
        if (_picker is null) return;
        _picker.RemoteAccess = shell.ShowRemoteAccessButton && shell.CanManageRuntime;
        _picker.SetLocalStatus(shell.IsRuntimeReady ? "Connected" : shell.RuntimeStatusText);
    }

    private void Closed(object? sender, EventArgs args)
    {
        if (_shell is { } shell) shell.PropertyChanged -= ShellChanged;
        _shell = null;
        ((Button)Content!).Classes.Remove("open");
        Arrow.RenderTransform = null;
        if (_picker is { } active) _pending = active.Stop();
        _picker = null;
        if (sender is Flyout { Content: DevicePicker picker })
        {
            picker.DataContext = null;
            picker.SetLocalContent(null);
        }
    }

    private async Task ChooseAsync(DevicePickerViewModel picker, string action, RememberedHost? host)
    {
        if (picker != _picker || TopLevel.GetTopLevel(this) is not Window window || DataContext is not MainWindowViewModel shell)
            return;
        if (action == "refresh")
        {
            if (shell.CanManageRuntime) await shell.RefreshRuntimeCommand.ExecuteAsync(null);
            return;
        }
        if (Content is Button button) button.Flyout?.Hide();
        if (action is "access" or "browser" && shell.CanManageRuntime)
        {
            await using var access = shell.CreateCompanionAccess();
            if (access is not null && action == "browser")
            {
                await access.RefreshAsync();
                if (await access.OpenBrowserAsync(uri => window.Launcher.LaunchUriAsync(uri))) return;
            }
            if (access is not null) await new CompanionAccessWindow(access).ShowDialog(window);
        }
        else if (action is "switch" or "link" or "hub")
            await RemoteHostsWindow.ChangeModeAsync(window, remote: true, host, add: action == "link", signIn: action == "hub");
    }
}
