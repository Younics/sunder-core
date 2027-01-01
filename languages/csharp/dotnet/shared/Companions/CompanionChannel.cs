using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Org.BouncyCastle.Tls;

namespace Sunder.Companions;

// One reader and one writer. WebSocket boundaries have no authority over
// record framing. Only authenticated TLS application bytes carry lengths.
internal sealed class CompanionChannel : IDisposable
{
    internal const int MaxFrameBytes = 16 * 1024;
    private readonly WebSocket _socket;
    private readonly TlsProtocol _tls;
    private readonly CompanionTls.Handshake _handshake = new();
    private readonly SemaphoreSlim _protocol = new(1);
    private readonly byte[] _input = new byte[MaxFrameBytes];
    private readonly byte[] _output = new byte[MaxFrameBytes];
    private int _reading;
    private int _writing;
    private int _closed;
    private volatile bool _rejected;

    private CompanionChannel(WebSocket socket, TlsProtocol tls)
    {
        _socket = socket;
        _tls = tls;
    }

    internal string PeerFingerprint => _handshake.Identity;
    internal bool Rejected => _rejected;

    // A fatal TLS alert (including a pin mismatch) is also an IOException.
    // Never treat it as an ordinary loss of transport.
    internal static bool IsRejection(Exception error) => error is InvalidDataException or TlsException
        or WebSocketException { WebSocketErrorCode: WebSocketError.InvalidMessageType or WebSocketError.UnsupportedProtocol }
        or HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }
        or System.Security.Authentication.AuthenticationException
        || error.InnerException is { } cause && IsRejection(cause);

    internal static Task<CompanionChannel> AcceptAsync(WebSocket socket, CompanionKey host, CancellationToken token)
        => new CompanionChannel(socket, new TlsServerProtocol()).OpenAsync(host, null, token);

    internal static Task<CompanionChannel> ConnectAsync(
        WebSocket socket, CompanionKey device, string expectedHost, CancellationToken token)
        => new CompanionChannel(socket, new TlsClientProtocol()).OpenAsync(device, pin => pin == expectedHost, token);

    // Match only previously saved public keys. The probe never loads a
    // device key, sends a Host ID or gives its caller an application channel.
    internal static async Task<string?> MatchAsync(WebSocket socket, IReadOnlySet<string> pins, CancellationToken token)
    {
        using var probe = new CompanionChannel(socket, new TlsClientProtocol());
        if (pins.Count == 0) return null;
        var seed = RandomNumberGenerator.GetBytes(32);
        var unknown = false;
        try
        {
            bool Known(string pin)
            {
                unknown = !pins.Contains(pin);
                return !unknown;
            }
            await probe.OpenAsync(new CompanionKey(seed), Known, token).ConfigureAwait(false);
            return probe.PeerFingerprint;
        }
        catch (IOException) when (unknown && !token.IsCancellationRequested) { return null; }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    private async Task<CompanionChannel> OpenAsync(CompanionKey key, Func<string, bool>? isPinned, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (_tls is TlsServerProtocol server)
                server.Accept(new CompanionTls.Host(key, _handshake));
            else
                ((TlsClientProtocol)_tls).Connect(new CompanionTls.Device(key, isPinned!, _handshake));

            await FlushAsync(deadline.Token).ConfigureAwait(false);
            var budget = 64 * 1024;
            while (!_tls.IsConnected)
            {
                var received = await ReceiveAsync(deadline.Token).ConfigureAwait(false);
                if ((budget -= received) < 0) throw new InvalidDataException("Companion handshake is too large.");
                await ProcessAsync(received, deadline.Token).ConfigureAwait(false);
            }
            if (PeerFingerprint == key.Fingerprint)
                throw new InvalidDataException("A companion must use a separate identity.");
            return this;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal async Task WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken token)
    {
        if (frame.Length is < 1 or > MaxFrameBytes) throw new ArgumentOutOfRangeException(nameof(frame));
        if (Interlocked.Exchange(ref _writing, 1) != 0) throw new InvalidOperationException("Concurrent companion write.");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            await _protocol.WaitAsync(deadline.Token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
                var data = new byte[2 + frame.Length];
                BinaryPrimitives.WriteUInt16BigEndian(data, (ushort)frame.Length);
                frame.Span.CopyTo(data.AsSpan(2));
                try { _tls.WriteApplicationData(data, 0, data.Length); }
                finally { CryptographicOperations.ZeroMemory(data); }
                await FlushAsync(deadline.Token).ConfigureAwait(false);
            }
            finally { _protocol.Release(); }
        }
        catch (Exception error)
        {
            if (IsRejection(error)) _rejected = true;
            Dispose();
            throw;
        }
        finally { Volatile.Write(ref _writing, 0); }
    }

    internal async Task<byte[]> ReadAsync(CancellationToken token, int maximum = MaxFrameBytes)
    {
        if (maximum is < 1 or > MaxFrameBytes) throw new ArgumentOutOfRangeException(nameof(maximum));
        if (Interlocked.Exchange(ref _reading, 1) != 0) throw new InvalidOperationException("Concurrent companion read.");
        try
        {
            var prefix = new byte[2];
            await FillAsync(prefix, token).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadUInt16BigEndian(prefix);
            if (length == 0 || length > maximum) throw new InvalidDataException("Invalid companion frame length.");
            var frame = new byte[length];
            await FillAsync(frame, token).ConfigureAwait(false);
            return frame;
        }
        catch (Exception error)
        {
            if (IsRejection(error)) _rejected = true;
            Dispose();
            throw;
        }
        finally { Volatile.Write(ref _reading, 0); }
    }

    private async Task FillAsync(byte[] buffer, CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            await _protocol.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
                offset += _tls.ReadInput(buffer, offset, buffer.Length - offset);
            }
            finally { _protocol.Release(); }
            if (offset == buffer.Length) break;

            // Never hold the protocol gate waiting for the opposite peer to write.
            var received = await ReceiveAsync(token).ConfigureAwait(false);
            await _protocol.WaitAsync(token).ConfigureAwait(false);
            try { await ProcessAsync(received, token).ConfigureAwait(false); }
            finally { _protocol.Release(); }
        }
    }

    private async Task<int> ReceiveAsync(CancellationToken token)
    {
        var result = await _socket.ReceiveAsync(_input.AsMemory(), token).ConfigureAwait(false);
        if (result.MessageType == WebSocketMessageType.Close && _socket.CloseStatus is not
            (WebSocketCloseStatus.ProtocolError or WebSocketCloseStatus.InvalidMessageType
            or WebSocketCloseStatus.InvalidPayloadData or WebSocketCloseStatus.PolicyViolation or WebSocketCloseStatus.MessageTooBig))
            throw new EndOfStreamException("The companion transport ended.");
        if (result.MessageType != WebSocketMessageType.Binary || result.Count == 0)
            throw new InvalidDataException("Invalid companion transport message.");
        return result.Count;
    }

    private async Task ProcessAsync(int count, CancellationToken token)
    {
        _tls.OfferInput(_input, 0, count);
        if (_tls.IsClosed) throw new EndOfStreamException("The companion channel closed.");
        if (_tls.GetAvailableOutputBytes() == 0) return;
        // A post-handshake reply also runs while holding the protocol gate.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await FlushAsync(deadline.Token).ConfigureAwait(false);
    }

    private async Task FlushAsync(CancellationToken token)
    {
        while (_tls.GetAvailableOutputBytes() > 0)
        {
            var count = _tls.ReadOutput(_output, 0, _output.Length);
            await _socket.SendAsync(_output.AsMemory(0, count), WebSocketMessageType.Binary, true, token)
                .ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0) _socket.Dispose();
    }
}
