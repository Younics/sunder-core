using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Sunder.App.Services;
using Sunder.Sdk.Abstractions;

namespace Sunder.App.Views;

internal sealed record PermissionRow(SystemPermissionTarget Target, string Title, string Instruction,
    bool Complete, bool CanAcknowledge, bool AwaitingConfirmation, bool Unavailable)
{
    public bool CanOpen => !Complete && !Unavailable && !AwaitingConfirmation;
}

public partial class SystemPermissionsWindow : Window
{
    private readonly OwnedTaskObserver _tasks = new("System permissions");
    private readonly TaskCompletionSource _dismissed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SystemPermissionPlatform? _platform;
    private readonly Dictionary<SystemPermissionTarget, SystemPermissionResult> _checked = [];
    private readonly HashSet<SystemPermissionTarget> _opened = [];
    private PermissionPresentation[] _requests = [];
    private PermissionRow? _helperRow;
    private MacOsAppManagementGuide? _guide;
    private IStorageFolder? _supervisor;
    private bool _dragging;
    private bool _moved;
    private bool _leftWindow;
    private PixelPoint _listPosition;
    private readonly double _listWidth;

    internal SystemPermissionsWindow(SystemPermissionPlatform platform) : this() => _platform = platform;
    internal Task Dismissed => _dismissed.Task;
    internal Task PendingAction { get; private set; } = Task.CompletedTask;

    public SystemPermissionsWindow()
    {
        InitializeComponent();
        _listWidth = Width;
        Deactivated += (_, _) => _leftWindow = true;
        Activated += (_, _) =>
        {
            if (_leftWindow && _helperRow is null && !_tasks.Token.IsCancellationRequested)
                CheckAgain();
            _leftWindow = false;
        };
        Closed += (_, _) =>
        {
            _tasks.Dispose();
            if (!_dragging) _supervisor?.Dispose();
            _dismissed.TrySetResult();
        };
    }

    internal void UpdateRequests(IEnumerable<PermissionPresentation> requests)
    {
        var previous = _requests;
        _requests = requests.Where(request => !request.Token.IsCancellationRequested).ToArray();
        foreach (var request in _requests.Except(previous))
            foreach (var item in request.Items) _checked[item.Target] = item;
        _opened.RemoveWhere(target => !_requests.Any(request => request.Items.Any(item => item.Target == target)));
        var ids = _requests.Select(request => request.PackageId).OfType<string>().Distinct().ToArray();
        Requester.IsVisible = ids.Length != 0;
        Requester.Text = string.Join(", ", ids);
        if (_helperRow is { } helper && !IsCurrent(helper)) ReturnToList();
        RefreshRows();
    }

    private bool IsCurrent(PermissionRow row) => !_tasks.Token.IsCancellationRequested && _requests.Any(
        request => !request.Token.IsCancellationRequested && request.Items.Any(item => item.Target == row.Target));

    private void RefreshRows()
    {
        var targets = _requests.Where(request => !request.Token.IsCancellationRequested)
            .SelectMany(request => request.Items).Select(item => item.Target).Distinct().ToArray();
        var rows = targets.Select(target =>
            {
                var page = _platform!.Page(target)!;
                var result = _checked[target];
                var title = page.Title;
                if (targets.Any(other => other.Permission == target.Permission && other.Owner != target.Owner))
                    title += target.Owner == SystemPermissionOwner.Supervisor ? " · Supervisor" : " · Desktop";
                var instruction = result switch
                {
                    { Status: SystemPermissionStatus.Granted } => "Access verified",
                    { SetupAcknowledged: true } => "Marked done. Access can’t be verified.",
                    { CanOpenSettings: false } => "Unable to check access.",
                    _ => page.Instruction,
                };
                var complete = result.Status == SystemPermissionStatus.Granted || result.SetupAcknowledged;
                var manual = !complete && result.CanOpenSettings && result.Status == SystemPermissionStatus.Unknown;
                return new PermissionRow(target, title, instruction, complete, manual,
                    manual && _opened.Contains(target), !complete && !result.CanOpenSettings);
            }).ToArray();
        Rows.ItemsSource = rows;
        if (IsVisible && rows.All(row => row.Complete)) Close();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape && !_dragging) Close();
    }

    private void MoveHelper(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _moved = true;
        BeginMoveDrag(e);
    }

    private void Acknowledge(object? sender, RoutedEventArgs e)
    {
        if (_helperRow is not { } row || !IsCurrent(row) || _dragging) return;
        if (row.CanAcknowledge && !Remember(row)) return;
        ReturnToList();
        if (row.CanAcknowledge) RefreshRows();
        else CheckAgain();
    }

    private void ConfirmSetup(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PermissionRow { AwaitingConfirmation: true } row } && IsCurrent(row) && Remember(row))
            RefreshRows();
    }

    private bool Remember(PermissionRow row)
    {
        try
        {
            _platform!.SetAcknowledged(row.Target, true);
            _checked[row.Target] = new(row.Target, SystemPermissionStatus.Unknown, true, true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Report("Couldn’t save setup. Try again.", ex);
            return false;
        }
    }

    private void ReturnToList()
    {
        if (!_dragging) _supervisor?.Dispose();
        _supervisor = null;
        _helperRow = null;
        Topmost = false;
        Width = _listWidth;
        Position = _listPosition;
        Helper.IsVisible = false;
        Introduction.IsVisible = true;
        Problem.IsVisible = false;
    }

    internal void CheckAgain()
    {
        if (_platform is null || Busy.IsVisible || _helperRow is not null || !IsVisible) return;
        Run("Checking access…", async token =>
        {
            var requests = _requests;
            var targets = requests.Where(request => !request.Token.IsCancellationRequested)
                .SelectMany(request => request.Items).Select(item => item.Target).Distinct();
            // Manual recovery remains open even if a prior visit was marked done.
            // There is no macOS preflight for this switch, and the signed bundle
            // can be revealed even while the Supervisor is disconnected.
            var manual = requests.Any(request => request.PackageId is null);
            var results = await Task.WhenAll(targets
                .Where(target => !manual || target != SystemPermissionPlatform.AppManagementTarget)
                .Select(target => _platform.CheckAsync(target, token)));
            token.ThrowIfCancellationRequested();
            if (_requests != requests) return;
            foreach (var result in results) _checked[result.Target] = result;
            RefreshRows();
        });
    }

    private void Run(string description, Func<CancellationToken, Task> action)
    {
        Busy.Text = description;
        Busy.IsVisible = true;
        Problem.IsVisible = false;
        Rows.IsEnabled = false;
        PendingAction = _tasks.RunTracked(async token =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                await action(token);
            }
            finally
            {
                if (!token.IsCancellationRequested)
                {
                    Busy.IsVisible = false;
                    Rows.IsEnabled = true;
                }
            }
        }, description);
    }

    private void OpenSettings(object? sender, RoutedEventArgs e)
    {
        if (_platform is null || sender is not Button { Tag: PermissionRow { CanOpen: true } row } || !IsCurrent(row) || Busy.IsVisible) return;
        if (_platform.Page(row.Target) is { UseSupervisorTile: true })
        {
            _guide = _platform.Supervisor;
            if (_guide is null) { Report("Sunder Supervisor is unavailable."); return; }
            Run("Checking Supervisor…", token => OpenHelperAsync(row, _guide.VerifyBundleAsync,
                () => _platform.OpenAsync(row.Target, token)));
        }
        else
        {
            Run("Opening Settings…", async token =>
            {
                if (!IsCurrent(row)) return;
                var launched = await _platform.OpenAsync(row.Target, token);
                if (!IsCurrent(row)) return;
                if (!launched)
                    Report($"Couldn’t open Settings. Check {row.Title} in your privacy settings.");
                else if (row.CanAcknowledge)
                {
                    _opened.Add(row.Target);
                    RefreshRows();
                }
            });
        }
    }

    internal async Task OpenHelperAsync(
        PermissionRow row, Func<CancellationToken, Task<string>> verifyBundle, Func<Task<bool>> launch)
    {
        var token = _tasks.Token;
        string path;
        try
        {
            path = await verifyBundle(token);
        }
        catch (Exception ex) when (AppPackageUiFaultPolicy.IsRecoverable(ex) && !token.IsCancellationRequested)
        {
            if (IsCurrent(row)) Report("Couldn’t verify Sunder Supervisor. Reopen Sunder and try again.", ex);
            return;
        }

        token.ThrowIfCancellationRequested();
        if (!IsCurrent(row)) return;
        try
        {
            _supervisor = await StorageProvider.TryGetFolderFromPathAsync(path);
        }
        catch (Exception ex) when (AppPackageUiFaultPolicy.IsRecoverable(ex) && !token.IsCancellationRequested)
        {
            AppSessionLog.WriteError("Could not prepare the Supervisor drag. Finder is still available.", ex);
        }
        if (!IsCurrent(row))
        {
            _supervisor?.Dispose();
            _supervisor = null;
            return;
        }
        _helperRow = row;
        _listPosition = Position;
        _moved = false;
        DoneButton.IsEnabled = false;
        var title = _platform!.Page(row.Target)!.Title;
        DragInstruction.Text = $"Drag into {title}";
        Introduction.IsVisible = false;
        Width = 356;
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
            if (IsCurrent(row)) Report($"Open System Settings → Privacy & Security → {title}.", ex);
        }

        token.ThrowIfCancellationRequested();
        if (OperatingSystem.IsMacOS() && TryGetPlatformHandle()?.HandleDescriptor == "NSWindow")
        {
            var position = await MacOsSettingsPlacement.LocateAsync(this, token);
            if (_helperRow == row && !token.IsCancellationRequested && !_dragging && !_moved)
            {
                Position = position.Origin;
                DragArrow.RenderTransform = new RotateTransform(position.ArrowAngle);
            }
        }
        if (_helperRow == row && IsCurrent(row)) DoneButton.IsEnabled = true;
    }

    private void RevealSupervisor(object? sender, RoutedEventArgs e) =>
        _tasks.Run(async token =>
        {
            if (_guide is null || _helperRow is not { } row || !IsCurrent(row)) return;
            try
            {
                var path = await _guide.VerifyBundleAsync(token);
                if (_helperRow != row || !IsCurrent(row)) return;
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
        if (_dragging || _supervisor is null || _helperRow is not { } row || !IsCurrent(row)
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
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
            if (_tasks.Token.IsCancellationRequested || _supervisor != supervisor) supervisor.Dispose();
        }
    }

    private void Report(string message, Exception? exception = null)
    {
        if (exception is not null) AppSessionLog.WriteError(message, exception);
        Problem.Text = message;
        Problem.IsVisible = true;
    }
}
