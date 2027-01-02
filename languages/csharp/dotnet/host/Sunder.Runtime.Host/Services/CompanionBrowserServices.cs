using Sunder.Companions;
using Sunder.Package.Format;
using Sunder.Runtime.Contracts;

namespace Sunder.Runtime.Host.Services;

// A Runtime management token alone cannot mint a companion caller. The
// Supervisor must be the peer on the same-user pipe or Unix domain socket.
internal sealed class CompanionServicePeer(int pid)
{
    internal bool IsDesktop(HttpContext context)
        => context.Request.Headers[CompanionPackageRules.DesktopHeader] is ["1"] && IsSupervisor(context);

    internal bool IsSupervisor(HttpContext context)
    {
        try
        {
            return pid > 0 && !context.Request.Headers.ContainsKey("X-Sunder-Host-Forwarded")
                && AppPolicyPeerIdentity.Read(context).ProcessId == pid;
        }
        catch (PackagePolicyDeniedException) { return false; }
    }
}

internal sealed class CompanionBrowserServices(
    CompanionBrowserDelivery delivery, CompanionBrowserAccess access, RuntimeSessionOwner owner,
    RuntimeRpcBroker broker, RuntimeRpcPolicyOptions limits, PackageCallbackServer callbackServer) : IDisposable
{
    private readonly object _gate = new();
    // Prepared documents use the same individually authorized callers as
    // visible ones. Bound each connection independently of the Runtime limit.
    private const int MaxSurfacesPerConnection = CompanionBrowserRules.MaxSurfaces;
    private readonly record struct Connection(Guid Id, bool Desktop);
    private readonly record struct Slot(Connection Connection, Guid Surface);
    private readonly Dictionary<Slot, CompanionServiceSurface> _active = [];
    private readonly Dictionary<Slot, Opening> _opening = [];
    private readonly Dictionary<Connection, TaskCompletionSource> _readers = [];
    private bool _disposed;

    internal int OpeningCount { get { lock (_gate) return _opening.Count; } }
    internal int ReaderCount { get { lock (_gate) return _readers.Count; } }

    private sealed class Opening;

    internal async Task<RuntimeBrowserServiceFrame> ExchangeAsync(RuntimeBrowserServiceRequest request, CancellationToken token, bool desktop = false)
    {
        var (id, frame) = request;
        if (id == Guid.Empty || frame is null) throw Invalid();
        var connection = new Connection(id, desktop);
        // Only the Supervisor emits retire, even if the companion vanished
        // without sending a close. It cannot address another connection.
        var retire = frame.Kind == "retire" && frame.SurfaceId == Guid.Empty && frame.Call == 0
            && frame.Data.IsEmpty && frame.Presentation is null && frame.ViewId is null;
        if (!retire && !CompanionBrowserRules.Valid(frame)) throw Invalid();
        var slot = new Slot(connection, frame.SurfaceId);
        var ack = new RuntimeBrowserServiceFrame(frame.SurfaceId, "ack", frame.Call, default);
        // This read-only probe establishes support for independent observers.
        // It never acquires a view, refreshes a lease or opens a caller.
        if (frame.Kind == "preload") return ack;
        if (retire || frame.Kind == "close")
        {
            bool Matches(Slot key) => retire ? key.Connection == connection : key == slot;
            List<CompanionServiceSurface> closing = [];
            lock (_gate)
            {
                foreach (var key in _opening.Keys.Where(Matches).ToArray()) _opening.Remove(key);
                foreach (var key in _active.Keys.Where(Matches).ToArray())
                    if (_active.Remove(key, out var value)) closing.Add(value);
            }
            foreach (var value in closing) value.Retire();
            return ack;
        }
        if (frame.Kind == "open")
        {
            // Reserve before the first await. Closing an opening view must
            // invalidate that attempt even when the same ID is reused later.
            var pending = new Opening();
            lock (_gate)
            {
                if (_disposed || _active.Count + _opening.Count >= Math.Min(128, limits.MaxAppCallerSessions)
                    || _active.Keys.Concat(_opening.Keys).Count(k => k.Connection == connection) >= MaxSurfacesPerConnection
                    || _active.ContainsKey(slot) || !_opening.TryAdd(slot, pending)) throw Unavailable();
            }
            try { await OpenAsync(slot, frame, pending, token); }
            finally
            {
                lock (_gate)
                    if (_opening.GetValueOrDefault(slot) == pending) _opening.Remove(slot);
            }
            return ack;
        }

        CompanionServiceSurface surface;
        lock (_gate)
            if (!_active.TryGetValue(slot, out surface!)) throw Unavailable();
        try
        {
            await access.RequireAsync(surface.Key, token, desktop);
            surface.Touch();
            if (frame.Kind is not ("take" or "observe"))
            {
                surface.Accept(frame);
                return ack;
            }
            // The preparing client reserves one pending read per surface.
            // Earlier clients use the original shared observation slot.
            var reply = frame.Kind == "observe" ? await surface.TakeAsync(token)
                : await TakeAsync(connection, surface, token);
            await access.RequireAsync(surface.Key, token, desktop);
            surface.Lifetime.ThrowIfCancellationRequested();
            return reply;
        }
        catch
        {
            // A lost acknowledgement leaves the result uncertain. Retire the
            // surface instead of replaying the last operation on another one.
            Remove(slot, surface);
            throw;
        }
    }

    // One service observation slot per connection. Yield an idle turn when
    // another pane becomes readable, without consuming that pane's reply.
    private async Task<RuntimeBrowserServiceFrame> TakeAsync(Connection connection, CompanionServiceSurface surface,
        CancellationToken token)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CompanionServiceSurface[] siblings;
        lock (_gate)
        {
            if (!_readers.TryAdd(connection, changed)) throw Unavailable();
            siblings = _active.Where(p => p.Key.Connection == connection && p.Value != surface)
                .Select(p => p.Value).ToArray();
        }
        try { return await surface.TakeAsync(token, siblings, changed.Task); }
        finally { lock (_gate) _readers.Remove(connection); }
    }

    private async Task OpenAsync(Slot slot, RuntimeBrowserServiceFrame frame, Opening pending, CancellationToken token)
    {
        var presentation = frame.Presentation!;
        var key = presentation.Key;
        var desktop = slot.Connection.Desktop;
        var sessions = owner.State;
        await delivery.RequireViewAsync(presentation, frame.ViewId!, token, desktop);
        using var lease = sessions.AcquireLease();
        if (lease.Generation != key.SessionGeneration
            || !lease.Session.TryGetPackageSource(key.PackageId, out var source)
            || source is not { ContentIndex: { } index, Manifest: { } manifest }
            || !CompanionPackageCatalog.Visible(source, desktop)
            || source.ContentIdentity != key.SourceContentIdentity || manifest.Version != key.Version)
            throw Unavailable();

        SunderUiAccess? selection = null;
        CompanionPackageSettings? settings = null;
        CompanionPackageCallbacks? callbacks = null;
        IReadOnlyList<string>? browserMethods = null;
        bool rpc;
        if (manifest.Ui is { } ui)
        {
            // The caller names a view, never a set of methods, settings or resources.
            var view = ui.Views.SingleOrDefault(view => view.ViewId == frame.ViewId) ?? throw Unavailable();
            selection = view.Access.ForConnection(desktop);
            rpc = !selection.RpcMethods.IsEmpty;
            if (!view.ShowInHotbar && view.ViewId == source.PackageId + ".settings"
                && (source.HostRoles & PackageHostRoles.Runtime) != 0)
            {
                if (!selection.Settings.IsEmpty) settings = new(sessions, key, selection.Settings, source.Kind);
                if (desktop && view.Access.Desktop?.CallbackHandlers is { Length: > 0 } handlers)
                    callbacks = new(owner, callbackServer, key, source.Kind, handlers);
            }
        }
        else
        {
            if (!SunderPackageTargetResolver.TryResolveTarget(manifest, BrowserPresentationSource.Target, out var target)
                || target?.RequiredHostCapabilities is not { } capabilities) throw Unavailable();
            if (CompanionPackageSettings.CanOpen(source, target, frame.ViewId!))
                settings = new(sessions, key, target.BrowserAccess!.Settings);
            rpc = capabilities.Contains(SunderPackageFormat.RpcV1Capability, StringComparer.Ordinal);
            browserMethods = target.BrowserAccess?.RpcMethods ?? [];
        }
        if (!rpc && settings is null && callbacks is null) throw Unavailable();

        // This caller never enters the native App session table. Its identity,
        // activation and contract uses come exclusively from the active source.
        RuntimeRpcAppCallerSession? caller = null;
        var contracts = rpc ? await RuntimeRpcPackageMetadata.LoadContractsAsync(source, token) : null;
        await access.RequireAsync(key, token, desktop);
        if (contracts is not null)
        {
            caller = new RuntimeRpcAppCallerSession(source, key.PackageId, key.Version,
                RuntimeRpcPackageMetadata.GetManifestSha256(index),
                (manifest.UsesContracts ?? []).OfType<SunderPackageContractUseManifest>().ToArray(),
                contracts, key.SessionGeneration, Guid.NewGuid(), browserMethods, selection)
            {
                SessionId = "companion_" + Guid.NewGuid().ToString("N"),
            };
            caller.BindSession(lease.Session);
        }
        var surface = new CompanionServiceSurface(frame.SurfaceId, key, caller, broker, lease.GenerationRetirementToken, settings, callbacks);
        try
        {
            if (!sessions.ExecuteIfCurrent(lease, () =>
                {
                    lock (_gate)
                    {
                        token.ThrowIfCancellationRequested();
                        if (_opening.GetValueOrDefault(slot) != pending) throw Unavailable();
                        _opening.Remove(slot);
                        _active.Add(slot, surface);
                        _readers.GetValueOrDefault(slot.Connection)?.TrySetResult();
                    }
                    return true;
                })) throw CompanionBrowserAccess.Stale();
            surface.Arm(() => Remove(slot, surface));
        }
        catch
        {
            Remove(slot, surface);
            throw;
        }
    }

    private void Remove(Slot slot, CompanionServiceSurface surface)
    {
        lock (_gate)
            if (_active.GetValueOrDefault(slot) == surface) _active.Remove(slot);
        surface.Retire();
    }

    public void Dispose()
    {
        CompanionServiceSurface[] active;
        lock (_gate)
        {
            _disposed = true;
            _opening.Clear();
            active = _active.Values.ToArray();
            _active.Clear();
        }
        foreach (var surface in active) surface.Retire();
    }

    internal static RuntimeValidationException Invalid() => new("Invalid presentation service request.");
    internal static RuntimeUnavailableException Unavailable() => new("The presentation service session is unavailable.");
}
