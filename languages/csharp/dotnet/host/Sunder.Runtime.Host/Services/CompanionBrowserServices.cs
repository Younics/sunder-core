using Sunder.Companions;
using Sunder.Package.Format;
using Sunder.Runtime.Contracts;

namespace Sunder.Runtime.Host.Services;

// A Runtime management token alone cannot mint a companion caller. The
// Supervisor must be the peer on the same-user pipe or Unix domain socket.
internal sealed class CompanionServicePeer(int pid)
{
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
    CompanionBrowserDelivery delivery, CompanionBrowserAccess access, PackageSessionState sessions,
    RuntimeRpcBroker broker, RuntimeRpcPolicyOptions limits) : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, CompanionServiceSurface> _active = [];
    private readonly Dictionary<Guid, Opening> _opening = [];
    private bool _disposed;

    internal int OpeningCount { get { lock (_gate) return _opening.Count; } }

    private sealed class Opening(Guid id)
    {
        internal Guid Id => id;
    }

    internal async Task<RuntimeBrowserServiceFrame> ExchangeAsync(RuntimeBrowserServiceRequest request, CancellationToken token)
    {
        var (connection, frame) = request;
        if (connection == Guid.Empty || frame is null) throw Invalid();
        // Only the Supervisor emits retire, even if the companion vanished
        // without sending a close. It cannot address another connection.
        var retire = frame.Kind == "retire" && frame.SurfaceId == Guid.Empty && frame.Call == 0
            && frame.Data.IsEmpty && frame.Presentation is null && frame.ViewId is null;
        if (!retire && !CompanionBrowserRules.Valid(frame)) throw Invalid();
        var ack = new RuntimeBrowserServiceFrame(frame.SurfaceId, "ack", frame.Call, default);
        if (retire || frame.Kind == "close")
        {
            CompanionServiceSurface? closing;
            lock (_gate)
            {
                if (_opening.TryGetValue(connection, out var pending) && (retire || pending.Id == frame.SurfaceId))
                    _opening.Remove(connection);
                if (!_active.TryGetValue(connection, out closing) || !retire && closing.Id != frame.SurfaceId) return ack;
                _active.Remove(connection);
            }
            closing.Retire();
            return ack;
        }
        if (frame.Kind == "open")
        {
            // Reserve before the first await. Closing an opening view must
            // invalidate that attempt even when the same ID is reused later.
            var pending = new Opening(frame.SurfaceId);
            lock (_gate)
            {
                if (_disposed || _active.Count + _opening.Count >= Math.Min(32, limits.MaxAppCallerSessions)
                    || _active.ContainsKey(connection) || !_opening.TryAdd(connection, pending)) throw Unavailable();
            }
            try { await OpenAsync(connection, frame, pending, token); }
            finally
            {
                lock (_gate)
                    if (_opening.GetValueOrDefault(connection) == pending) _opening.Remove(connection);
            }
            return ack;
        }

        CompanionServiceSurface surface;
        lock (_gate)
            if (!_active.TryGetValue(connection, out surface!) || surface.Id != frame.SurfaceId) throw Unavailable();
        try
        {
            await access.RequireAsync(surface.Key, token);
            surface.Touch();
            if (frame.Kind != "take")
            {
                surface.Accept(frame);
                return ack;
            }
            var reply = await surface.TakeAsync(token);
            await access.RequireAsync(surface.Key, token);
            surface.Lifetime.ThrowIfCancellationRequested();
            return reply;
        }
        catch
        {
            // A lost acknowledgement leaves the result uncertain. Retire the
            // surface instead of replaying the last operation on another one.
            Remove(connection, surface);
            throw;
        }
    }

    private async Task OpenAsync(Guid connection, RuntimeBrowserServiceFrame frame, Opening pending, CancellationToken token)
    {
        var presentation = frame.Presentation!;
        var key = presentation.Key;
        await delivery.RequireViewAsync(presentation, frame.ViewId!, token);
        using var lease = sessions.AcquireLease();
        if (lease.Generation != key.SessionGeneration
            || !lease.Session.TryGetPackageSource(key.PackageId, out var source)
            || source is not { Kind: PackageSourceKind.Installed, ContentIndex: { } index, Manifest: { } manifest }
            || source.ContentIdentity != key.SourceContentIdentity || manifest.Version != key.Version
            || !SunderPackageTargetResolver.TryResolveTarget(manifest, BrowserPresentationSource.Target, out var target)
            || target?.RequiredHostCapabilities is not { } capabilities)
            throw Unavailable();

        var settings = CompanionPackageSettings.CanOpen(source, target, frame.ViewId!)
            ? new CompanionPackageSettings(sessions, key) : null;
        var rpc = capabilities.Contains(SunderPackageFormat.RpcV1Capability, StringComparer.Ordinal);
        if (!rpc && settings is null) throw Unavailable();

        // This caller never enters the native App session table. Its identity,
        // activation and contract uses come exclusively from the active source.
        RuntimeRpcAppCallerSession? caller = null;
        var contracts = rpc ? await RuntimeRpcPackageMetadata.LoadContractsAsync(source, token) : null;
        await access.RequireAsync(key, token);
        if (contracts is not null)
        {
            caller = new RuntimeRpcAppCallerSession(source, key.PackageId, key.Version,
                RuntimeRpcPackageMetadata.GetManifestSha256(index),
                (manifest.UsesContracts ?? []).Where(use => use?.Role == SunderPackageFormat.AppHostRole)
                    .Select(use => use!).ToArray(), contracts, key.SessionGeneration, Guid.NewGuid())
            {
                SessionId = "companion_" + Guid.NewGuid().ToString("N"),
                PinGeneration = true,
            };
            caller.BindSession(lease.Session);
        }
        var surface = new CompanionServiceSurface(frame.SurfaceId, key, caller, broker, lease.GenerationRetirementToken, settings);
        try
        {
            if (!sessions.ExecuteIfCurrent(lease, () =>
                {
                    lock (_gate)
                    {
                        token.ThrowIfCancellationRequested();
                        if (_opening.GetValueOrDefault(connection) != pending) throw Unavailable();
                        _opening.Remove(connection);
                        _active.Add(connection, surface);
                    }
                    return true;
                })) throw CompanionBrowserAccess.Stale();
            surface.Arm(() => Remove(connection, surface));
        }
        catch
        {
            Remove(connection, surface);
            throw;
        }
    }

    private void Remove(Guid connection, CompanionServiceSurface surface)
    {
        lock (_gate)
            if (_active.GetValueOrDefault(connection) == surface) _active.Remove(connection);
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
