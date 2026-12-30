using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace Sunder.Companions;

internal sealed partial class NativeCompanionProfiles(string appRoot, ICompanionKeyVault vault) : ICompanionProfiles, ICompanionAssetStore
{
    private const int Capacity = RememberedHost.Capacity;

    internal NativeCompanionProfiles(string appRoot) : this(appRoot, CompanionKeyVault.Native()) { }

    public Task<RememberedHost[]> ListAsync(CancellationToken token) => Task.Run(List, token);
    public Task ForgetAsync(RememberedHost host, CancellationToken token) => Task.Run(() => Forget(host), token);

    internal RememberedHost[] List()
    {
        using var file = new CompanionStateFile(appRoot, "profiles");
        return Read(file).Where(e => e.RelayOrigin == CompanionOrigin.Current).Select(e => e.Selection).ToArray();
    }

    private static Entry[] RequireCurrent(CompanionStateFile file, RememberedHost[] expected)
    {
        var entries = Read(file);
        if (!entries.Where(e => e.RelayOrigin == CompanionOrigin.Current).Select(e => e.Selection).SequenceEqual(expected))
            throw CompanionKeyVault.Invalid();
        return entries;
    }

    public Task<RememberedHost[]> ConfirmedGuestsAsync(RememberedHost[] expected, CancellationToken token) => Task.Run(() =>
    {
        using var file = new CompanionStateFile(appRoot, "profiles");
        return RequireCurrent(file, expected)
            .Where(e => e.RelayOrigin == CompanionOrigin.Current && e.LinkId is null && e.Confirmed)
            .Select(e => e.Selection).ToArray();
    }, token);

    public Task<int> VerifySyncedAsync(RememberedHost[] expected, CancellationToken token) => Task.Run(() =>
    {
        using var file = new CompanionStateFile(appRoot, "profiles");
        var entries = RequireCurrent(file, expected);
        foreach (var saved in expected.Where(h => h.Profile.LinkId.HasValue))
        {
            token.ThrowIfCancellationRequested();
            CompanionKeyVault.Open(vault, Account(saved), Find(entries, saved).Envelope, saved.DeviceFingerprint);
        }
        file.VerifyCurrent();
        return Capacity - entries.Length;
    }, token);

    // Prepare every new key before publishing the directory. Roll back only
    // our new vault entries and only while replacement is known not to have run.
    public Task AddSyncedAsync(RememberedHost[] expected, IReadOnlyList<(RememberedHost Host, byte[] Seed)> additions,
        CancellationToken token) => Task.Run(() =>
    {
        using var file = new CompanionStateFile(appRoot, "profiles");
        var entries = RequireCurrent(file, expected).ToList();
        if (additions.Count == 0) return;
        if (entries.Count + additions.Count > Capacity) throw CompanionKeyVault.Invalid();
        var before = file.Contents;
        var accounts = new List<string>();
        try
        {
            foreach (var (host, seed) in additions)
            {
                var profile = host.Profile;
                if (profile.LinkId is null || !CompanionHost.ValidName(host.Name)
                    || new CompanionKey(seed).Fingerprint != host.DeviceFingerprint
                    || entries.Any(e => e.DeviceFingerprint == host.DeviceFingerprint || e.DeviceId == profile.DeviceId
                        || e.RelayOrigin == CompanionOrigin.Current && e.Host.Id == profile.Host.Id))
                    throw CompanionKeyVault.Invalid();
                var account = Account(host);
                var envelope = CompanionKeyVault.StoreVerified(vault, account, seed, token);
                accounts.Add(account);
                entries.Add(new(host.Name, profile.Host, profile.DeviceId, host.DeviceFingerprint,
                    envelope, CompanionOrigin.Current, profile.LinkId));
            }
            token.ThrowIfCancellationRequested();
            file.Commit(Serialize(entries.ToArray()));
        }
        catch
        {
            if (ReferenceEquals(before, file.Contents))
                foreach (var account in accounts)
                    try { vault.Delete(account); }
                    catch (Exception e) when (e is IOException or CryptographicException or UnauthorizedAccessException) { }
            throw;
        }
    }, token);

    internal Task<(CompanionProfile Profile, CompanionChannel Channel)> PairAsync(WebSocket socket,
        CompanionInvitation invitation, string hostName, string deviceName, CancellationToken token)
        => PairAsync(socket, invitation, hostName, deviceName, null, token);

    public async Task<(CompanionProfile Profile, CompanionChannel Channel)> PairAsync(WebSocket socket,
        CompanionInvitation invitation, string hostName, string deviceName, Action<RememberedHost>? staged, CancellationToken token)
    {
        var seed = RandomNumberGenerator.GetBytes(32);
        try
        {
            token.ThrowIfCancellationRequested();
            if (!CompanionPairing.ValidName(hostName)) throw new ArgumentException("Invalid Host name.", nameof(hostName));
            CheckNew(await Task.Run(List, token).ConfigureAwait(false), invitation.Host.Id);
            token.ThrowIfCancellationRequested();
            var key = new CompanionKey(seed);
            var result = await CompanionPairing.PairAsync(socket, key, invitation, deviceName, (proposal, stagingToken) =>
            {
                var selected = new RememberedHost(hostName, proposal, key.Fingerprint);
                Stage(selected, seed, stagingToken);
                CryptographicOperations.ZeroMemory(seed);
                staged?.Invoke(selected);
                return Task.CompletedTask;
            }, token).ConfigureAwait(false);
            CheckAdmission(result.Channel, new RememberedHost(hostName, result.Profile, key.Fingerprint), token);
            return result;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    private static void CheckNew(RememberedHost[] hosts, Guid hostId)
    {
        if (hosts.Any(h => h.Profile.Host.Id == hostId))
            throw new InvalidOperationException("This Host is already remembered. Reconnect or forget the previous pairing.");
        if (hosts.Length >= Capacity) throw new InvalidOperationException("Remembered Host limit reached.");
    }

    private void Stage(RememberedHost selected, byte[] seed, CancellationToken token)
    {
        using var file = new CompanionStateFile(appRoot, "profiles");
        var entries = Read(file);
        if (entries.Length >= Capacity) throw new InvalidOperationException("Remembered Host limit reached.");
        CheckNew(entries.Where(e => e.RelayOrigin == CompanionOrigin.Current).Select(e => e.Selection).ToArray(),
            selected.Profile.Host.Id);
        CompanionKeyVault.Commit(vault, file, Account(selected), seed, selected.DeviceFingerprint,
            envelope => Serialize([.. entries, new Entry(selected.Name, selected.Profile.Host, selected.Profile.DeviceId,
                selected.DeviceFingerprint, envelope, CompanionOrigin.Current)]), token);
    }

    public async Task<CompanionChannel> ReconnectAsync(WebSocket socket, RememberedHost selected, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            // A native vault may prompt for access. Keep that wait off the UI
            // thread and check cancellation again before sending a handshake.
            var key = await Task.Run(() =>
            {
                using var file = new CompanionStateFile(appRoot, "profiles");
                var entry = Find(Read(file), selected);
                var result = CompanionKeyVault.Open(vault, Account(selected), entry.Envelope, selected.DeviceFingerprint);
                file.VerifyCurrent();
                return result;
            }, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var channel = await CompanionPairing.ReconnectAsync(socket, key, selected.Profile, token).ConfigureAwait(false);
            CheckAdmission(channel, selected, token);
            return channel;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private void CheckAdmission(CompanionChannel channel, RememberedHost selected, CancellationToken token)
    {
        // A local forget or a route change can race the handshake or owner approval.
        try
        {
            token.ThrowIfCancellationRequested();
            using var file = new CompanionStateFile(appRoot, "profiles");
            var entries = Read(file);
            var entry = Find(entries, selected);
            if (entry.LinkId is null && !entry.Confirmed)
            {
                // Remember only the first successful handshake. A lost approval
                // reply or an older profile can be confirmed on reconnect.
                file.Commit(Serialize(entries.Select(e => e == entry ? e with { Confirmed = true } : e).ToArray()));
            }
        }
        catch { channel.Dispose(); throw; }
    }

    internal RememberedHost ChangeRoute(RememberedHost selected, string route)
    {
        using var file = new CompanionStateFile(appRoot, "profiles");
        var entries = Read(file);
        var current = Find(entries, selected);
        var host = selected.Profile.Host with { Route = route };
        host.Validate();
        var updated = selected with { Profile = selected.Profile with { Host = host } };
        file.Commit(Serialize(entries.Select(e => e == current ? e with { Host = host } : e).ToArray()));
        return updated;
    }

    // The caller retires the active session separately. Forgetting a local
    // profile cannot revoke the enrollment on a disconnected Host.
    internal void Forget(RememberedHost selected)
    {
        using var file = new CompanionStateFile(appRoot, "profiles");
        var entries = Read(file);
        var current = Find(entries, selected);
        file.Commit(Serialize(entries.Where(e => e != current).ToArray()));
        try { vault.Delete(Account(selected)); }
        finally { ForgetAssets(selected); }
    }

    private static string Account(RememberedHost selected)
        => CompanionKeyVault.Account(selected.Profile.Host, selected.Profile.DeviceId, selected.DeviceFingerprint,
            link: selected.Profile.LinkId);

    private static Entry Find(Entry[] entries, RememberedHost selected)
        => entries.SingleOrDefault(e => e.RelayOrigin == CompanionOrigin.Current && e.Selection == selected)
            ?? throw CompanionKeyVault.Invalid();

    private static byte[] Serialize(Entry[] entries)
        => JsonSerializer.SerializeToUtf8Bytes(new Profiles(1, entries), CompanionStateFile.Options);

    private static Entry[] Read(CompanionStateFile file)
    {
        var profiles = file.Read<Profiles>();
        if (profiles is null) return [];
        if (profiles.Version != 1 || profiles.Entries.Length > Capacity) throw CompanionKeyVault.Invalid();
        var hosts = new HashSet<(string Origin, Guid Id)>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in profiles.Entries)
        {
            if (entry is null || !CompanionPairing.ValidName(entry.Name)
                || !hosts.Add((CompanionOrigin.Require(entry.RelayOrigin), entry.Host.Id)) || !keys.Add(entry.DeviceFingerprint))
                throw CompanionKeyVault.Invalid();
            CompanionKeyVault.Account(entry.Host, entry.DeviceId, entry.DeviceFingerprint, entry.RelayOrigin, entry.LinkId);
        }
        return profiles.Entries;
    }

    private sealed record Entry(string Name, CompanionHost Host, Guid DeviceId, string DeviceFingerprint, byte[] Envelope,
        string RelayOrigin = CompanionOrigin.Reserved, Guid? LinkId = null, bool Confirmed = false)
    {
        internal RememberedHost Selection => new(Name, new CompanionProfile(Host, DeviceId) { LinkId = LinkId }, DeviceFingerprint);
    }
    private sealed record Profiles(int Version, Entry[] Entries);
}
