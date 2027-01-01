using System.Net.WebSockets;
using CommunityToolkit.Mvvm.Input;
using Sunder.App.Services;
using Sunder.Companions;
using Sunder.Runtime.Contracts;

namespace Sunder.App.ViewModels;

internal sealed partial class RemoteHostsViewModel
{
    // Keep the destination and shell layout separate from the lifetime of an
    // admitted session. A retry has no invitation, launch ticket or write to replay.
    private sealed class Recovery(RememberedHost? host, bool local, bool restoreLayout)
    {
        internal RememberedHost? Host => host;
        internal bool Local => local;
        internal bool Workspace => host is null || host.Workspace;
        internal bool RequiresInternet => !local && host?.Profile.Direct is null;
        internal bool RestoreLayout => restoreLayout;
        internal CancellationTokenSource? Pending;
        internal long? StoppedAt;
    }

    private Recovery? _recovery;
    private (RuntimeCompanionPackage Package, RuntimeBrowserView? View)? _pausedView;
    private RuntimeShellNavigationSnapshot? _capturedLayout;

    private sealed class LastFrame(RememberedHost host, RuntimeBrowserPresentationKey key, string projection,
        RuntimeBrowserView view, string? region, IDisposable? image, ICompanionDraft? draft) : IDisposable
    {
        internal RuntimeBrowserPresentationKey Key => key;
        internal bool Matches(Document document, Opening opening) => opening.Selection.Connection?.Host == host
            && document.Key == key && document.View == view && opening.Pane?.Region == region;

        internal bool Restore(Document document, Opening opening, ICompanionSurface surface)
        {
            if (!Matches(document, opening) || document.ProjectionIdentity != projection) return false;
            if (draft is { } transfer)
            {
                draft = null;
                using (transfer) transfer.Restore(surface);
            }
            return true;
        }

        public void Dispose()
        {
            draft?.Dispose();
            draft = null;
            image?.Dispose();
        }
    }
    private readonly Dictionary<RuntimeShellView, LastFrame> _lastFrames = [];
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    public bool HasWorkspace => Connected || _recovery?.RestoreLayout == true;
    public bool Reconnecting => _recovery?.Pending is not null;
    public bool CanReconnect => _recovery is { Pending: null };
    public bool ShowConnectionStatus => _recovery is not null || OpeningWorkspace;
    public bool CanStartRuntime => InstalledDesktop && StartRuntime is not null && _recovery is { Pending: null, StoppedAt: not null };
    public bool ShowWelcomeStart => CanStartRuntime && !HasWorkspace;
    public bool ShowDeviceAction => !InstalledDesktop || HasWorkspace;
    public string ConnectionStatus => OpeningWorkspace ? "Connecting…" : Reconnecting ? "Reconnecting…" : "Reconnect";
    private string? DeviceInterruption => _recovery is null ? null : Reconnecting ? "Reconnecting…"
        : CanStartRuntime ? "Runtime stopped"
        : !_online && _recovery?.RequiresInternet == true ? "Offline"
        : "Disconnected";

    private void ConnectionChanged()
    {
        OnPropertyChanged(nameof(HasWorkspace));
        OnPropertyChanged(nameof(Reconnecting));
        OnPropertyChanged(nameof(CanReconnect));
        OnPropertyChanged(nameof(CanStartRuntime));
        OnPropertyChanged(nameof(ShowWelcomeStart));
        OnPropertyChanged(nameof(ShowDeviceAction));
        OnPropertyChanged(nameof(ShowConnectionStatus));
        OnPropertyChanged(nameof(ConnectionStatus));
        OnPropertyChanged(nameof(WorkspaceHint));
        Picker?.SetInterruption(DeviceInterruption, CanStartRuntime);
    }

    private static bool Transient(Exception error) => !CompanionChannel.IsRejection(error) && error switch
    {
        CompanionRequestException request => request.Code is CompanionMessage.Stale or CompanionMessage.Unavailable
            or CompanionMessage.Cancelled,
        IOException or WebSocketException or HttpRequestException or TimeoutException
            or OperationCanceledException or ObjectDisposedException => true,
        _ => false,
    };

    [RelayCommand]
    internal Task ReconnectAsync() => CanReconnect ? RetryAsync(_recovery!) : Task.CompletedTask;

    [RelayCommand]
    internal Task StartRuntimeHereAsync() => CanStartRuntime
        ? RetryAsync(_recovery!, startAt: _recovery!.StoppedAt) : Task.CompletedTask;

    private Task ConnectionLostAsync(Selection previous, Exception error)
    {
        if (_disposed || _selection != previous) return Task.CompletedTask;
        if (previous.Connection?.Rejected == true || !Transient(error) || !Connected && !(InstalledDesktop && previous.Workspace))
            return LeaveAsync(Reason(error));

        HoldLastFrames();
        var target = _recovery = new(previous.Connection?.Host, previous.Local, Connected);
        _selection = null;
        ++_selectionTicket;
        _pendingFollow = false;
        _scan?.Cancel();
        ClearSignIn();
        ClosePopup();
        DrawerOpen = EditingPins = false;
        Notice = UnconfirmedChange() ?? "";
        var retiring = RetireConnectionAsync(previous);
        if (target.RestoreLayout) PauseViews();
        Connecting = Connected = Editing = ChangingPage = false;
        Changed();
        if (InstalledDesktop && error is RemoteRuntimeOfflineException { StoppedAt: { } generation })
            target.StoppedAt = generation;

        // A peer that drops immediately after each successful initial read
        // must not be able to reset the backoff indefinitely.
        var used = previous.RecoveredAt is { } time && Clock.GetElapsedTime(time) < TimeSpan.FromSeconds(10)
            ? previous.RecoveryAttempts : 0;
        return RetryAsync(target, retiring, used);
    }

    private void HoldLastFrames()
    {
        ClearLastFrames();
        // Only the installed owner's visible workspace is eligible. A paired
        // connection may have been revoked. Never retain a private editor.
        if (!InstalledDesktop || PrivateView || _selection is not
            { Local: true, Workspace: true, Link: null, Current: { } current, Connection.Host: { Workspace: true } host,
              Packages: { BootstrapState: RuntimeBootstrapState.Ready, PackageOperationActive: false } }) return;
        foreach (var document in _documents.Values)
        {
            if (document.Owner is not { } owner || !VisibleWorkspace(owner)
                || document.Surface is not { } surface || document.ProjectionIdentity is not { } projection) continue;
            // Ask before the transition makes the old document inert. The
            // sandbox supplies an optional draft only during its bounded close.
            var draft = surface.HoldDraft();
            var image = surface.HoldLastFrame();
            if (draft is not null || image is not null)
                _lastFrames.Add(document.Id, new(host, document.Key, projection, document.View, owner.Pane?.Region, image, draft));
        }
        if (_lastFrames.Count != 0) _capturedLayout = current;
    }

    private void ClearLastFrames()
    {
        foreach (var frame in _lastFrames.Values) frame.Dispose();
        _lastFrames.Clear();
        _capturedLayout = null;
    }

    private void ReleaseLastFrame(Opening opening)
    {
        if (opening.View is { } view && _lastFrames.Remove(new(opening.Row.Package.PackageId, view.ViewId), out var frame))
            frame.Dispose();
        if (_lastFrames.Count == 0) _capturedLayout = null;
    }

    private async Task ReleaseWhenReadyAsync(Opening opening, ICompanionSurface surface, CancellationToken token)
    {
        // Reveal starts layout. A browser can still have an opaque input guard
        // over the new frame until it has acknowledged its actual viewport.
        if (opening.View is not { } view) return;
        var id = new RuntimeShellView(opening.Row.Package.PackageId, view.ViewId);
        if (!_lastFrames.TryGetValue(id, out var image)) return;
        try { await surface.WaitForInputAsync(token); }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { }
        if (ReferenceEquals(_lastFrames.GetValueOrDefault(id), image)) ReleaseLastFrame(opening);
    }

    private async Task RetireConnectionAsync(Selection previous)
    {
        var cancelling = previous.Stop.CancelAsync();
        previous.MenuStop?.Cancel();
        _fieldDiscovery?.Cancel();
        CloseFields();
        StacksMarket?.ClearInputs();
        PackagesMarket?.ShowIcons(null);
        var documents = RetireDocumentsAsync();
        try
        {
            try { await cancelling; }
            finally { if (previous.Connection is { } session) await session.DisposeAsync(); }
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { }
        finally { previous.Stop.Dispose(); }
        await documents;
        // An observer may have reported a cancellation just before the
        // transport reader finished classifying a malformed response.
        if (previous.Connection?.Rejected == true) throw new InvalidDataException();
    }

    // Keep the slots in place, but never let a disconnected sandbox retain
    // input, service access or a credentials editor. Only the authenticated
    // replacement menu can populate them again.
    private void PauseViews()
    {
        foreach (var pane in _regions)
            if (pane.Selected is { } row) pane.PausedTitle = row.Name;
        _ = ClearWorkspaceAsync();
        if (_opening is not { } opening) return;
        _pausedView = (opening.Row.Package, opening.View);
        _opening = null;
        opening.Stop.Cancel();
        opening.Stop.Dispose();
        PresentationContent = null;
        PresentationViews = [];
        PresentationStatus = PrivateView ? "" : PresentationTitle;
    }

    private void ClearPausedPanes()
    {
        foreach (var pane in _regions) pane.PausedTitle = null;
        OnPropertyChanged(nameof(HasBottom));
        OnPropertyChanged(nameof(SplitBottom));
    }

    private void RestoreViews()
    {
        ClearPausedPanes();
        var detail = _pausedView;
        if (detail.HasValue) _ = CloseViewAsync();
        if (WideConnected) SyncWorkspace();
        else if (_follow) FollowPrimary();
        // A missing, moved or replaced view must never be covered by an old image.
        foreach (var (id, frame) in _lastFrames)
        {
            if (_documents.TryGetValue(id, out var document) && document.Owner is { } opening
                && frame.Matches(document, opening)) continue;
            ClearLastFrames();
            break;
        }
        // Shared views follow the Host's current navigation. A private view
        // must still have the same declaration and installed package bytes.
        if (detail is not { } prior || prior.View?.ShowInHotbar == true) return;
        var match = _menu.FirstOrDefault(row => row.Item.Package == prior.Package && row.Item.View == prior.View);
        if (match is not null && match.CanOpen) _ = ShowMenuViewAsync(match);
        else if (prior.View is null && Catalog?.Rows.FirstOrDefault(row => row.Package == prior.Package) is { } package)
            _ = InspectPackageAsync(package);
    }

    private async Task RetryAsync(Recovery target, Task? retiring = null, int used = 0, long? startAt = null)
    {
        if (_disposed || _recovery != target || target.Pending is not null) return;
        using var stop = target.Pending = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        if (retiring is null) target.StoppedAt = null;
        ConnectionChanged();
        try
        {
            if (retiring is not null) await retiring;
            stop.Token.ThrowIfCancellationRequested();
            if (target.StoppedAt.HasValue || target.RequiresInternet && !_online && retiring is not null) return;
            if (DevicesOpen) CloseDevices();
            try { await DrainDeviceChecksAsync(stop.Token); }
            catch (TimeoutException) { return; } // A pending OS prompt can outlive the device picker.
            for (; used < 3; ++used)
            {
                if (used > 0) await Task.Delay(TimeSpan.FromSeconds(used == 1 ? 1 : 3), Clock, stop.Token);
                stop.Token.ThrowIfCancellationRequested();
                try
                {
                    await RecoverSessionAsync(target, used + 1, startAt, stop.Token);
                    return;
                }
                catch (RemoteRuntimeOfflineException offline) when (InstalledDesktop && offline.StoppedAt.HasValue)
                {
                    target.StoppedAt = offline.StoppedAt;
                    return;
                }
                catch (Exception error) when (Transient(error))
                {
                    // A lost Start receipt may already have taken effect.
                    // Every subsequent attempt is a read-only readiness check.
                    startAt = null;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (_recovery == target && (!stop.IsCancellationRequested || CompanionChannel.IsRejection(error)))
                await LeaveAsync(target.Workspace ? WorkspaceHelp : Reason(error));
        }
        finally
        {
            target.Pending = null;
            if (_recovery == target)
            {
                ConnectionChanged();
                // Online may have arrived while the cancelled dial was draining.
                if (!_disposed && stop.IsCancellationRequested && _online && target.RequiresInternet)
                    _ = RetryAsync(target);
            }
        }
    }

    private async Task RecoverSessionAsync(Recovery target, int attempts, long? startAt, CancellationToken token)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(startAt.HasValue ? 35 : target.Local ? 6 : 20), Clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        var session = target.Workspace
            ? startAt is { } generation
                ? await StartRuntime!(generation, stop.Token)
                : await Workspace!(null, target.Host, stop.Token)
            : await Route(target.Local).ConnectAsync(target.Host!, stop.Token);
        if (session is null) throw new InvalidDataException();
        RuntimeShellNavigationSnapshot navigation;
        RuntimeCompanionPackagePage catalog;
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            if (session.Rejected || session.Host.Workspace != target.Workspace || target.Host is not null && session.Host != target.Host)
                throw new InvalidDataException();
            navigation = await session.ReadAsync(stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            catalog = await session.ReadPackagesAsync(navigation.RuntimeInstanceId, 0, stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            session.ConnectionClosed.ThrowIfCancellationRequested();
            if (session.Rejected || catalog.RuntimeInstanceId != navigation.RuntimeInstanceId || !CompanionPackageRules.ValidPage(catalog, 0))
                throw new InvalidDataException();
            if (catalog.BootstrapState != RuntimeBootstrapState.Ready || catalog.PackageOperationActive || _lastFrames.Values.Any(frame =>
                frame.Key.RuntimeInstanceId != navigation.RuntimeInstanceId || frame.Key.SessionGeneration != catalog.SessionGeneration))
                ClearLastFrames();
        }
        catch
        {
            await session.DisposeAsync();
            if (session.Rejected) throw new InvalidDataException();
            throw;
        }
        var attempt = _selection = new Selection
        {
            Connection = session, Enrollment = session.Host.Profile.DeviceId, Local = target.Local,
            Workspace = target.Workspace, RequiresInternet = target.RequiresInternet,
            RecoveryAttempts = attempts, RecoveredAt = Clock.GetTimestamp(),
        };
        _recovery = null;
        Activate(attempt, navigation, catalog, target.RestoreLayout);
    }
}
