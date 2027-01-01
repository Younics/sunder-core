using Sunder.Companions;
using Sunder.Runtime.Contracts;

namespace Sunder.App.ViewModels;

internal sealed partial class RemoteHostsViewModel
{
    private bool VisibleWorkspace(Opening opening)
        => opening.Ready && IsLive(opening) && opening.View?.ShowInHotbar == true
           && Connected && !Busy && !ChangingPage && !Editing && !EditingPins && !DrawerOpen && !PopupOpen
           && (opening.Pane is null
               ? CompactConnected && ShowingPresentation && !PrivateView
               : WideConnected && !ModalOpen && !_dim && !_dragging && !_cover.HasValue);

    private async Task<bool> FollowLinkAsync(Document source, string body, CancellationToken token)
    {
        if (source.Owner is not { } caller || !VisibleWorkspace(caller)
            || _selection is not { Connection: { CanPrepare: true } session, Current: { } current, Link: null,
                Packages: { BootstrapState: RuntimeBootstrapState.Ready, PackageOperationActive: false } catalog } attempt
            || !_menu.Any(r => r.Item.Package == caller.Row.Package && r.Item.View == source.View)
            || CompanionViewRequest.Parse(body, source.Key.PackageId, source.View.ViewId, source.Links) is not { } request)
            return false;

        // Settings links open an existing private presentation, never the
        // shell's credentials editor. They carry no field names or values.
        var row = request.Link is { } link
            ? MenuViews.SingleOrDefault(r => r.Key == new RuntimeShellView(link.ToPackage, link.ToView))
            : PackageSettings.SingleOrDefault(r => r.CanOpen && r.Item.Package.PackageId == request.SettingsPackage
                && CompanionMenuRules.IsSettings(r.Item));
        if (row is null || !new PackageRow(row.Item.Package).CanOpen) return false;

        var ticket = _selectionTicket;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, source.Stop.Token);
        bool Current() => !stop.IsCancellationRequested && _selection == attempt && _menu.Contains(row)
            && attempt.Packages is { BootstrapState: RuntimeBootstrapState.Ready, PackageOperationActive: false } page
            && page.RuntimeInstanceId == catalog.RuntimeInstanceId && page.SessionGeneration == catalog.SessionGeneration;
        bool CanSelect() => Current() && ticket == _selectionTicket && attempt.Current?.Revision == current.Revision
            && source.Owner == caller && VisibleWorkspace(caller);

        // Check the verified reciprocal declaration before running a new
        // destination. A declined link must never claim a pane.
        if (!_documents.TryGetValue(row.Key, out var destination))
        {
            MakeRoom();
            destination = StartDocument(attempt, session, catalog, row.Item.Package, row.Item.View!, null,
                links => CanSelect() && (request.Link is null || links.Contains(request.Link)));
        }
        if (destination.View != row.Item.View || destination.Key.Version != row.Item.Package.Version
            || destination.Key.SourceContentIdentity != row.Item.Package.SourceContentIdentity
            || destination.Key.RuntimeInstanceId != catalog.RuntimeInstanceId
            || destination.Key.SessionGeneration != catalog.SessionGeneration || destination.Stop.IsCancellationRequested)
            return false;

        var mutation = Guid.NewGuid();
        ClearLastFrames();
        attempt.Link = (mutation, stop);
        destination.FollowingLink = true;
        try
        {
            using var retired = destination.Stop.Token.Register(stop.Cancel);
            var target = await destination.Startup.WaitAsync(stop.Token);
            var origin = await source.Startup.WaitAsync(stop.Token);
            if (target is null || origin is null || !CanSelect() || destination.Navigation is not { } channel
                || request.Link is { } route && !destination.Links.Contains(route)) return false;

            Task CheckAccessAsync()
            {
                // Both views can belong to the very same inspected projection.
                // Share only this check; each navigation phase asks the Host again.
                var check = CompanionPresentation.RevalidateAsync(session, origin, stop.Token);
                return ReferenceEquals(origin, target) ? check
                    : Task.WhenAll(check, CompanionPresentation.RevalidateAsync(session, target, stop.Token));
            }
            await CheckAccessAsync();
            if (!CanSelect()) return false;

            if (request.Link is null)
            {
                await ShowDestinationAsync("settings");
                if (!Current() || !OnSettings || _selectionTicket != ticket + 1) return false;
                var placement = ShowMenuViewAsync(row);
                var placementTicket = _selectionTicket;
                var editor = destination.Owner;
                try
                {
                    await placement.WaitAsync(stop.Token);
                    return Current() && row.Current && editor is { Ready: true } && IsLive(editor);
                }
                finally
                {
                    // Only undo this request's private placement. A user can
                    // switch editors or take over the same editor during reveal.
                    if (stop.IsCancellationRequested && _selection == attempt && OnSettings
                        && _selectionTicket == placementTicket && editor is not null && _opening == editor)
                        ShowViews();
                }
            }

            // Keep any accepted parameters local to these two documents.
            // Only the ordinary, revision-fenced view selection is shared.
            CancellationTokenRegistration detached = default;
            try
            {
                return await channel.DeliverAsync(request.Parameters, async () =>
                {
                    await CheckAccessAsync();
                    if (!CanSelect()) return false;
                    var next = WideConnected ? PaneNavigation(current.Navigation, row, RegionOf(row), toggle: false)
                        : Select(current.Navigation, row.Key.PackageId, row.Item.View!);
                    var changed = next != current.Navigation;
                    if (changed)
                    {
                        // Apply places the target on both layouts. Cancellation
                        // stops the local delivery, but an outstanding Host edit
                        // must finish reconciliation even if the source leaves.
                        await CommitNavigationAsync(attempt, session, current, next, mutation).WaitAsync(stop.Token);
                    }
                    bool Selected() => Current() && attempt.Current is { } selected && selected.Navigation == next
                        && selected.Revision == current.Revision + (changed ? 1 : 0)
                        && selected.LastMutationId == (changed ? mutation : current.LastMutationId);
                    if (!Selected() || destination.Owner is not { } opening || !IsLive(opening)) return false;
                    detached = opening.Stop.Token.Register(stop.Cancel);
                    await opening.Placement.WaitAsync(stop.Token);
                    await CheckAccessAsync();
                    return Selected() && destination.Owner == opening && VisibleWorkspace(opening)
                        && IsFocused(opening, attempt.Current!.Navigation);
                }, stop.Token);
            }
            finally { detached.Dispose(); }
        }
        finally
        {
            attempt.Link = null;
            destination.FollowingLink = false;
            if (destination.Owner is null && !destination.Startup.IsCompleted)
                await RetireDocumentAsync(destination);
        }
    }
}
