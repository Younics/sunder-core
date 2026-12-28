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
    Task ShowAsync(RuntimeBrowserView view, IReadOnlyDictionary<string, byte[]> files, CancellationToken token);
    Task RevealAsync(CancellationToken token);
    Task<string> NextAsync(CancellationToken token);
    Task ReplyAsync(int call, string kind, string body, CancellationToken token);
}

internal interface ICompanionDrawerSurface
{
    void SetDrawer(bool compact, double progress, bool blocked, Action dismiss, Action<double, bool> drag);
}

internal interface ICompanionWorkspaceSurface
{
    void Cover(Rect? overlay, bool dim, bool dragging, bool hidden = false);
}

internal sealed partial class RemoteHostsViewModel
{
    internal event Action<double, bool>? DragRequested;

    internal void MoveSurface(double progress, bool blocked)
    {
        if (_opening?.Surface is ICompanionDrawerSurface surface)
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
        internal CompanionPresentation.Inventory? Inventory;
        internal ICompanionSurface? Surface;
        internal Task Services = Task.CompletedTask;
        internal RuntimeBrowserView? View;
        internal WorkspacePane? Pane;
        internal bool Ready;
    }

    private CompanionPresentation _downloads = new();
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
        PresentationStatus = "Checking available views…";
        try
        {
            var p = row.Package;
            var key = new RuntimeBrowserPresentationKey(page.RuntimeInstanceId, page.SessionGeneration, p.PackageId,
                p.Version, p.SourceContentIdentity);
            var inventory = await CompanionPresentation.InspectAsync(session, key, opening.Stop.Token);
            if (_opening != opening) return;
            opening.Inventory = inventory;
            if (requested is not null)
            {
                if (!inventory.Views.Contains(requested)) throw new InvalidDataException();
                var selected = new PresentationRow(requested);
                PresentationViews = [selected];
                await OpenViewAsync(selected);
                return;
            }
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
        if (_opening is not { Inventory: { } inventory, View: null } opening || !PresentationViews.Contains(row)
            || _selection != opening.Selection || _selection is not { Connection: { } session, Current: { } current } attempt)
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
        UpdateCurrentView();
        PresentationViews = [];
        PresentationTitle = PrivateView ? opening.Row.Name : row.Name;
        PresentationStatus = "Verifying package…";
        try
        {
            await StartSurfaceAsync(opening, session, inventory, row.View, token);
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
            PresentationStatus = "";
            await opening.Surface!.RevealAsync(token);
            if (_opening != opening) return;
            opening.Ready = true;
            _ = WatchAccessAsync(opening, session, inventory, token);
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (_opening != opening) return;
            PresentationStatus = "Couldn’t open this view. Return to Packages to try again.";
            opening.Stop.Cancel();
            await ReleaseSurfaceAsync(opening);
        }
    }

    private bool IsLive(Opening opening) => _selection == opening.Selection && !opening.Stop.IsCancellationRequested
        && (opening.Pane is { } pane ? _panes.GetValueOrDefault(pane) == opening : _opening == opening);

    private async Task StartSurfaceAsync(Opening opening, IRemoteSession session, CompanionPresentation.Inventory inventory,
        RuntimeBrowserView view, CancellationToken token)
    {
        void Status(string value)
        {
            if (!IsLive(opening)) return;
            if (opening.Pane is { } pane) pane.Status = value;
            else PresentationStatus = value;
        }
        var files = await _downloads.DownloadAsync(session, inventory,
            value => Status($"Loading view… {value}%"), token);
        if (!IsLive(opening)) return;
        Status("Opening view…");
        var surface = opening.Surface = createSurface?.Invoke() ?? throw new NotSupportedException();
        surface.SetLightTheme(LightTheme);
        if (opening.Pane is { } pane)
        {
            pane.Content = surface.Content;
            ApplyCover(opening);
        }
        else PresentationContent = surface.Content;
        opening.Services = new CompanionServiceClient(session, surface).RunAsync(inventory.First, view, token);
        _ = ObserveServicesAsync(opening, token);
        if (!IsLive(opening)) return;
        await surface.ShowAsync(view, files, token);
        if (IsLive(opening)) await CompanionPresentation.RevalidateAsync(session, inventory, token);
    }

    private async Task ObserveServicesAsync(Opening opening, CancellationToken token)
    {
        try { await opening.Services; }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { }
        if (IsLive(opening)) await FailViewAsync(opening, "The package connection closed. Check the Host before reopening the view.");
    }

    private async Task WatchAccessAsync(Opening opening, IRemoteSession session, CompanionPresentation.Inventory inventory,
        CancellationToken token)
    {
        try
        {
            while (IsLive(opening))
            {
                // Policy expiry need not change the package generation.
                await Task.Delay(TimeSpan.FromSeconds(10), token);
                await CompanionPresentation.RevalidateAsync(session, inventory, token);
            }
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (IsLive(opening)) await FailViewAsync(opening, "The Host can no longer confirm access to this view.");
        }
    }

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
            await ReleaseSurfaceAsync(opening);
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
        if (_opening is not { } opening) return;
        _opening = null;
        UpdateCurrentView();
        ShowingPresentation = false;
        PrivateView = false;
        PresentationTitle = PresentationStatus = "";
        PresentationViews = [];
        opening.Stop.Cancel();
        opening.Stop.Dispose();
        await ReleaseSurfaceAsync(opening);
    }

    private async Task ReleaseSurfaceAsync(Opening opening)
    {
        if (opening.Pane is { } pane) pane.Content = null;
        else PresentationContent = null;
        if (opening.Surface is not { } surface) return;
        opening.Surface = null;
        try { await surface.DisposeAsync(); }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { }
    }
}
