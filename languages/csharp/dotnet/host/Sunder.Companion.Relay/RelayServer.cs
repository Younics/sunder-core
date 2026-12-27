using System.Net.WebSockets;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http.Features;
using static Sunder.Companions.CompanionRelayProtocol;

namespace Sunder.Companion.Relay;

// One pending outbound socket per route. Once matched it carries a single
// opaque duplex stream. The Host can immediately register a new waiting socket.
public sealed class RelayServer
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Slot> _waiting = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _capacity = new(512, 512);
    private readonly CancellationToken _stopping;
    private readonly string _origin = BrowserOrigin;

    private RelayServer(CancellationToken stopping) => _stopping = stopping;

    public static void Map(WebApplication app)
    {
        var server = new RelayServer(app.Lifetime.ApplicationStopping);
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(20),
            KeepAliveTimeout = TimeSpan.FromSeconds(15),
        });
        // Browsers can negotiate HTTP/2 extended CONNECT over the same origin.
        app.MapMethods("/{route}/{role}", [HttpMethods.Get, HttpMethods.Connect], server.HandleAsync);
    }

    private async Task HandleAsync(HttpContext context, string route, string role)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.IsHttps || !context.WebSockets.IsWebSocketRequest || !ValidRoute(route)
            || role is not (Listen or Connect) || context.Request.QueryString.HasValue
            || context.Features.Get<IHttpRequestFeature>()?.RawTarget != $"/{route}/{role}"
            || context.WebSockets.WebSocketRequestedProtocols is not [Protocol])
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (context.Request.Headers.TryGetValue("Origin", out var origin)
            && (role != Connect || origin.Count != 1 || origin[0] != _origin))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stopping);
        try
        {
            if (role == Connect) await ConnectAsync(context, route, lifetime.Token);
            else if (!_capacity.Wait(0)) context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            else
            {
                try { await ListenAsync(context, route, lifetime); }
                finally { _capacity.Release(); }
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or WebSocketException
            or InvalidDataException or ObjectDisposedException)
        {
            context.Abort();
        }
    }

    private sealed record Peer(WebSocket Socket, CancellationToken Token);

    private sealed class Slot
    {
        internal readonly TaskCompletionSource<Peer> JoinedPeer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private async Task ConnectAsync(HttpContext context, string route, CancellationToken token)
    {
        Slot? slot;
        lock (_gate) _waiting.Remove(route, out slot);
        if (slot is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync(Protocol);
            slot.JoinedPeer.SetResult(new(socket, token));
            // The listening handler owns both pumps. Keep the upgraded request
            // alive until it has stopped reading and writing this socket.
            await slot.Ended.Task;
        }
        finally { slot.JoinedPeer.TrySetCanceled(); }
    }

    private async Task ListenAsync(HttpContext context, string route, CancellationTokenSource lifetime)
    {
        using var socket = await context.WebSockets.AcceptWebSocketAsync(Protocol);
        lifetime.CancelAfter(TimeSpan.FromSeconds(10));
        var credential = new byte[CredentialBytes];
        try
        {
            if (await ReadAsync(socket, credential, lifetime.Token) != CredentialBytes || Route(credential) != route)
                throw new InvalidDataException("Invalid registration.");
        }
        finally { CryptographicOperations.ZeroMemory(credential); }

        var slot = new Slot();
        lock (_gate)
        {
            var count = _counts.GetValueOrDefault(route);
            if (count >= MaxSessions + MaxAdmissions + 1 || !_waiting.TryAdd(route, slot))
                throw new InvalidDataException("Route is busy.");
            _counts[route] = count + 1;
        }
        try
        {
            await SendAsync(socket, new byte[] { Ready }, lifetime.Token);
            lifetime.CancelAfter(TimeSpan.FromMinutes(5));
            var buffer = new byte[BlockBytes];
            var first = ReadAsync(socket, buffer, lifetime.Token);
            try
            {
                // Keep receiving PINGs and detect a dead listener before a dial.
                if (await Task.WhenAny(first, slot.JoinedPeer.Task) == first) return;
                var peer = await slot.JoinedPeer.Task;
                lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
                using var canceled = peer.Token.Register(lifetime.Cancel);
                await SendAsync(socket, new byte[] { Joined }, lifetime.Token);
                var outbound = PumpAsync(socket, peer.Socket, buffer, lifetime.Token, first);
                var inbound = PumpAsync(peer.Socket, socket, new byte[BlockBytes], lifetime.Token);
                await Task.WhenAny(outbound, inbound);
                await lifetime.CancelAsync();
                await Task.WhenAll(outbound, inbound);
            }
            finally
            {
                await lifetime.CancelAsync();
                await ((Task)first).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            lock (_gate)
            {
                if (_waiting.GetValueOrDefault(route) == slot) _waiting.Remove(route);
                if (--_counts[route] == 0) _counts.Remove(route);
            }
            slot.Ended.TrySetResult();
        }
    }

    private static async Task PumpAsync(WebSocket from, WebSocket to, byte[] buffer, CancellationToken token,
        Task<int>? first = null)
    {
        while (true)
        {
            var size = await (first ?? ReadAsync(from, buffer, token));
            first = null;
            // Await each write before allowing another block from this sender.
            await SendAsync(to, buffer.AsMemory(0, size), token);
        }
    }

    private static async Task<int> ReadAsync(WebSocket from, byte[] buffer, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        var length = 0;
        while (true)
        {
            var frame = await from.ReceiveAsync(buffer.AsMemory(length), deadline.Token);
            if (frame.MessageType != WebSocketMessageType.Binary || frame.Count == 0)
                throw new InvalidDataException("Expected a binary block.");
            length += frame.Count;
            if (frame.EndOfMessage) return length;
            if (length == buffer.Length) throw new InvalidDataException("Block too large.");
            if (frame.Count == length) deadline.CancelAfter(TimeSpan.FromSeconds(10));
        }
    }

    private static async Task SendAsync(WebSocket to, ReadOnlyMemory<byte> block, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await to.SendAsync(block, WebSocketMessageType.Binary, true, deadline.Token);
    }
}
