using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using Sunder.App.Services;
using Sunder.Companions;
using Sunder.Runtime.Contracts;

namespace Sunder.App.ViewModels;

internal sealed partial class RemoteHostsViewModel
{
    // The document belongs to the authenticated menu. An Opening owns only
    // its current placement and may disappear while the document is starting.
    private sealed class Document(RuntimeBrowserPresentationKey key, RuntimeBrowserView view, CancellationTokenSource stop)
    {
        internal RuntimeBrowserPresentationKey Key => key;
        internal RuntimeBrowserView View => view;
        internal RuntimeShellView Id { get; } = new(key.PackageId, view.ViewId);
        internal CancellationTokenSource Stop => stop;
        internal Opening? Owner;
        internal ICompanionSurface? Surface;
        internal string? ProjectionIdentity;
        internal BrowserViewLink[] Links = [];
        internal CompanionViewChannel? Navigation;
        internal bool FollowingLink;
        internal Task<CompanionPresentation.Inventory?> Startup = null!;
        internal long LastUse;
    }

    // With a very large menu, foreground requests can replace a parked
    // document. The Runtime independently limits callers on each connection.
    private const int MaxDocuments = CompanionBrowserRules.MaxSurfaces;
    private readonly Dictionary<RuntimeShellView, Document> _documents = [];
    // Eviction immediately removes the old visual, but its outstanding read
    // and Host caller still count until the service client finishes closing.
    private readonly SemaphoreSlim _serviceSlots = new(MaxDocuments, MaxDocuments);
    private readonly SemaphoreSlim _legacySlots = new(6, 6);
    private readonly Dictionary<RuntimeBrowserPresentationKey, Task<CompanionPresentation.Inventory>> _inventories = [];
    private sealed record Prefetch(CompanionPresentation.Inventory Inventory, Task<IReadOnlyDictionary<string, byte[]>> Files);
    private Prefetch? _prefetch;
    private CancellationTokenSource? _documentLifetime;
    private long _lastUse;
    internal Task Preparation { get; private set; } = Task.CompletedTask;
    [ObservableProperty] private string _preparationStatus = "";
    internal Panel? Parking { get; set; }
    internal Control? PresentationArea { get; set; }

    private Task<CompanionPresentation.Inventory> InventoryAsync(Selection attempt, IRemoteSession session,
        RuntimeBrowserPresentationKey key)
    {
        _documentLifetime ??= CancellationTokenSource.CreateLinkedTokenSource(attempt.Stop.Token, session.ConnectionClosed);
        if (!_inventories.TryGetValue(key, out var pending) || pending.IsFaulted || pending.IsCanceled)
        {
            // Opening packages from the catalog must not keep a second copy
            // of the entire menu's inventories outside the bounded cache.
            if (_inventories.Count > MaxDocuments)
            {
                var resident = _documents.Values.Select(d => d.Key).ToHashSet();
                if (_prefetch is not null) resident.Add(_prefetch.Inventory.First.Key);
                foreach (var stale in _inventories.Keys.Where(k => !resident.Contains(k)).ToArray())
                    _inventories.Remove(stale);
            }
            _inventories[key] = pending = _downloads.DiscoverAsync(session, key, _documentLifetime.Token);
        }
        return pending;
    }

    private async Task PrepareMenuAsync(Selection attempt, IRemoteSession session,
        RuntimeCompanionPackagePage catalog, IReadOnlyList<MenuRow> rows)
    {
        // A menu entry authorizes discovery, never execution. Restored panes
        // already own their downloads. Read one other projection at a time
        // so discovery does not evict an active transfer from the Host cache.
        var ordered = rows.Where(row => row.CanOpen)
            .OrderByDescending(row => row.Pinned).ThenByDescending(row => row.Item.View!.ShowInHotbar)
            .GroupBy(row => PresentationKey(catalog, row.Item.Package))
            .Where(group => !_documents.Values.Any(document => document.Key == group.Key)).ToArray();
        if (ordered.Length == 0) return;
        var foreground = Task.WhenAll(_panes.Values.Select(pane => pane.Placement)
            .Append(_opening?.Placement ?? Task.CompletedTask));
        var priority = foreground.IsCompleted ? Task.CompletedTask
            : Task.WhenAny(foreground, Task.Delay(TimeSpan.FromSeconds(5), attempt.Stop.Token));
        bool Current() => _selection == attempt && _menu == rows && !session.ConnectionClosed.IsCancellationRequested;
        for (var i = 0; i < ordered.Length; ++i)
        {
            if (!Current()) return;
            PreparationStatus = $"Preparing view files… {i} of {ordered.Length}";
            var group = ordered[i];
            if (!_documents.Values.Any(document => document.Key == group.Key))
                await PrepareFilesAsync(attempt, session, group);
            // Give the first reveal priority, but never let a stalled frame
            // prevent the remaining files from becoming available.
            if (i == 0 && Current()) await priority;
        }
        if (Current()) PreparationStatus = "";
    }

    private async Task PrepareFilesAsync(Selection attempt, IRemoteSession session,
        IGrouping<RuntimeBrowserPresentationKey, MenuRow> group)
    {
        var key = group.Key;
        var inspection = InventoryAsync(attempt, session, key);
        var token = _documentLifetime!.Token;
        Prefetch? pending = null;
        try
        {
            var inventory = await inspection.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            bool Selected() => _documents.Values.Any(document => document.Key == key);
            if (Selected() || !group.Any(row => inventory.Views.Contains(row.Item.View!))) return;
            pending = _prefetch = new(inventory, _downloads.DownloadAsync(session, inventory, static _ => { }, token, Selected));
            await pending.Files;
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (_inventories.GetValueOrDefault(key) == inspection && !_documents.Values.Any(d => d.Key == key))
                _inventories.Remove(key);
        }
        finally
        {
            // Keep the bounded inventory and file cache, never a second set
            // of file references per prepared package.
            if (ReferenceEquals(_prefetch, pending)) _prefetch = null;
        }
    }

    private static RuntimeBrowserPresentationKey PresentationKey(RuntimeCompanionPackagePage catalog, RuntimeCompanionPackage package)
        => new(catalog.RuntimeInstanceId, catalog.SessionGeneration, package.PackageId, package.Version, package.SourceContentIdentity);

    private Document StartDocument(Selection attempt, IRemoteSession session, RuntimeCompanionPackagePage catalog,
        RuntimeCompanionPackage package, RuntimeBrowserView view, Opening? owner,
        Func<BrowserViewLink[], bool>? acceptLink = null)
    {
        var key = PresentationKey(catalog, package);
        var inventory = InventoryAsync(attempt, session, key);
        var document = new Document(key, view, CancellationTokenSource.CreateLinkedTokenSource(_documentLifetime!.Token))
            { Owner = owner, LastUse = ++_lastUse };
        if (owner is not null) owner.Document = document;
        _documents.Add(document.Id, document);
        document.Startup = StartDocumentAsync(document, session, inventory, acceptLink);
        return document;
    }

    private async Task<CompanionPresentation.Inventory?> StartDocumentAsync(Document document,
        IRemoteSession session, Task<CompanionPresentation.Inventory> inspection, Func<BrowserViewLink[], bool>? acceptLink)
    {
        var token = document.Stop.Token;
        void Status(string text)
        {
            if (document.Owner is not { } owner || !IsLive(owner)) return;
            if (owner.Pane is { } pane) pane.Status = text;
            else PresentationStatus = text;
        }
        try
        {
            var inventory = await inspection.WaitAsync(token);
            if (!inventory.Views.Contains(document.View)) throw new InvalidDataException();
            var files = _prefetch is { } pending && ReferenceEquals(pending.Inventory, inventory)
                ? await pending.Files.WaitAsync(token)
                : await _downloads.DownloadAsync(session, inventory, percent => Status($"Loading view… {percent}%"), token);
            token.ThrowIfCancellationRequested();
            if (files.TryGetValue(BrowserViewLink.FileName, out var links))
                document.Links = BrowserViewLink.Read(document.Key.PackageId,
                    inventory.Views.Where(v => v.ShowInHotbar).Select(v => v.ViewId), links);
            if (document.Owner is null && acceptLink?.Invoke(document.Links) != true) throw new InvalidDataException();
            Status("Opening view…");
            var surface = document.Surface = createSurface?.Invoke() ?? throw new NotSupportedException();
            document.Navigation = new(surface, (body, stop) => FollowLinkAsync(document, body, stop));
            surface.SetLightTheme(LightTheme);
            if (surface is ICompanionViewportSurface viewport && document.Owner is { } owner)
                viewport.SetInitialSize(owner.Pane?.Viewport ?? PresentationArea?.Bounds.Size ?? default);
            Park(surface);
            _ = ObserveServicesAsync(document, session, surface, inventory.First, token);
            token.ThrowIfCancellationRequested();
            await surface.ShowAsync(document.View, files, token);
            await CompanionPresentation.RevalidateAsync(session, inventory, token);
            document.ProjectionIdentity = inventory.First.ProjectionIdentity;
            _ = WatchAccessAsync(document, session, inventory, token);
            return inventory;
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            await RetireDocumentAsync(document);
            return null;
        }
    }

    private async Task<CompanionPresentation.Inventory> AcquireAsync(Opening opening, IRemoteSession session,
        RuntimeCompanionPackagePage catalog, CancellationToken token)
    {
        var package = opening.Row.Package;
        var view = opening.View!;
        var id = new RuntimeShellView(package.PackageId, view.ViewId);
        if (_documents.TryGetValue(id, out var document))
        {
            if (document.Owner is not null || document.View != view || document.Key.RuntimeInstanceId != catalog.RuntimeInstanceId
                || document.Key.SessionGeneration != catalog.SessionGeneration || document.Key.Version != package.Version
                || document.Key.SourceContentIdentity != package.SourceContentIdentity) throw new InvalidDataException();
            opening.Document = document;
            document.Owner = opening;
            document.LastUse = ++_lastUse;
        }
        else
        {
            MakeRoom();
            document = StartDocument(opening.Selection, session, catalog, package, view, opening);
        }
        var ready = document.Startup.IsCompletedSuccessfully;
        if (!ready)
        {
            if (opening.Pane is { } pane) pane.Status = "Preparing view…";
            else PresentationStatus = "Preparing view…";
        }
        var inventory = await document.Startup.WaitAsync(token) ?? throw new InvalidDataException();
        // A previous preparation, even for this exact pairing and generation,
        // never replaces a current authorization check before showing it.
        if (ready) await CompanionPresentation.RevalidateAsync(session, inventory, token);
        token.ThrowIfCancellationRequested();
        if (document.Stop.IsCancellationRequested || document.Owner != opening) throw new InvalidDataException();
        return inventory;
    }

    private void MakeRoom()
    {
        if (_documents.Count < MaxDocuments) return;
        var oldest = _documents.Values.Where(item => item.Owner is null && !item.FollowingLink).MinBy(item => item.LastUse);
        if (oldest is null) throw new InvalidOperationException();
        _ = RetireDocumentAsync(oldest);
    }

    private async Task RevealAsync(Opening opening, CancellationToken token)
    {
        if (opening.Document is not { Surface: { } surface } document || document.Stop.IsCancellationRequested)
            throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
        if (!IsLive(opening) || document.Owner != opening) return;
        // The freshly checked inventory must match, even if the package's
        // installed source and version stayed the same. Restore before input.
        if (_lastFrames.TryGetValue(document.Id, out var previous) && !previous.Restore(document, opening, surface))
            ReleaseLastFrame(opening);
        await surface.RevealAsync(token);
        if (!IsLive(opening) || document.Owner != opening || document.Stop.IsCancellationRequested) return;
        Parking?.Children.Remove(surface.Content);
        opening.Ready = true;
        if (opening.Pane is { } pane)
        {
            pane.Status = "";
            pane.Content = surface.Content;
            ApplyCover(opening);
        }
        else
        {
            PresentationStatus = "";
            if (surface is ICompanionWorkspaceSurface window) window.Cover(null, false, false);
            PresentationContent = surface.Content;
        }
        if (_lastFrames.Count != 0) _ = ReleaseWhenReadyAsync(opening, surface, token);
    }

    private void Park(ICompanionSurface surface)
    {
        // Native WebViews need a visual root during initialization. Keep the
        // sandbox hidden and inert until the selected presenter takes it.
        if (surface is ICompanionWorkspaceSurface window) window.Cover(null, false, false, hidden: true);
        if (Parking is { } panel && !panel.Children.Contains(surface.Content)) panel.Children.Add(surface.Content);
    }

    private async Task ObserveServicesAsync(Document document, IRemoteSession session, ICompanionSurface surface,
        RuntimeBrowserPage first, CancellationToken token)
    {
        try
        {
            var slots = session.CanPrepare ? _serviceSlots : _legacySlots;
            await slots.WaitAsync(token);
            try { await new CompanionServiceClient(session, surface, document.Navigation).RunAsync(first, document.View, token); }
            finally { slots.Release(); }
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { }
        await InvalidateAsync(document, "The package connection closed. Check the Host before reopening the view.");
    }

    private async Task WatchAccessAsync(Document document, IRemoteSession session,
        CompanionPresentation.Inventory inventory, CancellationToken token)
    {
        try
        {
            while (true)
            {
                // Policy expiry need not change the package generation.
                await Task.Delay(TimeSpan.FromSeconds(10), token);
                await CompanionPresentation.RevalidateAsync(session, inventory, token);
            }
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            await InvalidateAsync(document, "The Host can no longer confirm access to this view.");
        }
    }

    private async Task InvalidateAsync(Document document, string reason)
    {
        if (_documents.GetValueOrDefault(document.Id) != document) return;
        // A service reader can observe a dropped socket before either long
        // poll. Keep the same presentation selection in both orderings.
        if (_selection is { Connection.ConnectionClosed.IsCancellationRequested: true } attempt)
        {
            await ConnectionLostAsync(attempt, new EndOfStreamException());
            return;
        }
        var owner = document.Owner;
        var retiring = RetireDocumentAsync(document);
        if (owner is not null && IsLive(owner)) await FailViewAsync(owner, reason);
        await retiring;
    }

    private Task ReleaseSurfaceAsync(Opening opening, bool failed = false)
    {
        if (opening.Selection == _selection) ReleaseLastFrame(opening);
        if (opening.Pane is { } pane) pane.Content = null;
        else PresentationContent = null;
        if (opening.Document is not { } document || document.Owner != opening) return Task.CompletedTask;
        document.Owner = null;
        opening.Document = null;
        if (failed || document.Stop.IsCancellationRequested || _selection != opening.Selection
            || !document.Startup.IsCompletedSuccessfully && !document.FollowingLink
            || opening.Selection.Connection?.CanPrepare != true
            || !_menu.Any(row => row.Item.Package == opening.Row.Package && row.Item.View == opening.View))
            return RetireDocumentAsync(document);
        if (document.Surface is { } surface) Park(surface);
        return Task.CompletedTask;
    }

    private async Task RetireDocumentAsync(Document document)
    {
        if (_documents.GetValueOrDefault(document.Id) != document) return;
        _documents.Remove(document.Id);
        document.Owner = null;
        document.Stop.Cancel();
        document.Stop.Dispose();
        var draining = document.Navigation?.RetireAsync();
        document.Navigation = null;
        if (document.Surface is not { } surface) return;
        document.Surface = null;
        Parking?.Children.Remove(surface.Content);
        if (draining is { IsCompleted: false })
        {
            if (surface is ICompanionWorkspaceSurface window) window.Cover(null, false, false, hidden: true);
            await draining;
        }
        try { await surface.DisposeAsync(); }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { }
    }

    private Task RetireDocumentsAsync()
    {
        var retiring = Task.WhenAll(_documents.Values.ToArray().Select(RetireDocumentAsync));
        _documentLifetime?.Cancel();
        _documentLifetime?.Dispose();
        _documentLifetime = null;
        _inventories.Clear();
        _prefetch = null;
        Preparation = Task.CompletedTask;
        PreparationStatus = "";
        return retiring;
    }
}
