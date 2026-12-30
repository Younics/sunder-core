using System.Net.WebSockets;
using System.Security.Cryptography;
using Sunder.Companions;

namespace Sunder.Host.Supervisor;

// Loopback is machine-wide. A browser must also prove a launch by the
// authenticated local owner. This authority ends with the Supervisor and
// neither opens the remote vault nor creates a paired-device record.
internal sealed class BrowserWorkspace : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly CompanionKey _key;
    private readonly CancellationTokenSource _stop = new();
    private readonly HashSet<CompanionSession> _sessions = [];
    private byte[]? _ticketHash;
    private long _issued;
    private string? _browser;
    internal CompanionListener Listener { get; }

    internal BrowserWorkspace(Guid hostId, Guid instance, TimeProvider clock)
    {
        _clock = clock;
        var seed = RandomNumberGenerator.GetBytes(32);
        try { _key = new CompanionKey(seed); }
        finally { CryptographicOperations.ZeroMemory(seed); }
        Listener = new(new(hostId, _key.Fingerprint, instance.ToString("N")), _stop.Token, AcceptAsync);
    }

    internal string Launch()
    {
        lock (_gate)
        {
            _stop.Token.ThrowIfCancellationRequested();
            var host = Listener.Host;
            Span<byte> ticket = stackalloc byte[32];
            RandomNumberGenerator.Fill(ticket);
            try
            {
                _issued = _clock.GetTimestamp();
                _ticketHash = SHA256.HashData(ticket);
                return $"{CompanionHost.WorkspacePrefix}{host.Id:N}.{host.Route}.{host.Fingerprint}.{Convert.ToHexStringLower(ticket)}";
            }
            finally { CryptographicOperations.ZeroMemory(ticket); }
        }
    }

    private async Task<CompanionSession> AcceptAsync(WebSocket socket, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var channel = await CompanionChannel.AcceptAsync(socket, _key, timeout.Token).ConfigureAwait(false);
        CompanionSession? session = null;
        try
        {
            var proof = await channel.ReadAsync(timeout.Token, 33).ConfigureAwait(false);
            CompanionSession[] retired = [];
            try
            {
                lock (_gate)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    if (proof is [1, ..] && proof.Length == 33)
                    {
                        if (_ticketHash is null || _clock.GetElapsedTime(_issued) >= TimeSpan.FromMinutes(2)
                            || !CryptographicOperations.FixedTimeEquals(_ticketHash, SHA256.HashData(proof.AsSpan(1))))
                            throw new UnauthorizedAccessException();
                        _ticketHash = null;
                        _browser = channel.PeerFingerprint;
                        retired = [.. _sessions];
                        _sessions.Clear();
                    }
                    else if (proof is not [2] || _browser != channel.PeerFingerprint
                        || _sessions.Count >= CompanionRelayProtocol.MaxAdmissions) throw new UnauthorizedAccessException();
                    var permissions = new PairedDevice(Guid.Empty, "This device", channel.PeerFingerprint, _clock.GetUtcNow());
                    session = new(permissions, channel, EnsureActive, Detach);
                    _sessions.Add(session);
                }
            }
            finally { CryptographicOperations.ZeroMemory(proof); }
            foreach (var old in retired) await old.DisposeAsync().ConfigureAwait(false);
            await session.WriteAsync(Listener.Host.Id.ToByteArray(true), timeout.Token).ConfigureAwait(false);
            return session;
        }
        catch
        {
            if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
            else channel.Dispose();
            throw;
        }
    }

    private void EnsureActive(CompanionSession session)
    {
        lock (_gate)
            if (_stop.IsCancellationRequested || !_sessions.Contains(session) || session.Lifetime.IsCancellationRequested)
                throw new UnauthorizedAccessException();
    }

    private void Detach(CompanionSession session)
    {
        lock (_gate) _sessions.Remove(session);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        CompanionSession[] sessions;
        lock (_gate)
        {
            _browser = null;
            _ticketHash = null;
            sessions = [.. _sessions];
            _sessions.Clear();
        }
        foreach (var session in sessions) await session.DisposeAsync().ConfigureAwait(false);
    }
}
