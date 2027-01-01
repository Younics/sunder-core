using System.Net.WebSockets;
using System.Runtime.InteropServices.JavaScript;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sunder.Companions;
using Sunder.Runtime.Contracts;

namespace Sunder.Browser;

// The profile, wrapping key and sealed seed share a single IndexedDB commit.
// The Host can accept an enrollment only after we reopen and check that commit.
internal sealed partial class BrowserProfiles : ICompanionProfiles, ICompanionLayout, ICompanionAssetBatchStore, ICompanionRoutePreferences
{
    [JSImport("hashAsset", "profiles")]
    internal static partial Task<string> HashAssetAsync(byte[] bytes);

    [JSImport("readAsset", "profiles")]
    private static partial Task<JSObject> ReadAsset(string metadata, string digest, int size);

    [JSImport("beginAssetRead", "profiles")]
    private static partial JSObject BeginAssetRead();

    [JSImport("cancelAssetRead", "profiles")]
    private static partial void CancelAssetRead(JSObject read);

    [JSImport("readAssets", "profiles")]
    private static partial Task<JSObject> ReadAssets(string metadata, string[] digests, int[] sizes, JSObject read);

    [JSImport("saveAsset", "profiles")]
    private static partial Task SaveAsset(string metadata, string digest, byte[] bytes, int maxFiles, int maxBytes);

    public async Task<byte[]?> ReadAsync(RememberedHost host, string digest, int size, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var result = await ReadAsset(Metadata(host), digest, size);
        token.ThrowIfCancellationRequested();
        return result.HasProperty("bytes") ? result.GetPropertyAsByteArray("bytes") : null;
    }

    public async Task<ICompanionAssetBatch> ReadBatchAsync(RememberedHost host, RuntimeBrowserFile[] files,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var read = BeginAssetRead();
        using var cancel = token.Register(() => CancelAssetRead(read));
        return new AssetBatch(await ReadAssets(Metadata(host), files.Select(f => f.Sha256).ToArray(),
            files.Select(f => f.Size).ToArray(), read));
    }

    private sealed class AssetBatch(JSObject result) : ICompanionAssetBatch
    {
        public byte[]? Take(RuntimeBrowserFile file)
        {
            if (!result.HasProperty(file.Sha256) || result.GetPropertyAsByteArray(file.Sha256) is not { } bytes
                || bytes.Length != file.Size) return null;
            // The immutable Blob is the source of this exact byte array.
            // CompanionPresentation still verifies it before any handoff.
            if (file.Size >= 64 * 1024 && file.Name.StartsWith("_framework/", StringComparison.Ordinal)
                && (file.Name.EndsWith(".wasm", StringComparison.Ordinal) || file.Name.EndsWith(".dat", StringComparison.Ordinal))
                && result.GetPropertyAsJSObject("blob:" + file.Sha256) is { } blob)
                BrowserCompanionSurface.RememberBlob(bytes, file.Name, blob);
            return bytes;
        }

        public void Dispose() => result.Dispose();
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

    private string LayoutKey(Guid device) => device != Guid.Empty ? device.ToString("N")
        : _workspaceLayout ?? throw new InvalidOperationException();
    public string? Read(Guid device) => ReadLayout(LayoutKey(device));
    public void Write(Guid device, string? text) => WriteLayout(LayoutKey(device), text);
    public void IconFailed() => Console.Error.WriteLine("Could not load a remote package view icon.");

    [JSImport("list", "profiles")]
    private static partial Task<string> List(int limit);

    [JSImport("stage", "profiles")]
    private static partial Task Stage(string metadata, byte[] seed, int limit, bool local);

    [JSImport("isLocal", "profiles")]
    private static partial bool IsLocal(string metadata);

    [JSImport("setLocal", "profiles")]
    private static partial Task SetLocal(string metadata, bool local);

    public bool IsLocal(RememberedHost host) => host.Workspace ||
        host.Profile is { LinkId: null, Direct: null } && IsLocal(Metadata(host));
    public Task SetLocalAsync(RememberedHost host, bool local) => SetLocal(Metadata(host), local);

    [JSImport("stageSynced", "profiles")]
    private static partial Task StageSynced(string expected, string additions, byte[] seeds, int limit);

    [JSImport("connectHub", "profiles")]
    private static partial Task<JSObject> ConnectHub(byte[] request);

    internal static async Task<byte[]> ExchangeAsync(Uri url, byte[] bytes, CancellationToken token)
    {
        if (url.AbsoluteUri != CompanionHub.Origin + "/api/v1/remote/connect") throw CompanionHub.Invalid();
        token.ThrowIfCancellationRequested();
        try
        {
            using var result = await ConnectHub(bytes);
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
        if (selected.Profile.LinkId == Guid.Empty
            || selected.Workspace && (selected.Profile.Direct is not null || selected.Profile.LinkId.HasValue || selected.Name != "This device")
            || selected.Profile.Direct is { } direct && (selected.Profile.LinkId.HasValue || !CompanionDirect.Valid(direct))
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
        var hosts = new HashSet<(Guid Id, bool Direct)>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry is null || entry.Workspace || !hosts.Add((entry.Profile.Host.Id, entry.Profile.Direct is not null))
                || !keys.Add(entry.DeviceFingerprint))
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
            return await CompanionPairing.PairAsync(socket, key, invitation, deviceName, async (proposal, ct) =>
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
            return await CompanionPairing.ReconnectAsync(socket, key, selected.Profile, token);
        }
        catch { socket.Dispose(); throw; }
    }
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(RememberedHost[]))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class ProfileJson : JsonSerializerContext;
