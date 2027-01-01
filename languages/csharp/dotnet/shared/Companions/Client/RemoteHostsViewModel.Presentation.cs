using Avalonia.Controls;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.App.Services;
using Sunder.Companions;
using Sunder.Runtime.Contracts;

namespace Sunder.App.ViewModels;

// Each surface owns a single sandbox. It gets the verified files and an exact
// view ID. The session, profile and local Runtime client stay outside the frame.
internal interface ICompanionSurface : IAsyncDisposable
{
    Control Content { get; }
    void SetLightTheme(bool light);
    Task ShowAsync(RuntimeBrowserView view, string entry, IReadOnlyDictionary<string, byte[]> files, CancellationToken token);
    Task RevealAsync(CancellationToken token);
    Task<string> NextAsync(CancellationToken token);
    Task ReplyAsync(int call, string kind, string body, CancellationToken token);
    Task ViewCommandAsync(int id, string action, string body, CancellationToken token);
    // Optional compositor image. The document and service channel still retire.
    IDisposable? HoldLastFrame() => null;
    ICompanionDraft? HoldDraft() => null;
    Task WaitForInputAsync(CancellationToken token) => Task.CompletedTask;
}

// A one-use, in-memory handoff. No draft bytes enter Host requests, shell
// preferences or the file cache. A surface that does not opt in stores nothing.
internal interface ICompanionDraft : IDisposable
{
    void Restore(ICompanionSurface replacement);
}

internal interface ICompanionDrawerSurface
{
    void SetDrawer(bool compact, double progress, bool blocked, Action dismiss, Action<double, bool> drag);
}

internal interface ICompanionWorkspaceSurface
{
    void Cover(Rect? overlay, bool dim, bool dragging, bool hidden = false);
}

// An off-screen document can start laying out at the destination size without
// giving it the destination's visual, focus or service authority.
internal interface ICompanionViewportSurface
{
    void SetInitialSize(Size size);
}

internal sealed partial class RemoteHostsViewModel
{
    internal event Action<double, bool>? DragRequested;

    internal void MoveSurface(double progress, bool blocked)
    {
        if (_opening is { Ready: true, Surface: ICompanionDrawerSurface surface })
            surface.SetDrawer(CompactConnected, progress, blocked,
                () => { if (_opening?.Surface == surface) Dismiss(); },
                (distance, released) => { if (_opening?.Surface == surface) DragRequested?.Invoke(distance, released); });
    }

    public sealed class PresentationRow(RuntimeBrowserView view)
    {
        internal RuntimeBrowserView View => view;
        public string Name => string.IsNullOrWhiteSpace(view.DisplayName) ? view.ViewId : view.DisplayName;
    }

    private sealed class Opening(Selection selection, PackageRow row, CancellationTokenSource stop)
    {
        internal Selection Selection => selection;
        internal PackageRow Row => row;
        internal CancellationTokenSource Stop => stop;
        internal Document? Document;
        internal ICompanionSurface? Surface => Document?.Surface;
        internal RuntimeBrowserView? View;
        internal WorkspacePane? Pane;
        internal Task Placement = Task.CompletedTask;
        internal bool Ready;
    }

    private readonly CompanionPresentation _downloads = new(companions.Assets);
    private Opening? _opening;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowHome), nameof(ShowStandard), nameof(ModalOpen))] private bool _showingPresentation;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowPresentationHeader))] private bool _privateView;
    [ObservableProperty] private string _presentationTitle = "";
    [ObservableProperty] private string _presentationStatus = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Presenting))] private Control? _presentationContent;
    public bool Presenting => PresentationContent is not null;
    [ObservableProperty] private IReadOnlyList<PresentationRow> _presentationViews = [];

    [RelayCommand]
    internal Task InspectPackageAsync(PackageRow row)
    {
        if (!(ShowingPackages || CompactConnected && OnPackages) || Catalog?.Rows.Contains(row) != true)
            return Task.CompletedTask;
        _follow = _pendingFollow = false;
        return InspectAsync(row, null);
    }

    private async Task InspectAsync(PackageRow row, RuntimeBrowserView? requested)
    {
        if (ChangingPage || Editing || _opening is not null || !row.CanOpen
            || _selection is not { Connection: { } session, Packages: { BootstrapState: RuntimeBootstrapState.Ready } page } attempt) return;
        Notice = "";
        var opening = _opening = new(attempt, row, CancellationTokenSource.CreateLinkedTokenSource(attempt.Stop.Token));
        PrivateView = requested?.ShowInHotbar != true;
        ShowingPresentation = true;
        PresentationTitle = row.Name;
        PresentationStatus = "";
        if (requested is not null)
        {
            var selected = new PresentationRow(requested);
            PresentationViews = [selected];
            await (opening.Placement = OpenViewAsync(selected));
            return;
        }
        PresentationStatus = "Checking available views…";
        try
        {
            var key = PresentationKey(page, row.Package);
            var inventory = await InventoryAsync(attempt, session, key).WaitAsync(opening.Stop.Token);
            if (_opening != opening) return;
            if (CompactConnected && inventory.Views.Length == 1)
            {
                var only = new PresentationRow(inventory.Views[0]);
                PresentationViews = [only];
                await OpenViewAsync(only);
                return;
            }
            PresentationViews = inventory.Views.Select(v => new PresentationRow(v)).ToArray();
            PresentationStatus = "Choose a view";
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (_opening == opening) PresentationStatus = "This view is unavailable. Check the package on the Host.";
        }
    }

    [RelayCommand]
    internal async Task OpenViewAsync(PresentationRow row)
    {
        if (_opening is not { View: null } opening || !PresentationViews.Contains(row)
            || _selection != opening.Selection || _selection is not { Connection: { } session, Current: { } current,
                Packages: { } catalog } attempt)
            return;
        var token = opening.Stop.Token;
        opening.View = row.View;
        PrivateView = !row.View.ShowInHotbar;
        if (WideConnected && row.View.ShowInHotbar &&
            MenuViews.FirstOrDefault(m => m.Item.Package == opening.Row.Package && m.Item.View == row.View) is { } menu)
        {
            await CloseViewAsync();
            await SelectPaneAsync(menu, RegionOf(menu), toggle: false);
            return;
        }
        _follow = row.View.ShowInHotbar;
        // A compact package picker can go directly to its only view. Once a
        // workspace view owns the screen, rotation must not reopen Packages.
        if (CompactConnected && _follow) ShowingPackages = false;
        UpdateCurrentView();
        PresentationViews = [];
        PresentationTitle = PrivateView ? opening.Row.Name : row.Name;
        PresentationStatus = "";
        try
        {
            var inventory = await AcquireAsync(opening, session, catalog, token);
            if (!IsLive(opening)) return;
            // Settings and other private panels have no shared hotbar slot.
            if (row.View.ShowInHotbar)
            {
                var next = Select(current.Navigation, inventory.First.Key.PackageId, row.View);
                if (attempt.Current!.Revision == current.Revision && next != current.Navigation)
                {
                    await CommitNavigationAsync(attempt, session, current, next);
                    if (_opening != opening) return;
                    // The write (or its reconciliation read) can outlive the
                    // approval obtained before navigation.
                    await CompanionPresentation.RevalidateAsync(session, inventory, token);
                }
                if (_opening != opening) return;
                if (!IsFocused(opening, attempt.Current!.Navigation))
                {
                    Notice = "The selection changed on another device.";
                    await CloseViewAsync();
                    return;
                }
            }
            await RevealAsync(opening, token);
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (_opening != opening) return;
            PresentationStatus = OnSettings
                ? "Couldn’t open these settings. Select the package again to retry."
                : "Couldn’t open this view. Return to Packages to try again.";
            opening.Stop.Cancel();
            await ReleaseSurfaceAsync(opening, failed: true);
        }
    }

    private bool IsLive(Opening opening) => _selection == opening.Selection && !opening.Stop.IsCancellationRequested
        && (opening.Pane is { } pane ? _panes.GetValueOrDefault(pane) == opening : _opening == opening);

    private async Task FailViewAsync(Opening opening, string reason)
    {
        if (opening.Pane is { } pane)
        {
            pane.Status = reason;
            pane.Failed = true;
            opening.Stop.Cancel();
            if (CompactConnected)
            {
                await RetirePaneAsync(pane);
                return;
            }
            await ReleaseSurfaceAsync(opening, failed: true);
            return;
        }
        Notice = reason;
        await CloseViewAsync();
    }

    private static bool IsFocused(Opening opening, RuntimeShellNavigation nav)
        => nav.PrimaryViewId == opening.View!.ViewId
            && new[] { nav.LeftTop, nav.Middle, nav.RightTop, nav.LeftBottom, nav.RightBottom }
                .Contains(new RuntimeShellView(opening.Row.Package.PackageId, opening.View.ViewId));

    private static RuntimeShellNavigation Select(RuntimeShellNavigation nav, string package, RuntimeBrowserView view)
    {
        var selection = new RuntimeShellView(package, view.ViewId);
        var focused = nav with { PrimaryViewId = view.ViewId };
        foreach (var existing in new[] { nav.LeftTop, nav.Middle, nav.RightTop, nav.LeftBottom, nav.RightBottom })
        {
            if (existing is null || !StringComparer.OrdinalIgnoreCase.Equals(existing.ViewId, view.ViewId)) continue;
            return existing == selection ? focused : nav;
        }
        if (StringComparer.OrdinalIgnoreCase.Equals(nav.ClosedMiddle?.ViewId, view.ViewId))
            focused = focused with { ClosedMiddle = null };
        return view.Placement switch
        {
            "leftTop" => focused with { LeftTop = selection },
            "rightTop" => focused with { RightTop = selection },
            "leftBottom" => focused with { LeftBottom = selection },
            "rightBottom" => focused with { RightBottom = selection },
            "middle" => focused with { Middle = selection, ClosedMiddle = null },
            _ => throw new InvalidDataException(),
        };
    }

    [RelayCommand]
    internal async Task CloseViewAsync()
    {
        var opening = _opening;
        if (opening is null && _pausedView is null) return;
        _pausedView = null;
        _opening = null;
        UpdateCurrentView();
        ShowingPresentation = false;
        PrivateView = false;
        PresentationTitle = PresentationStatus = "";
        PresentationViews = [];
        if (opening is null) return;
        opening.Stop.Cancel();
        opening.Stop.Dispose();
        await ReleaseSurfaceAsync(opening);
    }
}
