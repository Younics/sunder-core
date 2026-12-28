using System.Net.WebSockets;
using System.Runtime.InteropServices.JavaScript;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sunder.Companions;

namespace Sunder.Browser;

// The profile, wrapping key and sealed seed share a single IndexedDB commit.
// The Host can accept an enrollment only after we reopen and check that commit.
internal sealed partial class BrowserProfiles : ICompanionProfiles, ICompanionLayout
{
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
    private static partial Task Stage(string metadata, byte[] seed, int limit);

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
        if (selected.Profile.DeviceId == Guid.Empty || !CompanionHost.ValidName(selected.Name)
            || !CompanionHost.IsHex(selected.DeviceFingerprint, 64)) throw new InvalidDataException();
        return JsonSerializer.Serialize(selected, Json.RememberedHost);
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
            return await CompanionPairing.PairAsync(socket, key, invitation, deviceName, async (proposal, ct) =>
            {
                var selected = new RememberedHost(hostName, proposal, key.Fingerprint);
                var metadata = Metadata(selected);
                ct.ThrowIfCancellationRequested();
                await Stage(metadata, seed, RememberedHost.Capacity);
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
internal sealed partial class ProfileJson : JsonSerializerContext;
