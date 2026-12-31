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
    private readonly TaskCompletionSource? _idle;
    private readonly TaskCompletionSource<bool>? _authenticated;
    private readonly ITimer? _timeout;
    private long _lastDetach;
    private static readonly TimeSpan LaunchLifetime = TimeSpan.FromMinutes(2);
    internal CompanionListener Listener { get; }
    internal Task Idle => _idle!.Task;
    internal Task<bool> Authenticated => _authenticated!.Task;

    internal BrowserWorkspace(Guid hostId, Guid instance, TimeProvider clock, bool desktop = false)
    {
        _clock = clock;
        var seed = RandomNumberGenerator.GetBytes(32);
        try { _key = new CompanionKey(seed); }
        finally { CryptographicOperations.ZeroMemory(seed); }
        Listener = new(new(hostId, _key.Fingerprint, instance.ToString("N")), _stop.Token, AcceptAsync);
        if (desktop)
        {
            _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _authenticated = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _timeout = clock.CreateTimer(_ => CheckIdle(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    internal string Launch(int? desktopPort = null)
    {
        lock (_gate)
        {
            _stop.Token.ThrowIfCancellationRequested();
            if (desktopPort.HasValue != (_idle is not null)) throw new InvalidOperationException();
            var prefix = desktopPort is { } port
                ? CompanionHost.DesktopOrigin(port) + CompanionHost.DesktopMarker : CompanionHost.WorkspacePrefix;
            var host = Listener.Host;
            Span<byte> ticket = stackalloc byte[32];
            RandomNumberGenerator.Fill(ticket);
            try
            {
                _issued = _clock.GetTimestamp();
                _ticketHash = SHA256.HashData(ticket);
                StartIdleTimer();
                return $"{prefix}{host.Id:N}.{host.Route}.{host.Fingerprint}.{Convert.ToHexStringLower(ticket)}";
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
            var desktop = _idle is not null;
            var proof = await channel.ReadAsync(timeout.Token, desktop ? 65 : 33).ConfigureAwait(false);
            CompanionSession[] retired = [];
            try
            {
                lock (_gate)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    // A delayed timer callback must never extend resume authority.
                    if (desktop && (_idle!.Task.IsCompleted || _sessions.Count == 0 &&
                        _clock.GetElapsedTime(_lastDetach) >= LaunchLifetime || proof.Length < 33 ||
                        !proof.AsSpan(1, 32).SequenceEqual(CompanionLoopback.DesktopProof(Listener.Host, null).AsSpan(1))))
                        throw new UnauthorizedAccessException();
                    if (desktop ? proof is [3, ..] && proof.Length == 65 : proof is [1, ..] && proof.Length == 33)
                    {
                        if (_ticketHash is null || _clock.GetElapsedTime(_issued) >= LaunchLifetime
                            || !CryptographicOperations.FixedTimeEquals(_ticketHash, SHA256.HashData(proof.AsSpan(^32))))
                            throw new UnauthorizedAccessException();
                        _ticketHash = null;
                        _browser = channel.PeerFingerprint;
                        retired = [.. _sessions];
                        _sessions.Clear();
                    }
                    else if ((desktop ? proof[0] != 4 || proof.Length != 33 : proof is not [2]) || _browser != channel.PeerFingerprint
                        || _sessions.Count >= CompanionRelayProtocol.MaxAdmissions) throw new UnauthorizedAccessException();
                    var permissions = new PairedDevice(Guid.Empty, "This device", channel.PeerFingerprint, _clock.GetUtcNow());
                    session = new(permissions, channel, EnsureActive, Detach);
                    _sessions.Add(session);
                    _timeout?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
            }
            finally { CryptographicOperations.ZeroMemory(proof); }
            foreach (var old in retired) await old.DisposeAsync().ConfigureAwait(false);
            await session.WriteAsync(Listener.Host.Id.ToByteArray(true), timeout.Token).ConfigureAwait(false);
            _authenticated?.TrySetResult(true);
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
        lock (_gate)
            if (_sessions.Remove(session) && _sessions.Count == 0 && !_stop.IsCancellationRequested)
                StartIdleTimer();
    }

    // Neither HTTP traffic nor unsuccessful upgrades can extend this lease.
    private void StartIdleTimer()
    {
        _lastDetach = _clock.GetTimestamp();
        _timeout?.Change(LaunchLifetime, Timeout.InfiniteTimeSpan);
    }

    private void CheckIdle()
    {
        lock (_gate)
        {
            if (_sessions.Count != 0 || _stop.IsCancellationRequested) return;
            var remaining = LaunchLifetime - _clock.GetElapsedTime(_lastDetach);
            if (remaining > TimeSpan.Zero) _timeout!.Change(remaining, Timeout.InfiniteTimeSpan);
            else _idle!.TrySetResult();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        CompanionSession[] sessions;
        lock (_gate)
        {
            _timeout?.Dispose();
            _idle?.TrySetResult();
            _authenticated?.TrySetResult(false);
            _browser = null;
            _ticketHash = null;
            sessions = [.. _sessions];
            _sessions.Clear();
        }
        foreach (var session in sessions) await session.DisposeAsync().ConfigureAwait(false);
    }
}
