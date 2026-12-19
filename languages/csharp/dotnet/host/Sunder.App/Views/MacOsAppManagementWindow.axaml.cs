using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Sunder.App.Services;

namespace Sunder.App.Views;

public partial class MacOsAppManagementWindow : Window
{
    private readonly OwnedTaskObserver _tasks = new("App Management guide");
    private readonly MacOsAppManagementGuide? _guide;
    private IStorageFolder? _supervisor;
    private bool _dragging;
    private bool _moved;

    internal MacOsAppManagementWindow(MacOsAppManagementGuide guide) : this() => _guide = guide;

    public MacOsAppManagementWindow()
    {
        InitializeComponent();
        Closed += (_, _) =>
        {
            _tasks.Dispose();
            if (!_dragging) _supervisor?.Dispose();
        };
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape && !_dragging) Close();
    }

    private void CloseHelper(object? sender, RoutedEventArgs e) => Close();

    private void MoveHelper(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _moved = true;
        BeginMoveDrag(e);
    }

    private void Acknowledge(object? sender, RoutedEventArgs e)
    {
        try
        {
            _guide?.Acknowledge();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Report("Couldn’t save this preference. You may see the guide again.", ex);
            return;
        }
        Close();
    }

    private void OpenSettings(object? sender, RoutedEventArgs e)
    {
        if (_guide is null) return;
        OpenButton.IsEnabled = false;
        OpenButton.Content = "Checking Supervisor…";
        Problem.IsVisible = false;
        _tasks.Run(_ => OpenHelperAsync(_guide.VerifyBundleAsync,
            () => Launcher.LaunchUriAsync(MacOsAppManagementGuide.SettingsUri)), "opening App Management");
    }

    internal async Task OpenHelperAsync(
        Func<CancellationToken, Task<string>> verifyBundle, Func<Task<bool>> launch)
    {
        var token = _tasks.Token;
        string path;
        try
        {
            path = await verifyBundle(token);
        }
        catch (Exception ex) when (AppPackageUiFaultPolicy.IsRecoverable(ex) && !token.IsCancellationRequested)
        {
            OpenButton.Content = "Open App Management";
            OpenButton.IsEnabled = true;
            Report("Couldn’t verify Sunder Supervisor. Reopen Sunder and try again.", ex);
            return;
        }

        token.ThrowIfCancellationRequested();
        try
        {
            _supervisor = await StorageProvider.TryGetFolderFromPathAsync(path);
        }
        catch (Exception ex) when (AppPackageUiFaultPolicy.IsRecoverable(ex) && !token.IsCancellationRequested)
        {
            AppSessionLog.WriteError("Could not prepare the Supervisor drag. Finder is still available.", ex);
        }
        if (token.IsCancellationRequested)
        {
            _supervisor?.Dispose();
            return;
        }
        Introduction.IsVisible = false;
        Width = 396;
        Helper.IsVisible = true;
        Topmost = true;
        DragTarget.IsEnabled = _supervisor is not null;
        if (_supervisor is null) Report("Drag Sunder Supervisor from Finder instead.");
        try
        {
            if (!await launch()) throw new InvalidOperationException("System Settings did not open.");
        }
        catch (Exception ex) when (AppPackageUiFaultPolicy.IsRecoverable(ex) && !token.IsCancellationRequested)
        {
            Report("Open System Settings → Privacy & Security → App Management.", ex);
        }

        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsMacOS() || TryGetPlatformHandle()?.HandleDescriptor != "NSWindow") return;
        var position = await MacOsSettingsPlacement.LocateAsync(this, token);
        if (!token.IsCancellationRequested && !_dragging && !_moved)
        {
            Position = position.Origin;
            DragArrow.RenderTransform = new RotateTransform(position.ArrowAngle);
        }
    }

    private void RevealSupervisor(object? sender, RoutedEventArgs e) =>
        _tasks.Run(async token =>
        {
            if (_guide is null) return;
            try
            {
                var path = await _guide.VerifyBundleAsync(token);
                var result = await new HostServiceCommandRunner().RunAsync("/usr/bin/open", ["-R", path], token);
                if (result.ExitCode != 0) throw new IOException("Finder did not reveal the Supervisor.");
            }
            catch (Exception ex) when (AppPackageUiFaultPolicy.IsRecoverable(ex) && !token.IsCancellationRequested)
            {
                Report("Couldn’t show Sunder Supervisor in Finder. Reopen Sunder and try again.", ex);
            }
        }, "revealing Sunder Supervisor");

    private void DragSupervisor(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        if (_dragging || _supervisor is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        // Start on the native mouse-down event. Awaiting I/O first can lose the
        // event that AppKit needs in order to begin the dragging session.
        _tasks.Observe(DragAsync(e, _supervisor), "dragging Sunder Supervisor");
    }

    private async Task DragAsync(PointerPressedEventArgs e, IStorageFolder supervisor)
    {
        _dragging = true;
        try
        {
            var data = new DataTransfer();
            data.Add(DataTransferItem.CreateFile(supervisor));
            await DragDrop.DoDragDropAsync(e, data, DragDropEffects.Copy | DragDropEffects.Link);
        }
        catch (Exception ex) when (AppPackageUiFaultPolicy.IsRecoverable(ex))
        {
            if (IsVisible) Report("Couldn’t start the drag. Use Show in Finder instead.", ex);
        }
        finally
        {
            _dragging = false;
            if (_tasks.Token.IsCancellationRequested) supervisor.Dispose();
        }
    }

    private void Report(string message, Exception? exception = null)
    {
        if (exception is not null) AppSessionLog.WriteError(message, exception);
        Problem.Text = message;
        Problem.IsVisible = true;
    }
}
