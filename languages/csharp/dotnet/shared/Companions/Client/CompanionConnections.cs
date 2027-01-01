using System.Net.WebSockets;
using Sunder.Runtime.Contracts;

namespace Sunder.Companions;

// A staged profile can still be awaiting approval or already revoked. Only
// authenticating both peers and checking readiness grants an application session.
internal sealed record RememberedHost(string Name, CompanionProfile Profile, string DeviceFingerprint)
{
    internal const int Capacity = 32;
    internal bool Workspace => Profile.DeviceId == Guid.Empty;

    // Both grants can exist locally. Use Tunnel for synced Hosts until the
    // user removes the synced key; never fail over to a different authority.
    internal static IEnumerable<RememberedHost> Preferred(RememberedHost[] all)
        => all.Where(h => h.Profile.Direct is null || !all.Any(p => p.Profile.LinkId.HasValue && p.Profile.Host == h.Profile.Host));
}

internal interface ICompanionProfiles
{
    Task<RememberedHost[]> ListAsync(CancellationToken token);
    // The native store can also contain profiles for a different relay.
    Task<int> VerifySyncedAsync(RememberedHost[] expected, CancellationToken token);
    Task AddSyncedAsync(RememberedHost[] expected, IReadOnlyList<(RememberedHost Host, byte[] Seed)> additions,
        CancellationToken token);
    Task ForgetAsync(RememberedHost host, CancellationToken token);
    Task<(CompanionProfile Profile, CompanionChannel Channel)> PairAsync(WebSocket socket,
        CompanionInvitation invitation, string hostName, string deviceName, Action<RememberedHost>? staged, CancellationToken token);
    Task<CompanionChannel> ReconnectAsync(WebSocket socket, RememberedHost selected, CancellationToken token);
}

internal interface ICompanionAssetStore
{
    const int MaxEntries = 2048;
    const int MaxBytes = 256 * 1024 * 1024;

    Task<byte[]?> ReadAsync(RememberedHost host, string digest, int size, CancellationToken token);
    Task SaveAsync(RememberedHost host, string digest, byte[] data, CancellationToken token);
}

// Group disk lookups without changing the range window or giving persistent
// storage any authority over file names, digests or the current projection.
internal interface ICompanionAssetBatchStore : ICompanionAssetStore
{
    Task<ICompanionAssetBatch> ReadBatchAsync(RememberedHost host, RuntimeBrowserFile[] files, CancellationToken token);
}

// Only files actually claimed by the transfer need a managed copy. Releasing
// the group drops any unread data, including on cancellation or priority yield.
internal interface ICompanionAssetBatch : IDisposable
{
    byte[]? Take(RuntimeBrowserFile file);
}

internal interface ICompanionConnections
{
    ICompanionAssetStore? Assets => null;
    Task<RememberedHost[]> ListAsync(CancellationToken token);
    Task<bool> CheckReadyAsync(RememberedHost host, CancellationToken token);
    Task ForgetAsync(RememberedHost host, CancellationToken token);
    Task<IRemoteSession> PairAsync(CompanionInvitation invitation, string hostName, string deviceName,
        Action<RememberedHost> staged, CancellationToken token);
    Task<IRemoteSession> ConnectAsync(RememberedHost host, CancellationToken token);
}

// This preference belongs to a specific saved enrollment. It does not
// change the authenticated profile, its key, or the Host's address.
internal interface ICompanionRoutePreferences
{
    bool IsLocal(RememberedHost host);
    Task SetLocalAsync(RememberedHost host, bool local);
}

internal interface ICompanionLoopback : ICompanionConnections, ICompanionRoutePreferences
{
    Task<RememberedHost?> FindLocalAsync(IReadOnlyList<RememberedHost> saved, CancellationToken token);
}

internal interface IRemoteSession : IAsyncDisposable
{
    RememberedHost Host { get; }
    CancellationToken ConnectionClosed { get; }
    bool Rejected { get; }
    bool CanPrepare { get; }
    int DownloadWindow => 1;
    bool? ZlibRanges { get; set; }
    Task<RuntimeShellNavigationSnapshot> ReadAsync(CancellationToken token);
    Task<RuntimeShellNavigationSnapshot> WaitAsync(RuntimeShellNavigationSnapshot after, CancellationToken token);
    Task<RuntimeShellNavigationCommit> UpdateAsync(RuntimeShellNavigationUpdate update, CancellationToken token);
    Task<RuntimeCompanionPackagePage> ReadPackagesAsync(Guid instance, int page, CancellationToken token);
    Task<RuntimeCompanionPackagePage> WaitPackagesAsync(RuntimeCompanionPackagePage after, CancellationToken token);
    Task<RuntimeCompanionMenuPage> ReadMenuAsync(RuntimeCompanionMenuRequest request, CancellationToken token);
    Task<RuntimeCompanionManagementResult> ManageAsync(RuntimeCompanionManagementRequest request, CancellationToken token);
    Task<RuntimeBrowserPage> ReadBrowserPageAsync(RuntimeBrowserPageRequest request, CancellationToken token);
    Task<RuntimeBrowserChunk> ReadBrowserChunkAsync(RuntimeBrowserChunkRequest request, CancellationToken token);
    Task<RuntimeBrowserServiceFrame> ExchangeAsync(RuntimeBrowserServiceFrame request, CancellationToken token);
}

internal sealed class RemoteRuntimeOfflineException(long? stoppedAt = null) : IOException
{
    internal long? StoppedAt => stoppedAt;
}

// No local Runtime transport, bearer credentials, lifecycle or package callers
// cross this boundary. Only an admitted channel can provide the remote session.
internal sealed class CompanionConnections(ICompanionProfiles profiles,
    Func<Uri, CancellationToken, Task<WebSocket>>? open = null,
    Func<CancellationToken, Task<WebSocket>>? loopback = null) : ICompanionLoopback
{
    public ICompanionAssetStore? Assets => profiles as ICompanionAssetStore;
    public Task<RememberedHost[]> ListAsync(CancellationToken token) => profiles.ListAsync(token);

    public Task ForgetAsync(RememberedHost host, CancellationToken token) => profiles.ForgetAsync(host, token);

    public async Task<IRemoteSession> PairAsync(CompanionInvitation invitation, string hostName, string deviceName,
        Action<RememberedHost> staged, CancellationToken token)
    {
        var socket = await (loopback is null ? CompanionRelaySocket.OpenDirectAsync(invitation.Direct, token, open)
            : loopback(token)).ConfigureAwait(false);
        RememberedHost? pending = null;
        var result = await profiles.PairAsync(socket, invitation, hostName, deviceName, host =>
        {
            pending = host;
            staged(host);
        }, token).ConfigureAwait(false);
        if (pending?.Profile != result.Profile)
        {
            result.Channel.Dispose();
            throw new InvalidDataException("Missing staged device.");
        }
        return await AdmitAsync(pending, result.Channel, token).ConfigureAwait(false);
    }

    public async Task<IRemoteSession> ConnectAsync(RememberedHost host, CancellationToken token)
    {
        var channel = await OpenSavedAsync(host, token).ConfigureAwait(false);
        return await AdmitAsync(host, channel, token).ConfigureAwait(false);
    }

    // Authenticate both ends before reporting availability. Do not create an
    // application client or read navigation or package state for a status check.
    public async Task<bool> CheckReadyAsync(RememberedHost host, CancellationToken token)
    {
        using var channel = await OpenSavedAsync(host, token).ConfigureAwait(false);
        return await CompanionPresence.RuntimeReadyAsync(channel, token).ConfigureAwait(false);
    }

    private async Task<CompanionChannel> OpenSavedAsync(RememberedHost host, CancellationToken token)
    {
        if (!(await ListAsync(token).ConfigureAwait(false)).Contains(host)) throw new InvalidDataException("Unknown Host.");
        var socket = await DialAsync(host.Profile, token).ConfigureAwait(false);
        return await profiles.ReconnectAsync(socket, host, token).ConfigureAwait(false);
    }

    private Task<WebSocket> DialAsync(CompanionProfile profile, CancellationToken token)
    {
        if (profile.LinkId.HasValue)
        {
            if (profile.LinkId == Guid.Empty || profile.Direct is not null || loopback is not null)
                throw new InvalidDataException();
            return CompanionRelaySocket.ConnectAsync(profile.Host, token, open);
        }
        return loopback is null ? CompanionRelaySocket.OpenDirectAsync(profile.Direct, token, open) : loopback(token);
    }

    public bool IsLocal(RememberedHost host)
        => loopback is not null && profiles is ICompanionRoutePreferences routes && routes.IsLocal(host);

    public Task SetLocalAsync(RememberedHost host, bool local)
        => loopback is not null && profiles is ICompanionRoutePreferences routes
            ? routes.SetLocalAsync(host, local) : throw new InvalidOperationException();

    public async Task<RememberedHost?> FindLocalAsync(IReadOnlyList<RememberedHost> saved, CancellationToken token)
    {
        if (loopback is null || saved.Count > RememberedHost.Capacity) throw new InvalidOperationException();
        var pins = saved.Select(h => h.Profile.Host.Fingerprint).ToHashSet(StringComparer.Ordinal);
        using var socket = await loopback(token).ConfigureAwait(false);
        var match = await CompanionChannel.MatchAsync(socket, pins, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return saved.SingleOrDefault(h => h.Profile.Host.Fingerprint == match);
    }

    private async Task<IRemoteSession> AdmitAsync(RememberedHost host, CompanionChannel channel, CancellationToken token)
    {
        try
        {
            if (!await CompanionPresence.RuntimeReadyAsync(channel, token).ConfigureAwait(false))
                throw new RemoteRuntimeOfflineException();
            if (!(await ListAsync(token).ConfigureAwait(false)).Contains(host))
                throw new InvalidDataException("Host changed during admission.");
            token.ThrowIfCancellationRequested();
            return new Session(host, new CompanionApplicationClient(channel));
        }
        catch { channel.Dispose(); throw; }
    }

    internal sealed class Session(RememberedHost host, CompanionApplicationClient client) : IRemoteSession
    {
        // Keep the original four-call schedule until the authenticated
        // Supervisor and Runtime both acknowledge independent preparation.
        private readonly SemaphoreSlim _short = new(1, 1);
        // Two observers follow navigation and the catalog. A legacy peer uses
        // the fourth slot for shared service reads. Once reads are independent,
        // inventory discovery can use that slot without delaying an edit or a
        // live view's authorization check during a Registry acquisition.
        private readonly SemaphoreSlim _fourth = new(1, 1);
        private bool? _preload;
        public bool CanPrepare => _preload == true;
        public int DownloadWindow => CanPrepare ? CompanionMessage.MaxChunks : 1;
        public bool? ZlibRanges { get; set; }
        private Task<T> SendAsync<T>(Func<Task<T>> send, CancellationToken token)
            => SendAsync(_short, send, token);

        private static async Task<T> SendAsync<T>(SemaphoreSlim gate, Func<Task<T>> send, CancellationToken token)
        {
            await gate.WaitAsync(token);
            try { return await send(); }
            finally { gate.Release(); }
        }

        public RememberedHost Host => host;
        public CancellationToken ConnectionClosed => client.Lifetime;
        public bool Rejected => client.Rejected;
        public Task<RuntimeShellNavigationSnapshot> ReadAsync(CancellationToken token)
            => SendAsync(() => client.ReadNavigationAsync(token), token);
        public Task<RuntimeShellNavigationSnapshot> WaitAsync(RuntimeShellNavigationSnapshot after, CancellationToken token)
            => client.WaitNavigationAsync(after, token);
        public Task<RuntimeShellNavigationCommit> UpdateAsync(RuntimeShellNavigationUpdate update, CancellationToken token)
            => SendAsync(() => client.UpdateNavigationAsync(update, token), token);
        public Task<RuntimeCompanionPackagePage> ReadPackagesAsync(Guid instance, int page, CancellationToken token)
            => SendAsync(() => client.ReadPackagesAsync(instance, page, token), token);
        public Task<RuntimeCompanionPackagePage> WaitPackagesAsync(RuntimeCompanionPackagePage after, CancellationToken token)
            => client.WaitPackagesAsync(after, token);
        public Task<RuntimeCompanionMenuPage> ReadMenuAsync(RuntimeCompanionMenuRequest request, CancellationToken token)
            => SendAsync(async () =>
            {
                var page = await client.ReadMenuAsync(request, token);
                // Older Hosts have just enough callers for the visible panes
                // and a settings editor. Don't fill those slots with idle UIs.
                if (page.Items.Any(item => item.View is not null))
                    _preload ??= await client.SupportsPreloadingAsync(token);
                return page;
            }, token);
        public Task<RuntimeCompanionManagementResult> ManageAsync(RuntimeCompanionManagementRequest request, CancellationToken token)
            => SendAsync(() => client.ManageAsync(request, token), token);
        public Task<RuntimeBrowserPage> ReadBrowserPageAsync(RuntimeBrowserPageRequest request, CancellationToken token)
        {
            Task<RuntimeBrowserPage> ReadAsync() => client.ReadBrowserPageAsync(request, token);
            if (CanPrepare)
                return request.ProjectionIdentity is null || request.Page > 0
                    ? SendAsync(_fourth, ReadAsync, token)
                    : SendWithSpareCapacityAsync(ReadAsync, token);

            return SendAsync(async () =>
            {
                // Packages can also be opened while the menu is still loading.
                _preload ??= await client.SupportsPreloadingAsync(token);
                return await ReadAsync();
            }, token);
        }
        public Task<RuntimeBrowserChunk> ReadBrowserChunkAsync(RuntimeBrowserChunkRequest request, CancellationToken token)
            => CanPrepare ? client.ReadBrowserChunkAsync(request, token)
                : SendAsync(() => client.ReadBrowserChunkAsync(request, token), token);
        public Task<RuntimeBrowserServiceFrame> ExchangeAsync(RuntimeBrowserServiceFrame request, CancellationToken token)
        {
            if (CanPrepare && request.Kind == "take") return client.ExchangeAsync(request with { Kind = "observe" }, token);
            if (CanPrepare && request.Kind == "submit")
                return SendWithSpareCapacityAsync(() => client.ExchangeAsync(request, token), token);
            return SendAsync(request.Kind == "take" ? _fourth : _short, () => client.ExchangeAsync(request, token), token);
        }

        private async Task<T> SendWithSpareCapacityAsync<T>(Func<Task<T>> send, CancellationToken token)
        {
            // An access check or a service submission can borrow the inventory
            // slot, but must never queue behind a Registry acquisition. Each
            // surface still awaits its own acknowledgement before sending more.
            if (!await _fourth.WaitAsync(0, token))
                return await SendAsync(send, token);
            try { return await send(); }
            finally { _fourth.Release(); }
        }

        public ValueTask DisposeAsync() => client.DisposeAsync();
    }
}
