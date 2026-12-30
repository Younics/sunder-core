using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Sunder.Companions;
using Sunder.Host.Contracts;

namespace Sunder.Host.Supervisor;

// Created only after local opt-in. The owner methods have no remote wire opcodes.
internal sealed partial class CompanionAccess : IAsyncDisposable
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly object _gate = new();
    private readonly CompanionHost _host;
    private readonly CompanionKey _key;
    private readonly PairedDeviceStore _store;
    private readonly TimeProvider _clock;
    private readonly HashSet<CompanionSession> _sessions = [];
    private readonly CancellationTokenSource _stopping = new();
    private readonly byte[] _registration;
    private Task? _tunnel;
    private CompanionTunnel? _transport;
    private CancellationTokenSource? _relayStop;
    private volatile bool _relayReady;
    private PairedDevice[] _devices;
    private Window? _invitation;
    private int _connecting;
    private bool _closed;

    internal CompanionListener Listener { get; }
    internal bool Closed { get { lock (_gate) return _closed; } }

    internal CompanionAccess(string hostRoot, Guid hostId, CompanionKey key, string route, TimeProvider? clock = null,
        ReadOnlySpan<byte> registration = default, ICompanionKeyVault? vault = null, CompanionHub? hub = null)
    {
        _clock = clock ?? TimeProvider.System;
        _key = key;
        _host = new(hostId, key.Fingerprint, route);
        _vault = vault;
        _hub = hub ?? new CompanionHub();
        Listener = new(_host, _stopping.Token, (socket, token) => AcceptAsync(socket, token, synced: false));
        _store = new PairedDeviceStore(hostRoot, _host);
        try { _devices = _store.Load(); }
        catch
        {
            _store.Dispose();
            throw;
        }
        _registration = registration.ToArray();
    }

    internal void Start(CompanionTunnel tunnel)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_transport is not null) throw new InvalidOperationException("Companion transport is already running.");
            _transport = tunnel;
            StartRelay();
        }
    }

    // Called under _gate after loading or committing a Hub link. Opening
    // direct access neither registers a route nor contacts the relay.
    private void StartRelay()
    {
        if (_transport is not { } tunnel || _registration.Length == 0 || _store.Hub is null) return;
        _relayStop = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        var relay = new CompanionListener(_host, _relayStop.Token,
            (socket, token) => AcceptAsync(socket, token, synced: true));
        _tunnel = Task.Run(() => tunnel.RunAsync(relay, _registration, ready => _relayReady = ready));
    }

    internal PairedDevice[] Devices
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                return [.. _devices];
            }
        }
    }

    internal HostCompanionStatus Describe(Guid instanceId, Guid revision)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_invitation is { } window && Expired(window)) EndInvitation();
            // Claim() precedes durable staging. Never expose the provisional
            // identity until the companion has echoed the enrollment ID.
            var pending = _invitation is { Request.Task.IsCompletedSuccessfully: true } active ? active.Pending : null;
            return new(_host.Id, instanceId, revision, new(_host.Fingerprint, _host.Route),
                _devices.Select(d => new HostCompanionDevice(d.Id, d.Name, d.Fingerprint, d.PairedAt, d.ManagePackages)
                    { Synced = d.Synced, ManageStacks = d.ManageStacks, WorkerSettings = d.WorkerSettings }).ToArray(),
                _invitation?.Expires, pending)
                { RelayReady = _relayReady, HubName = _store.Hub?.Name, HubAccount = _store.Hub?.Account };
        }
    }

    internal (CompanionInvitation Invitation, Task<HostCompanionClaim> Request) Invite(string? direct = null)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_devices.Length >= PairedDeviceStore.Capacity) throw new InvalidOperationException("Device limit reached.");
            EndInvitation();
            Span<byte> secret = stackalloc byte[32];
            RandomNumberGenerator.Fill(secret);
            try
            {
                _invitation = new Window(SHA256.HashData(secret), _clock);
                _invitation.Timer = _clock.CreateTimer(ExpireInvitation, _invitation, Lifetime, Timeout.InfiniteTimeSpan);
                return (new CompanionInvitation(_host, secret, direct), _invitation.Request.Task);
            }
            finally { CryptographicOperations.ZeroMemory(secret); }
        }
    }

    internal void CancelInvitation()
    {
        lock (_gate) EndInvitation();
    }

    private void ExpireInvitation(object? window)
    {
        lock (_gate)
        {
            if (_invitation == window) EndInvitation();
        }
    }

    internal async Task<PairedDevice> ApproveAsync(HostCompanionClaim request, bool managePackages = false,
        bool manageStacks = false)
    {
        try
        {
            lock (_gate)
            {
                var window = CurrentWindow();
                if (!window.Request.Task.IsCompletedSuccessfully || window.Pending != request) throw Denied();
                var device = new PairedDevice(window.DeviceId, request.DeviceName, request.DeviceFingerprint, _clock.GetUtcNow(), managePackages)
                    { ManageStacks = manageStacks };
                Save([.. _devices, device], _store.Hub);
                window.Approved.SetResult(device.Id);
                EndInvitation();
                return device;
            }
        }
        catch when (_closed)
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal Task<bool> RevokeAsync(Guid deviceId)
        => ChangeDeviceAsync(deviceId, null);

    internal Task<bool> SetPackageManagementAsync(Guid deviceId, bool enabled)
        => ChangeDeviceAsync(deviceId, device => device with { ManagePackages = enabled });

    internal Task<bool> SetStackManagementAsync(Guid deviceId, bool enabled)
        => ChangeDeviceAsync(deviceId, device => device with { ManageStacks = enabled });

    internal Task<bool> SetWorkerSettingsAsync(Guid deviceId, string grants)
        => ChangeDeviceAsync(deviceId, device => device with { WorkerSettings = grants.Length == 0 ? null : grants });

    // Sessions capture an immutable grant at admission. Retire every session
    // for this enrollment under the same lock as the durable decision. A
    // reconnect must authenticate again before it can use the new grant.
    private async Task<bool> ChangeDeviceAsync(Guid deviceId, Func<PairedDevice, PairedDevice>? change)
    {
        CompanionSession[] retired;
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                if (_devices.SingleOrDefault(d => d.Id == deviceId) is not { } device) return false;
                var hub = _store.Hub;
                if (change is not null)
                {
                    var updated = change(device);
                    if (device == updated) return false;
                    Save(_devices.Select(d => d.Id == deviceId ? updated : d).ToArray(), hub);
                }
                else
                {
                    if (device.Synced && hub is not null) hub = hub with { Revoked = [.. hub.Revoked, deviceId] };
                    Save(_devices.Where(d => d.Id != deviceId).ToArray(), hub);
                }
                retired = _sessions.Where(s => s.Device.Id == deviceId).ToArray();
                foreach (var session in retired) _sessions.Remove(session);
            }
        }
        catch when (_closed)
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
        await RetireAsync(retired).ConfigureAwait(false);
        return true;
    }

    private void Save(PairedDevice[] next, HubRegistration? hub)
    {
        try { _store.Save(next, hub); }
        catch
        {
            // A failure after replacement leaves an uncertain durable outcome.
            // No lookup may use the old allowlist until an explicit reopen.
            _closed = true;
            throw;
        }
        _devices = next;
    }

    internal Task<CompanionSession> AcceptAsync(WebSocket socket, CancellationToken token)
        => AcceptAsync(socket, token, synced: null);

    private async Task<CompanionSession> AcceptAsync(WebSocket socket, CancellationToken token, bool? synced)
    {
        lock (_gate)
        {
            if (_closed || _connecting >= CompanionRelayProtocol.MaxAdmissions
                || _sessions.Count >= CompanionRelayProtocol.MaxSessions)
            {
                socket.Dispose();
                throw Denied();
            }
            _connecting++;
        }
        CompanionSession? session = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var channel = await CompanionChannel.AcceptAsync(socket, _key, deadline.Token).ConfigureAwait(false);
            // A caller with only a public route can authenticate its own new
            // key. Do not disclose the stable Host ID to such a caller.
            var host = await channel.ReadAsync(deadline.Token, 16).ConfigureAwait(false);
            if (host.Length != 16 || new Guid(host, bigEndian: true) != _host.Id) throw Denied();
            await channel.WriteAsync(host, deadline.Token).ConfigureAwait(false);
            var request = await channel.ReadAsync(deadline.Token, CompanionPairing.MaxRequestBytes).ConfigureAwait(false);
            Guid id;
            HubLease? lease = null;
            try
            {
                if (synced is { } required && required != (request is [CompanionPairing.Synced, ..])) throw Denied();
                if (request is [CompanionPairing.Resume, ..] && request.Length == 17)
                    id = new Guid(request.AsSpan(1), bigEndian: true);
                else if (request is [CompanionPairing.Synced, ..] && request.Length == 33)
                {
                    id = new Guid(request.AsSpan(1, 16), bigEndian: true);
                    var link = new Guid(request.AsSpan(17), bigEndian: true);
                    lease = await VerifyHubAsync(link, id, channel.PeerFingerprint, deadline.Token).ConfigureAwait(false);
                }
                else if (request is [CompanionPairing.Enroll, ..] && request.Length > 33)
                {
                    var window = Claim(channel.PeerFingerprint, request);
                    CryptographicOperations.ZeroMemory(request);
                    try
                    {
                        var proposal = window.DeviceId.ToByteArray(bigEndian: true);
                        await channel.WriteAsync(proposal, deadline.Token).ConfigureAwait(false);
                        var ready = await channel.ReadAsync(deadline.Token, proposal.Length).ConfigureAwait(false);
                        if (!ready.AsSpan().SequenceEqual(proposal)) throw Denied();
                        lock (_gate)
                        {
                            if (CurrentWindow() != window) throw Denied();
                            window.Request.SetResult(window.Pending!);
                        }
                        deadline.CancelAfter(Lifetime);
                        id = await window.Approved.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        lock (_gate)
                        {
                            if (_invitation == window) EndInvitation();
                        }
                    }
                }
                else throw Denied();
            }
            finally { CryptographicOperations.ZeroMemory(request); }

            lock (_gate)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (_closed || _sessions.Count >= CompanionRelayProtocol.MaxSessions) throw Denied();
                var device = _devices.SingleOrDefault(d => d.Id == id && d.Fingerprint == channel.PeerFingerprint);
                if (lease is not null) device = AdmitHub(lease, id, channel.PeerFingerprint, device);
                if (device is null || device.Synced != (lease is not null)) throw Denied();
                session = new CompanionSession(device, channel, EnsureActive, Detach);
                _sessions.Add(session);
                if (lease is not null) _leases.Add(session, lease);
            }
            if (lease is not null) _ = RenewHubAsync(session, lease);
            await session.WriteAsync(id.ToByteArray(bigEndian: true), deadline.Token).ConfigureAwait(false);
            session.EnsureActive();
            return session;
        }
        catch
        {
            if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
            else socket.Dispose();
            // A failed write during first admission closes this activation. Do
            // not join the tunnel here: the current handler belongs to it.
            if (Closed) _ = DisposeAsync().AsTask();
            throw;
        }
        finally { lock (_gate) _connecting--; }
    }

    private Window Claim(string fingerprint, byte[] request)
    {
        lock (_gate)
        {
            var window = CurrentWindow();
            if (window.Pending is not null) throw Denied();
            if (!CryptographicOperations.FixedTimeEquals(window.Digest, SHA256.HashData(request.AsSpan(1, 32))))
            {
                if (--window.Attempts == 0) EndInvitation();
                throw Denied();
            }
            string name;
            try { name = StrictUtf8.GetString(request.AsSpan(33)); }
            catch (DecoderFallbackException)
            {
                EndInvitation();
                throw Denied();
            }
            if (!CompanionPairing.ValidName(name) || fingerprint == _host.Fingerprint || _devices.Any(d => d.Fingerprint == fingerprint))
            {
                EndInvitation();
                throw Denied();
            }
            window.Pending = new HostCompanionClaim(Guid.NewGuid(), _host.Id, _host.Fingerprint, name, fingerprint);
            return window;
        }
    }

    private Window CurrentWindow()
    {
        if (_closed || _invitation is null) throw Denied();
        if (Expired(_invitation))
        {
            EndInvitation();
            throw Denied();
        }
        return _invitation;
    }

    private bool Expired(Window window)
        => _clock.GetElapsedTime(window.Started) >= Lifetime || _clock.GetUtcNow() >= window.Expires;

    private void EndInvitation()
    {
        _invitation?.Timer?.Dispose();
        _invitation?.Request.TrySetCanceled();
        _invitation?.Approved.TrySetCanceled();
        _invitation = null;
    }

    private sealed class Window(byte[] digest, TimeProvider clock)
    {
        internal readonly Guid DeviceId = Guid.NewGuid();
        internal readonly byte[] Digest = digest;
        internal readonly long Started = clock.GetTimestamp();
        internal readonly DateTimeOffset Expires = clock.GetUtcNow() + Lifetime;
        internal readonly TaskCompletionSource<HostCompanionClaim> Request = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<Guid> Approved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ITimer? Timer;
        internal HostCompanionClaim? Pending;
        internal int Attempts = 5;
    }

    private static UnauthorizedAccessException Denied() => new("Companion access denied.");

    internal void EnsureActive(CompanionSession session)
    {
        lock (_gate)
        {
            if (_closed || !_sessions.Contains(session) || session.Lifetime.IsCancellationRequested
                || session.Device.Synced && (!_leases.TryGetValue(session, out var lease) || !Current(lease))) throw Denied();
        }
    }

    internal void Detach(CompanionSession session)
    {
        lock (_gate)
        {
            _sessions.Remove(session);
            _leases.Remove(session);
        }
    }

    private static Task RetireAsync(CompanionSession[] sessions)
        => Task.WhenAll(sessions.Select(s => s.DisposeAsync().AsTask()));

    public async ValueTask DisposeAsync()
    {
        CompanionSession[] retired;
        lock (_gate)
        {
            _closed = true;
            EndInvitation();
            retired = [.. _sessions];
            _sessions.Clear();
            ClearHubCredential();
            _store.Dispose();
        }
        try
        {
            await Task.WhenAll(_stopping.CancelAsync(), RetireAsync(retired), _tunnel ?? Task.CompletedTask)
                .ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(_registration); }
    }
}

internal sealed class CompanionSession(PairedDevice device, CompanionChannel channel,
    Action<CompanionSession> ensureActive, Action<CompanionSession> detach)
    : IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    internal PairedDevice Device => device;
    internal CancellationToken Lifetime => _lifetime.Token;
    internal void LimitLifetime(TimeSpan remaining) => _lifetime.CancelAfter(remaining);
    internal void EnsureActive() => ensureActive(this);

    internal async Task<byte[]> ReadAsync(CancellationToken token)
    {
        EnsureActive();
        try
        {
            var frame = await channel.ReadAsync(token).ConfigureAwait(false);
            EnsureActive();
            return frame;
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal async Task WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken token)
    {
        EnsureActive();
        try
        {
            await channel.WriteAsync(frame, token).ConfigureAwait(false);
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        detach(this);
        channel.Dispose();
        return new ValueTask(_lifetime.CancelAsync());
    }
}
