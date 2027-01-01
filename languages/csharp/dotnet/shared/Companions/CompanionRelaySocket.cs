using System.Net.WebSockets;
using System.Runtime.Versioning;

namespace Sunder.Companions;

internal static class CompanionRelaySocket
{
    internal static async Task<WebSocket> ConnectAsync(CompanionHost host, CancellationToken token,
        Func<Uri, CancellationToken, Task<WebSocket>>? open = null)
    {
        host.Validate();
        var endpoint = CompanionRelayProtocol.Endpoint(host.Route, CompanionRelayProtocol.Connect);
        open ??= OpenAsync;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        // Simultaneous dials can arrive while the Host replaces its waiting
        // socket. Retry only the upgrade, before any pairing or application data.
        for (var attempt = 0; ; attempt++)
        {
            deadline.Token.ThrowIfCancellationRequested();
            try { return await open(endpoint, deadline.Token).ConfigureAwait(false); }
            catch (WebSocketException error) when (attempt < 3 && !CompanionChannel.IsRejection(error))
            {
                await Task.Delay(Random.Shared.Next(150, 301) << attempt, deadline.Token).ConfigureAwait(false);
            }
        }
    }

    internal static Task<WebSocket> OpenAsync(Uri address, CancellationToken token)
        => OpenAsync(address, null, token);

    internal static Task<WebSocket> OpenAsync(Uri address, HttpMessageInvoker? transport, CancellationToken token)
        => OpenAsync(address, transport, CompanionRelayProtocol.Protocol, token);

    internal static Task<WebSocket> OpenLocalAsync(CancellationToken token)
        => OpenAsync(CompanionLoopback.Endpoint, null, CompanionLoopback.Protocol, token);

    internal static Task<WebSocket> OpenWorkspaceAsync(CancellationToken token)
        => OpenAsync(CompanionLoopback.WorkspaceEndpoint, null, CompanionLoopback.WorkspaceProtocol, token);

    internal static Task<WebSocket> OpenDesktopAsync(int port, CancellationToken token)
        => OpenAsync(CompanionLoopback.DesktopEndpoint(port), null, CompanionLoopback.DesktopProtocol, token);

    internal static async Task<WebSocket> OpenDirectAsync(string? addresses, CancellationToken token,
        Func<Uri, CancellationToken, Task<WebSocket>>? open = null)
    {
        var targets = CompanionDirect.Parse(addresses);
        for (var i = 0; ; i++)
        {
            token.ThrowIfCancellationRequested();
            var endpoint = new UriBuilder("ws", targets[i].ToString(), CompanionDirect.Port, CompanionDirect.Path).Uri;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(i + 1 == targets.Length ? 12 : 3));
            try
            {
                if (open is not null) return await open(endpoint, timeout.Token).ConfigureAwait(false);
                return await OpenAsync(endpoint, OperatingSystem.IsBrowser() ? null : Native.Direct,
                    CompanionDirect.Protocol, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (i + 1 < targets.Length && !token.IsCancellationRequested && !CompanionChannel.IsRejection(error)
                && error is WebSocketException or OperationCanceledException or HttpRequestException) { }
        }
    }

    private static async Task<WebSocket> OpenAsync(Uri address, HttpMessageInvoker? transport, string protocol, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.AddSubProtocol(protocol);
            if (OperatingSystem.IsBrowser())
            {
                await socket.ConnectAsync(address, timeout.Token).ConfigureAwait(false);
            }
            else
            {
                socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(15);
                await socket.ConnectAsync(address, transport ?? Native.Transport, timeout.Token).ConfigureAwait(false);
            }
            if (socket.SubProtocol != protocol)
                throw new InvalidDataException("Unsupported companion protocol.");
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    [UnsupportedOSPlatform("browser")]
    private static class Native
    {
        internal static readonly HttpMessageInvoker Direct = new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
        });
        internal static readonly HttpMessageInvoker Transport = new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
        });
    }
}

// A Browser can ask for one fixed destination. Neither a saved profile nor
// an invitation can supply an address, port, path or query for this connection.
internal static class CompanionLoopback
{
    internal const string Path = "/companion/v1/local";
    internal const string Protocol = "sunder-companion-local-v1";
    internal static readonly Uri Endpoint = new("ws://127.0.0.1:5275" + Path);
    internal const string WorkspacePath = "/companion/v1/workspace";
    internal const string WorkspaceProtocol = "sunder-workspace-v1";
    internal static readonly Uri WorkspaceEndpoint = new("ws://127.0.0.1:5275" + WorkspacePath);
    internal const string DesktopPath = "/companion/v1/desktop";
    internal const string DesktopProtocol = "sunder-desktop-v1";
    internal static Uri DesktopEndpoint(int port)
        => new UriBuilder(CompanionHost.DesktopOrigin(port)) { Scheme = "ws", Path = DesktopPath }.Uri;

    internal static byte[] DesktopProof(CompanionHost host, byte[]? ticket)
        => [ticket is null ? (byte)4 : (byte)3, .. host.Id.ToByteArray(true), .. Convert.FromHexString(host.Route), .. ticket ?? []];
}

internal static class CompanionPresence
{
    internal const byte Probe = 0x10;

    internal static async Task<bool> RuntimeReadyAsync(CompanionChannel channel, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await channel.WriteAsync(new byte[] { Probe }, timeout.Token).ConfigureAwait(false);
        var reply = await channel.ReadAsync(timeout.Token, 2).ConfigureAwait(false);
        if (reply is [Probe, 0 or 1]) return reply[1] == 1;
        channel.Dispose();
        throw new InvalidDataException("Invalid companion presence response.");
    }
}
