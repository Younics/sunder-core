using System.Security.Cryptography;
using Sunder.Companions;

namespace Sunder.Browser;

// This origin is disposable. It cannot reach the paired profile store, create
// enrollments, or use a saved ticket. Only this live document can retry after
// the Runtime starts. A new document must be launched by the owner again.
internal sealed class DesktopWorkspace : ICompanionConnections, ICompanionLayout
{
    private readonly int _port;
    private readonly CancellationTokenSource _startup = new();
    private Task<IRemoteSession?>? _opening;
    private (RememberedHost Host, CompanionKey Key)? _peer;
    private string? _layout;
    private Guid? _revision;
    private Task? _saving;

    internal DesktopWorkspace(int port, string launch)
    {
        _port = port;
        // Only authenticate, read preferences and check Runtime availability.
        // The shell claims the session before reading its menu or opening views.
        _opening = ConnectAsync(launch, null, _startup.Token);
    }

    internal async Task<IRemoteSession?> OpenAsync(string? launch, RememberedHost? expected, CancellationToken token)
    {
        if (launch is not null || expected is not null && _peer?.Host != expected) throw new InvalidDataException();
        if (_opening is not { } pending) return await ConnectAsync(null, null, token);
        _opening = null;
        using (_startup)
        using (token.Register(_startup.Cancel))
            return await pending;
    }

    internal async Task AbandonOpeningAsync()
    {
        if (_opening is not { } pending) return;
        _opening = null;
        using (_startup)
        {
            await _startup.CancelAsync();
            await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (pending.IsCompletedSuccessfully && pending.Result is { } session) await session.DisposeAsync();
        }
    }

    internal Task<IRemoteSession?> StartAsync(long generation, CancellationToken token)
        => ConnectAsync(null, generation, token);

    internal async Task ShowAsync(DesktopPanel panel, CancellationToken token)
    {
        if (_peer is not { } peer) throw new InvalidOperationException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var channel = await AuthenticateAsync(peer.Host.Profile.Host, peer.Key, null, timeout.Token);
        await DesktopRuntime.ShowAsync(channel, panel, timeout.Token);
    }

    private async Task<IRemoteSession?> ConnectAsync(string? launch, long? startAt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RememberedHost host;
        CompanionKey key;
        byte[]? ticket = null;
        if (launch is not null)
        {
            var target = CompanionHost.ParseDesktop(launch, out var selected, out var value);
            if (selected != _port || _peer is not null) throw new InvalidDataException();
            var seed = RandomNumberGenerator.GetBytes(32);
            try { key = new CompanionKey(seed); }
            finally { CryptographicOperations.ZeroMemory(seed); }
            host = new("This device", new(target, Guid.Empty), key.Fingerprint);
            ticket = Convert.FromHexString(value);
        }
        else if (_peer is { } peer) (host, key) = peer;
        else return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var channel = await AuthenticateAsync(host.Profile.Host, key, ticket, timeout.Token);
            try
            {
                if (ticket is not null)
                {
                    _peer = (host, key);
                    var stored = await DesktopPreferences.LoadAsync(channel, timeout.Token);
                    _revision = stored?.Revision;
                    _layout = stored?.Layout;
                }
                if (startAt.HasValue) timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var status = await DesktopRuntime.ConnectAsync(channel, startAt, timeout.Token);
                if (!status.Ready) throw new RemoteRuntimeOfflineException(status.StoppedAt);
                token.ThrowIfCancellationRequested();
                return new CompanionConnections.Session(host, new CompanionApplicationClient(channel));
            }
            catch { channel.Dispose(); throw; }
        }
        finally
        {
            if (ticket is not null) CryptographicOperations.ZeroMemory(ticket);
        }
    }

    private async Task<CompanionChannel> AuthenticateAsync(CompanionHost target, CompanionKey key, byte[]? ticket,
        CancellationToken token)
    {
        var socket = await CompanionRelaySocket.OpenDesktopAsync(_port, token);
        var channel = await CompanionChannel.ConnectAsync(socket, key, target.Fingerprint, token);
        try
        {
            var proof = CompanionLoopback.DesktopProof(target, ticket);
            try { await channel.WriteAsync(proof, token); }
            finally { CryptographicOperations.ZeroMemory(proof); }
            var received = await channel.ReadAsync(token, 16);
            if (received.Length != 16 || new Guid(received, true) != target.Id) throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            return channel;
        }
        catch { channel.Dispose(); throw; }
    }

    public string? Read(Guid device) => device == Guid.Empty ? _layout : null;
    public void Write(Guid device, string? text)
    {
        if (device != Guid.Empty || text is null) throw new InvalidOperationException();
        _layout = text;
    }

    // The dispatcher keeps the latest local edit while a save is in flight.
    // Only the acknowledged revision can be the basis for the next save.
    // A lost acknowledgement leaves the window in session-only mode.
    public Task FlushAsync()
        => _saving is { IsCompleted: false } pending ? pending : _saving = SaveLatestAsync();

    private async Task SaveLatestAsync()
    {
        if (_peer is not { } peer || _revision is null) throw new InvalidOperationException();
        try
        {
            while (_layout is { } text)
            {
                var update = new DesktopPreferences(_revision.Value, text);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var channel = await AuthenticateAsync(peer.Host.Profile.Host, peer.Key, null, timeout.Token);
                _revision = await update.SaveAsync(channel, timeout.Token);
                if (text == _layout) break;
            }
        }
        catch
        {
            _revision = null;
            throw;
        }
    }

    public void IconFailed() => Console.Error.WriteLine("Could not load a package view icon.");
    public Task<RememberedHost[]> ListAsync(CancellationToken token) => Task.FromResult(Array.Empty<RememberedHost>());
    public Task<bool> CheckReadyAsync(RememberedHost host, CancellationToken token) => Task.FromResult(false);
    public Task ForgetAsync(RememberedHost host, CancellationToken token) => throw new NotSupportedException();
    public Task<IRemoteSession> ConnectAsync(RememberedHost host, CancellationToken token) => throw new NotSupportedException();
    public Task<IRemoteSession> PairAsync(CompanionInvitation invitation, string hostName, string deviceName,
        Action<RememberedHost> staged, CancellationToken token) => throw new NotSupportedException();
}
