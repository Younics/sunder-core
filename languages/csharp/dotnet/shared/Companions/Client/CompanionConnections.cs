using System.Net.WebSockets;
using Sunder.Runtime.Contracts;

namespace Sunder.Companions;

// A staged profile can still be awaiting approval or already revoked. Only
// authenticating both peers and checking readiness grants an application session.
internal sealed record RememberedHost(string Name, CompanionProfile Profile, string DeviceFingerprint)
{
    internal const int Capacity = 32;
}

internal interface ICompanionProfiles
{
    Task<RememberedHost[]> ListAsync(CancellationToken token);
    Task ForgetAsync(RememberedHost host, CancellationToken token);
    Task<(CompanionProfile Profile, CompanionChannel Channel)> PairAsync(WebSocket socket,
        CompanionInvitation invitation, string hostName, string deviceName, Action<RememberedHost>? staged, CancellationToken token);
    Task<CompanionChannel> ReconnectAsync(WebSocket socket, RememberedHost selected, CancellationToken token);
}

internal interface ICompanionConnections
{
    Task<RememberedHost[]> ListAsync(CancellationToken token);
    Task ForgetAsync(RememberedHost host, CancellationToken token);
    Task<IRemoteSession> PairAsync(CompanionInvitation invitation, string hostName, string deviceName,
        Action<RememberedHost> staged, CancellationToken token);
    Task<IRemoteSession> ConnectAsync(RememberedHost host, CancellationToken token);
}

internal interface IRemoteSession : IAsyncDisposable
{
    RememberedHost Host { get; }
    Task<RuntimeShellNavigationSnapshot> ReadAsync(CancellationToken token);
    Task<RuntimeShellNavigationSnapshot> WaitAsync(RuntimeShellNavigationSnapshot after, CancellationToken token);
    Task<RuntimeShellNavigationCommit> UpdateAsync(RuntimeShellNavigationUpdate update, CancellationToken token);
    Task<RuntimeCompanionPackagePage> ReadPackagesAsync(Guid instance, int page, CancellationToken token);
    Task<RuntimeCompanionPackagePage> WaitPackagesAsync(RuntimeCompanionPackagePage after, CancellationToken token);
    Task<RuntimeBrowserPage> ReadBrowserPageAsync(RuntimeBrowserPageRequest request, CancellationToken token);
    Task<RuntimeBrowserChunk> ReadBrowserChunkAsync(RuntimeBrowserChunkRequest request, CancellationToken token);
}

internal sealed class RemoteRuntimeOfflineException : IOException;

// No local Runtime transport, bearer credentials, lifecycle or package callers
// cross this boundary. Only an admitted channel can provide the remote session.
internal sealed class CompanionConnections(ICompanionProfiles profiles,
    Func<Uri, CancellationToken, Task<WebSocket>>? open = null) : ICompanionConnections
{
    public Task<RememberedHost[]> ListAsync(CancellationToken token) => profiles.ListAsync(token);

    public Task ForgetAsync(RememberedHost host, CancellationToken token) => profiles.ForgetAsync(host, token);

    public async Task<IRemoteSession> PairAsync(CompanionInvitation invitation, string hostName, string deviceName,
        Action<RememberedHost> staged, CancellationToken token)
    {
        var socket = await CompanionRelaySocket.ConnectAsync(invitation.Host, token, open).ConfigureAwait(false);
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
        if (!(await ListAsync(token).ConfigureAwait(false)).Contains(host)) throw new InvalidDataException("Unknown Host.");
        var socket = await CompanionRelaySocket.ConnectAsync(host.Profile.Host, token, open).ConfigureAwait(false);
        var channel = await profiles.ReconnectAsync(socket, host, token).ConfigureAwait(false);
        return await AdmitAsync(host, channel, token).ConfigureAwait(false);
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

    private sealed class Session(RememberedHost host, CompanionApplicationClient client) : IRemoteSession
    {
        public RememberedHost Host => host;
        public Task<RuntimeShellNavigationSnapshot> ReadAsync(CancellationToken token)
            => client.ReadNavigationAsync(token);
        public Task<RuntimeShellNavigationSnapshot> WaitAsync(RuntimeShellNavigationSnapshot after, CancellationToken token)
            => client.WaitNavigationAsync(after, token);
        public Task<RuntimeShellNavigationCommit> UpdateAsync(RuntimeShellNavigationUpdate update, CancellationToken token)
            => client.UpdateNavigationAsync(update, token);
        public Task<RuntimeCompanionPackagePage> ReadPackagesAsync(Guid instance, int page, CancellationToken token)
            => client.ReadPackagesAsync(instance, page, token);
        public Task<RuntimeCompanionPackagePage> WaitPackagesAsync(RuntimeCompanionPackagePage after, CancellationToken token)
            => client.WaitPackagesAsync(after, token);
        public Task<RuntimeBrowserPage> ReadBrowserPageAsync(RuntimeBrowserPageRequest request, CancellationToken token)
            => client.ReadBrowserPageAsync(request, token);
        public Task<RuntimeBrowserChunk> ReadBrowserChunkAsync(RuntimeBrowserChunkRequest request, CancellationToken token)
            => client.ReadBrowserChunkAsync(request, token);
        public ValueTask DisposeAsync() => client.DisposeAsync();
    }
}
