using System.Net.WebSockets;
using System.Runtime.InteropServices.JavaScript;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sunder.Companions;

namespace Sunder.Browser;

// The profile, wrapping key and sealed seed share a single IndexedDB commit.
// The Host can accept an enrollment only after we reopen and check that commit.
internal sealed partial class BrowserProfiles : ICompanionProfiles, ICompanionLayout, ICompanionAssetStore, ICompanionRoutePreferences
{
    [JSImport("hashAsset", "profiles")]
    internal static partial Task<string> HashAssetAsync(byte[] bytes);

    [JSImport("readAsset", "profiles")]
    private static partial Task<JSObject> ReadAsset(string metadata, string digest, int size);

    [JSImport("saveAsset", "profiles")]
    private static partial Task SaveAsset(string metadata, string digest, byte[] bytes, int maxFiles, int maxBytes);

    public async Task<byte[]?> ReadAsync(RememberedHost host, string digest, int size, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var result = await ReadAsset(Metadata(host), digest, size);
        return result.HasProperty("bytes") ? result.GetPropertyAsByteArray("bytes") : null;
    }

    public Task SaveAsync(RememberedHost host, string digest, byte[] data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return SaveAsset(Metadata(host), digest, data, ICompanionAssetStore.MaxEntries, ICompanionAssetStore.MaxBytes);
    }

    [JSImport("readLayout", "profiles")]
    private static partial string? ReadLayout(string device);

    [JSImport("writeLayout", "profiles")]
    private static partial void WriteLayout(string device, string? text);

    public string? Read(Guid device) => ReadLayout(device.ToString("N"));
    public void Write(Guid device, string? text) => WriteLayout(device.ToString("N"), text);
    public void IconFailed() => Console.Error.WriteLine("Could not load a remote package view icon.");

    [JSImport("list", "profiles")]
    private static partial Task<string> List(int limit);

    [JSImport("stage", "profiles")]
    private static partial Task Stage(string metadata, byte[] seed, int limit, bool local);

    [JSImport("confirmGuest", "profiles")]
    private static partial Task ConfirmGuest(string metadata);

    [JSImport("confirmedGuests", "profiles")]
    private static partial Task<string> ConfirmedGuests(string expected, int limit);

    public async Task<RememberedHost[]> ConfirmedGuestsAsync(RememberedHost[] expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var text = await ConfirmedGuests(JsonSerializer.Serialize(expected, Json.RememberedHostArray), RememberedHost.Capacity);
        token.ThrowIfCancellationRequested();
        return JsonSerializer.Deserialize(text, Json.RememberedHostArray) ?? throw new InvalidDataException();
    }

    [JSImport("isLocal", "profiles")]
    private static partial bool IsLocal(string metadata);

    [JSImport("setLocal", "profiles")]
    private static partial Task SetLocal(string metadata, bool local);

    public bool IsLocal(RememberedHost host) => IsLocal(Metadata(host));
    public Task SetLocalAsync(RememberedHost host, bool local) => SetLocal(Metadata(host), local);

    [JSImport("stageSynced", "profiles")]
    private static partial Task StageSynced(string expected, string additions, byte[] seeds, int limit);

    [JSImport("connectHub", "profiles")]
    private static partial Task<JSObject> ConnectHub(byte[] request, bool pairings);

    internal static async Task<byte[]> ExchangeAsync(Uri url, byte[] bytes, CancellationToken token)
    {
        var pairings = url.AbsoluteUri == CompanionHub.Origin + "/api/v1/remote/pairings";
        if (!pairings && url.AbsoluteUri != CompanionHub.Origin + "/api/v1/remote/connect") throw CompanionHub.Invalid();
        token.ThrowIfCancellationRequested();
        try
        {
            using var result = await ConnectHub(bytes, pairings);
            token.ThrowIfCancellationRequested();
            return result.GetPropertyAsByteArray("bytes") ?? throw CompanionHub.Invalid();
        }
        catch (JSException) { throw CompanionHub.Invalid(); }
    }

    [JSImport("open", "profiles")]
    private static partial Task<JSObject> Unseal(string metadata);

    [JSImport("clear", "profiles")]
    private static partial void Clear(JSObject result);

    private static async Task<byte[]> Open(string metadata)
    {
        using var result = await Unseal(metadata);
        try { return result.GetPropertyAsByteArray("seed") ?? throw new InvalidDataException(); }
        finally { Clear(result); }
    }

    [JSImport("forget", "profiles")]
    private static partial Task Forget(string metadata);

    private static readonly ProfileJson Json = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 6,
    });

    private static string Metadata(RememberedHost selected)
    {
        selected.Profile.Host.Validate();
        if (selected.Profile.DeviceId == Guid.Empty || selected.Profile.LinkId == Guid.Empty
            || selected.DeviceFingerprint == selected.Profile.Host.Fingerprint || !CompanionHost.ValidName(selected.Name)
            || !CompanionHost.IsHex(selected.DeviceFingerprint, 64)) throw new InvalidDataException();
        return JsonSerializer.Serialize(selected, Json.RememberedHost);
    }

    public async Task<int> VerifySyncedAsync(RememberedHost[] expected, CancellationToken token)
    {
        if (!(await ListAsync(token)).SequenceEqual(expected)) throw new InvalidDataException();
        foreach (var host in expected.Where(h => h.Profile.LinkId.HasValue))
        {
            token.ThrowIfCancellationRequested();
            var seed = await Open(Metadata(host));
            try
            {
                if (new CompanionKey(seed).Fingerprint != host.DeviceFingerprint) throw new InvalidDataException();
            }
            finally { CryptographicOperations.ZeroMemory(seed); }
        }
        return RememberedHost.Capacity - expected.Length;
    }

    public async Task AddSyncedAsync(RememberedHost[] expected, IReadOnlyList<(RememberedHost Host, byte[] Seed)> additions,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (additions.Count == 0)
        {
            if (!(await ListAsync(token)).SequenceEqual(expected)) throw new InvalidDataException();
            return;
        }
        if (expected.Length + additions.Count > RememberedHost.Capacity) throw new InvalidDataException();
        var seeds = new byte[32 * additions.Count];
        try
        {
            for (var i = 0; i < additions.Count; i++)
            {
                var (host, seed) = additions[i];
                if (host.Profile.LinkId is null || new CompanionKey(seed).Fingerprint != host.DeviceFingerprint)
                    throw new InvalidDataException();
                seed.CopyTo(seeds, i * 32);
            }
            await StageSynced(JsonSerializer.Serialize(expected, Json.RememberedHostArray),
                JsonSerializer.Serialize(additions.Select(a => Metadata(a.Host)).ToArray(), Json.StringArray),
                seeds, RememberedHost.Capacity);
            foreach (var (host, seed) in additions)
            {
                var stored = await Open(Metadata(host));
                try { if (!CryptographicOperations.FixedTimeEquals(stored, seed)) throw new InvalidDataException(); }
                finally { CryptographicOperations.ZeroMemory(stored); }
            }
        }
        finally { CryptographicOperations.ZeroMemory(seeds); }
    }

    public async Task<RememberedHost[]> ListAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var text = await List(RememberedHost.Capacity);
        token.ThrowIfCancellationRequested();
        if (text.Length > 32 * 1024) throw new InvalidDataException();
        var entries = JsonSerializer.Deserialize(text, Json.RememberedHostArray) ?? throw new InvalidDataException();
        if (entries.Length > RememberedHost.Capacity) throw new InvalidDataException();
        var hosts = new HashSet<Guid>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry is null || !hosts.Add(entry.Profile.Host.Id) || !keys.Add(entry.DeviceFingerprint))
                throw new InvalidDataException();
            Metadata(entry);
        }
        if (JsonSerializer.Serialize(entries, Json.RememberedHostArray) != text) throw new InvalidDataException();
        return entries;
    }

    public async Task ForgetAsync(RememberedHost host, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await Forget(Metadata(host));
    }

    public async Task<(CompanionProfile Profile, CompanionChannel Channel)> PairAsync(WebSocket socket,
        CompanionInvitation invitation, string hostName, string deviceName, Action<RememberedHost>? staged, CancellationToken token)
    {
        var seed = RandomNumberGenerator.GetBytes(32);
        try
        {
            var hosts = await ListAsync(token);
            if (hosts.Length >= RememberedHost.Capacity || !CompanionHost.ValidName(hostName)
                || hosts.Any(h => h.Profile.Host.Id == invitation.Host.Id)) throw new InvalidDataException();
            var key = new CompanionKey(seed);
            var result = await CompanionPairing.PairAsync(socket, key, invitation, deviceName, async (proposal, ct) =>
            {
                var selected = new RememberedHost(hostName, proposal, key.Fingerprint);
                var metadata = Metadata(selected);
                ct.ThrowIfCancellationRequested();
                await Stage(metadata, seed, RememberedHost.Capacity, socket.SubProtocol == CompanionLoopback.Protocol);
                var readback = await Open(metadata);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (!CryptographicOperations.FixedTimeEquals(seed, readback)) throw new InvalidDataException();
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(readback);
                    CryptographicOperations.ZeroMemory(seed);
                }
                staged?.Invoke(selected);
            }, token);
            await ConfirmAsync(result.Channel, new(hostName, result.Profile, key.Fingerprint), token);
            return result;
        }
        catch { socket.Dispose(); throw; }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    public async Task<CompanionChannel> ReconnectAsync(WebSocket socket, RememberedHost selected, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var seed = await Open(Metadata(selected));
            CompanionKey key;
            try { key = new CompanionKey(seed); }
            finally { CryptographicOperations.ZeroMemory(seed); }
            if (key.Fingerprint != selected.DeviceFingerprint) throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            var channel = await CompanionPairing.ReconnectAsync(socket, key, selected.Profile, token);
            await ConfirmAsync(channel, selected, token);
            return channel;
        }
        catch { socket.Dispose(); throw; }
    }

    private static async Task ConfirmAsync(CompanionChannel channel, RememberedHost selected, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (selected.Profile.LinkId is null) await ConfirmGuest(Metadata(selected));
        }
        catch { channel.Dispose(); throw; }
    }
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(RememberedHost[]))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class ProfileJson : JsonSerializerContext;
