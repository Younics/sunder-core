using System.Net.WebSockets;
using Sunder.Runtime.Contracts;

namespace Sunder.Companions;

internal interface IDesktopCompanions
{
    Task<RememberedHost[]> ListAsync(CancellationToken token);
    Task ForgetAsync(RememberedHost host, CancellationToken token);
    Task<IRemoteDesktop> PairAsync(CompanionInvitation invitation, string hostName, string deviceName,
        Action<RememberedHost> staged, CancellationToken token);
    Task<IRemoteDesktop> ConnectAsync(RememberedHost host, CancellationToken token);
}

internal interface IRemoteDesktop : IAsyncDisposable
{
    RememberedHost Host { get; }
    Task<RuntimeShellNavigationSnapshot> ReadAsync(CancellationToken token);
    Task<RuntimeShellNavigationSnapshot> WaitAsync(RuntimeShellNavigationSnapshot after, CancellationToken token);
    Task<RuntimeShellNavigationCommit> UpdateAsync(RuntimeShellNavigationUpdate update, CancellationToken token);
}

internal sealed class RemoteRuntimeOfflineException : IOException;

// No local Runtime transport, bearer credentials, lifecycle or package callers
// cross this boundary. Only an admitted channel can provide the remote session.
internal sealed class DesktopCompanions(NativeCompanionProfiles profiles,
    Func<Uri, CancellationToken, Task<WebSocket>>? open = null) : IDesktopCompanions
{
    public Task<RememberedHost[]> ListAsync(CancellationToken token) => Task.Run(profiles.List, token);

    public Task ForgetAsync(RememberedHost host, CancellationToken token) => Task.Run(() => profiles.Forget(host), token);

    public async Task<IRemoteDesktop> PairAsync(CompanionInvitation invitation, string hostName, string deviceName,
        Action<RememberedHost> staged, CancellationToken token)
    {
        var socket = await CompanionRelaySocket.ConnectAsync(invitation.Host, token, open).ConfigureAwait(false);
        RememberedHost? pending = null;
        var result = await profiles.PairAsync(socket, invitation, hostName, deviceName, host =>
        {
            pending = host;
            staged(host);
        }, token).ConfigureAwait(false);
        return await AdmitAsync(pending!, result.Channel, token).ConfigureAwait(false);
    }

    public async Task<IRemoteDesktop> ConnectAsync(RememberedHost host, CancellationToken token)
    {
        if (!(await ListAsync(token).ConfigureAwait(false)).Contains(host)) throw CompanionKeyVault.Invalid();
        var socket = await CompanionRelaySocket.ConnectAsync(host.Profile.Host, token, open).ConfigureAwait(false);
        var channel = await profiles.ReconnectAsync(socket, host, token).ConfigureAwait(false);
        return await AdmitAsync(host, channel, token).ConfigureAwait(false);
    }

    private static async Task<IRemoteDesktop> AdmitAsync(RememberedHost host, CompanionChannel channel, CancellationToken token)
    {
        try
        {
            if (!await CompanionPresence.RuntimeReadyAsync(channel, token).ConfigureAwait(false))
                throw new RemoteRuntimeOfflineException();
            token.ThrowIfCancellationRequested();
            return new RemoteDesktop(host, new CompanionApplicationClient(channel));
        }
        catch { channel.Dispose(); throw; }
    }

    private sealed class RemoteDesktop(RememberedHost host, CompanionApplicationClient client) : IRemoteDesktop
    {
        public RememberedHost Host => host;
        public Task<RuntimeShellNavigationSnapshot> ReadAsync(CancellationToken token)
            => client.ReadNavigationAsync(token);
        public Task<RuntimeShellNavigationSnapshot> WaitAsync(RuntimeShellNavigationSnapshot after, CancellationToken token)
            => client.WaitNavigationAsync(after, token);
        public Task<RuntimeShellNavigationCommit> UpdateAsync(RuntimeShellNavigationUpdate update, CancellationToken token)
            => client.UpdateNavigationAsync(update, token);
        public ValueTask DisposeAsync() => client.DisposeAsync();
    }
}
