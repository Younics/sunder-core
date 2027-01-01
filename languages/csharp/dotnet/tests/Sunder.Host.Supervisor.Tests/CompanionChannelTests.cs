using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Sunder.Companions;
using Xunit;

namespace Sunder.Host.Supervisor.Tests;

public sealed class CompanionChannelTests
{
    [Fact]
    public async Task InnerTls_ProvesBothKeysAndProtectsFramesAcrossAnUntrustedRelay()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        var hostKey = new CompanionKey(RandomNumberGenerator.GetBytes(32));
        var deviceKey = new CompanionKey(RandomNumberGenerator.GetBytes(32));
        using var host = await CompanionTestLink.OpenAsync(token);
        using var device = await CompanionTestLink.OpenAsync(token);
        var server = CompanionChannel.AcceptAsync(host.End, hostKey, token);
        var client = CompanionChannel.ConnectAsync(device.End, deviceKey, hostKey.Fingerprint, token);

        // TLS 1.3 full handshake: ClientHello, server flight, client authentication.
        await ForwardAsync(device.Relay, host.Relay, token);
        await ForwardAsync(host.Relay, device.Relay, token);
        await ForwardAsync(device.Relay, host.Relay, token);
        using var app = await client;
        using var supervisor = await server;
        Assert.Equal(hostKey.Fingerprint, app.PeerFingerprint);
        Assert.Equal(deviceKey.Fingerprint, supervisor.PeerFingerprint);

        var secret = RandomNumberGenerator.GetBytes(32);
        var reading = supervisor.ReadAsync(token);
        await app.WriteAsync(secret, token);
        var encrypted = await ForwardAsync(device.Relay, host.Relay, token);
        Assert.Equal(-1, encrypted.AsSpan().IndexOf(secret));
        Assert.Equal(secret, await reading);

        // A duplicated ciphertext must end this session before another dispatch.
        await host.Relay.SendAsync(encrypted.AsMemory(), WebSocketMessageType.Binary, true, token);
        await Assert.ThrowsAnyAsync<IOException>(() => supervisor.ReadAsync(token));
        Assert.True(supervisor.Rejected);
        Assert.Equal(WebSocketState.Closed, host.End.State);
    }

    [Fact]
    public async Task InnerTls_SubstitutedHostCannotCompletePairing()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var host = new CompanionKey(RandomNumberGenerator.GetBytes(32));
        var other = new CompanionKey(RandomNumberGenerator.GetBytes(32));
        var device = new CompanionKey(RandomNumberGenerator.GetBytes(32));
        using var wire = await CompanionTestLink.OpenAsync(token);
        var server = CompanionChannel.AcceptAsync(wire.Relay, other, token);
        var error = await Assert.ThrowsAnyAsync<IOException>(() =>
            CompanionChannel.ConnectAsync(wire.End, device, host.Fingerprint, token));
        Assert.True(CompanionChannel.IsRejection(error));
        await Assert.ThrowsAsync<WebSocketException>(() => server);
    }

    [Fact]
    public async Task InnerTls_CancelledAndNonBinaryHandshakesReleaseTheirSockets()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var host = new CompanionKey(RandomNumberGenerator.GetBytes(32));
        using var stalled = await CompanionTestLink.OpenAsync(token);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        var waiting = CompanionChannel.AcceptAsync(stalled.End, host, stopping.Token);
        Assert.False(waiting.IsCompleted);
        stopping.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.NotEqual(WebSocketState.Open, stalled.End.State);

        using var bad = await CompanionTestLink.OpenAsync(token);
        var accepting = CompanionChannel.AcceptAsync(bad.End, host, token);
        await bad.Relay.SendAsync("unexpected"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, token);
        await Assert.ThrowsAsync<InvalidDataException>(() => accepting);
        Assert.NotEqual(WebSocketState.Open, bad.End.State);
    }

    [Fact]
    public async Task InnerTls_HandlesFullDuplexFramesSpanningRecordsAndBoundsTheAuthenticatedLength()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var host = new CompanionKey(RandomNumberGenerator.GetBytes(32));
        var device = new CompanionKey(RandomNumberGenerator.GetBytes(32));
        using var wire = await CompanionTestLink.OpenAsync(token);
        var server = CompanionChannel.AcceptAsync(wire.Relay, host, token);
        using var client = await CompanionChannel.ConnectAsync(wire.End, device, host.Fingerprint, token);
        using var supervisor = await server;
        var request = RandomNumberGenerator.GetBytes(CompanionChannel.MaxFrameBytes);
        var response = RandomNumberGenerator.GetBytes(CompanionChannel.MaxFrameBytes);
        var first = client.ReadAsync(token);
        var second = supervisor.ReadAsync(token);
        await Task.WhenAll(client.WriteAsync(request, token), supervisor.WriteAsync(response, token));
        Assert.Equal(request, await second);
        Assert.Equal(response, await first);
        await client.WriteAsync(request, token);
        await Assert.ThrowsAsync<InvalidDataException>(() => supervisor.ReadAsync(token, 256));
    }

    private static async Task<byte[]> ForwardAsync(WebSocket source, WebSocket target, CancellationToken token)
    {
        var data = new byte[CompanionChannel.MaxFrameBytes];
        var count = 0;
        ValueWebSocketReceiveResult result;
        do
        {
            result = await source.ReceiveAsync(data.AsMemory(count), token);
            Assert.Equal(WebSocketMessageType.Binary, result.MessageType);
            count += result.Count;
        } while (!result.EndOfMessage);
        // A relay is free to change the WebSocket message boundaries.
        await target.SendAsync(data.AsMemory(0, 3), WebSocketMessageType.Binary, true, token);
        await target.SendAsync(data.AsMemory(3, count - 3), WebSocketMessageType.Binary, true, token);
        return data[..count];
    }
}

internal sealed class CompanionTestLink : IDisposable
{
    private readonly TcpClient _end;
    private readonly TcpClient _relay;

    private CompanionTestLink(TcpClient relay, TcpClient end)
    {
        _end = end;
        _relay = relay;
        End = WebSocket.CreateFromStream(_end.GetStream(), false, null, Timeout.InfiniteTimeSpan);
        Relay = WebSocket.CreateFromStream(_relay.GetStream(), true, null, Timeout.InfiniteTimeSpan);
    }

    internal WebSocket End { get; }
    internal WebSocket Relay { get; }

    internal static async Task<CompanionTestLink> OpenAsync(CancellationToken token)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        try
        {
            await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
            var connection = await listener.AcceptTcpClientAsync(token);
            connection.NoDelay = true;
            return new CompanionTestLink(connection, client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        End.Dispose();
        Relay.Dispose();
        _end.Dispose();
        _relay.Dispose();
    }
}
