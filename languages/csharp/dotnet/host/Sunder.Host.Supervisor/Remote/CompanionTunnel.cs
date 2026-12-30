using System.Net.WebSockets;
using Sunder.Companions;
using static Sunder.Companions.CompanionRelayProtocol;

namespace Sunder.Host.Supervisor;

// A registration owns exactly one socket. Matching it consumes the registration,
// but the connected pair lives independently of subsequent registrations.
internal sealed class CompanionTunnel(Func<bool> runtimeReady,
    Func<Uri, CancellationToken, Task<WebSocket>>? connect = null, Action<string>? reportFailure = null,
    IRuntimeWorkerConnectionSource? workers = null)
{
    private readonly Func<Uri, CancellationToken, Task<WebSocket>> _connect = connect ?? CompanionRelaySocket.OpenAsync;

    internal async Task RunAsync(CompanionListener listener, ReadOnlyMemory<byte> credential, Action<bool> ready)
    {
        var address = Endpoint(listener.Host.Route, Listen);
        var token = listener.Lifetime;
        var serving = new List<Task>();
        var failures = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                // CompanionAccess also enforces the split between 8 concurrent
                // admissions and 64 admitted sessions, including other transports.
                serving.RemoveAll(t => t.IsCompleted);
                if (serving.Count >= MaxAdmissions + MaxSessions)
                {
                    await Task.WhenAny(serving).WaitAsync(token).ConfigureAwait(false);
                    continue;
                }
                WebSocket? socket = null;
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(20));
                    socket = await _connect(address, deadline.Token).ConfigureAwait(false);
                    await socket.SendAsync(credential, WebSocketMessageType.Binary, true, deadline.Token).ConfigureAwait(false);
                    await ExpectAsync(socket, Ready, deadline.Token).ConfigureAwait(false);
                    var since = TimeProvider.System.GetTimestamp();
                    ready(true);
                    deadline.CancelAfter(TimeSpan.FromMinutes(6));
                    try { await ExpectAsync(socket, Joined, deadline.Token).ConfigureAwait(false); }
                    finally
                    {
                        ready(false);
                        if (TimeProvider.System.GetElapsedTime(since) >= TimeSpan.FromSeconds(30)) failures = 0;
                    }
                    token.ThrowIfCancellationRequested();
                    serving.Add(ServeAsync(listener, socket, token));
                    socket = null;
                    failures = 0;
                }
                catch (Exception error) when (TransportError(error))
                {
                    socket?.Dispose();
                    socket = null;
                    if (token.IsCancellationRequested) break;
                    failures = Math.Min(failures + 1, 7);
                    var upper = Math.Min(30_000, 500 << (failures - 1));
                    await Task.Delay(Random.Shared.Next(upper / 2, upper + 1), token).ConfigureAwait(false);
                }
                finally { socket?.Dispose(); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            ready(false);
            await Task.WhenAll(serving).ConfigureAwait(false);
        }
    }

    private static async Task ExpectAsync(WebSocket socket, byte value, CancellationToken token)
    {
        var buffer = new byte[1];
        var block = await socket.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
        if (block is not { Count: 1, EndOfMessage: true, MessageType: WebSocketMessageType.Binary } || buffer[0] != value)
            throw new InvalidDataException("Unexpected relay response.");
    }

    internal async Task ServeAsync(CompanionListener listener, WebSocket socket, CancellationToken admission)
    {
        try
        {
            using (socket)
            {
                await using var session = await listener.AcceptAsync(socket, admission).ConfigureAwait(false);
                while (true)
                {
                    var request = await session.ReadAsync(session.Lifetime).ConfigureAwait(false);
                    if (request is not [CompanionPresence.Probe])
                    {
                        if (workers is not null)
                            await new CompanionApplicationServer(session, workers).RunAsync(request).ConfigureAwait(false);
                        return;
                    }
                    session.EnsureActive();
                    var ready = runtimeReady();
                    await session.WriteAsync(new byte[] { CompanionPresence.Probe, ready ? (byte)1 : (byte)0 },
                        session.Lifetime).ConfigureAwait(false);
                }
            }
        }
        catch (Exception error) when (TransportError(error) || error is UnauthorizedAccessException) { }
        catch (Exception error)
        {
            // Keep a failed handler local to its stream. Diagnostics must never
            // include peer input, request URLs, stack traces or credentials.
            reportFailure?.Invoke(error.GetType().Name);
        }
    }

    private static bool TransportError(Exception error)
        => error is OperationCanceledException or WebSocketException or HttpRequestException or TimeoutException
            or IOException or InvalidDataException or ObjectDisposedException;
}
