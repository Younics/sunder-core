using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sunder.Runtime.Contracts;

namespace Sunder.Companions;

// These are inner TLS messages. Only the first frame has a header. Each writer
// owns the stream until the whole message is sent, including any continuations.
internal sealed record CompanionMessage(byte Code, uint Id, byte[] Body)
{
    internal const byte ReadNavigation = 0x20;
    internal const byte UpdateNavigation = 0x21;
    internal const byte WaitNavigation = 0x22;
    internal const byte ReadPackages = 0x23;
    internal const byte WaitPackages = 0x24;
    internal const byte ReadBrowserPage = 0x25;
    internal const byte ReadBrowserChunk = 0x26;
    internal const byte BrowserService = 0x27;
    internal const byte ReadMenu = 0x28;
    internal const byte Manage = 0x29;
    internal const byte ObserveBrowserService = 0x2a;
    internal const byte Cancel = 0x2f;

    internal const byte Ok = 0x40;
    internal const byte Invalid = 0x41;
    internal const byte Conflict = 0x42;
    internal const byte Stale = 0x43;
    internal const byte Unavailable = 0x44;
    internal const byte Unsupported = 0x45;
    internal const byte Cancelled = 0x46;

    internal const int MaxCalls = 4;
    internal const int MaxChunks = 8;
    internal const int MaxBytes = 32 * 1024;
    private const int Header = 9;
    private const int Frame = CompanionChannel.MaxFrameBytes;

    // A transfer or idle observer cannot consume admission for navigation,
    // revocation and foreground actions. Only these two read operations have
    // independent capacity; package calls retain the ordinary request limit.
    internal static (byte Group, int Limit) Capacity(byte code) => code switch
    {
        ReadBrowserChunk => (ReadBrowserChunk, MaxChunks),
        ObserveBrowserService => (ObserveBrowserService, CompanionBrowserRules.MaxSurfaces),
        _ => (0, MaxCalls),
    };

    internal static async Task<CompanionMessage> ReadAsync(byte[] first, bool request,
        Func<CancellationToken, Task<byte[]>> read, CancellationToken token)
    {
        if (first.Length < Header) throw InvalidMessage();
        var code = first[0];
        var id = BinaryPrimitives.ReadUInt32BigEndian(first.AsSpan(1));
        var size = BinaryPrimitives.ReadInt32BigEndian(first.AsSpan(5));
        if (id == 0 || size is < 0 or > MaxBytes || first.Length != Math.Min(Frame, Header + size))
            throw InvalidMessage();
        var valid = request ? code switch
        {
            ReadNavigation or Cancel => size == 0,
            UpdateNavigation => size > 0,
            WaitNavigation => size == 24,
            ReadPackages => size == 20, // Runtime instance + page
            WaitPackages => size == 28, // Runtime instance + cursor + page
            ObserveBrowserService => size == 16, // surface ID only
            ReadBrowserPage or ReadBrowserChunk or ReadMenu or Manage => size is > 0 and <= 4096,
            BrowserService => size > 0,
            _ => false,
        } : code == Ok ? size > 0 : code is >= Invalid and <= Cancelled && size == 0;
        if (!valid) throw InvalidMessage();

        var body = new byte[size];
        first.AsSpan(Header).CopyTo(body);
        var offset = first.Length - Header;
        if (offset < size)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            while (offset < size)
            {
                var block = await read(deadline.Token).ConfigureAwait(false);
                if (block.Length != Math.Min(Frame, size - offset)) throw InvalidMessage();
                block.CopyTo(body, offset);
                offset += block.Length;
            }
        }
        return new(code, id, body);
    }

    internal async Task WriteAsync(Func<ReadOnlyMemory<byte>, CancellationToken, Task> write, CancellationToken token)
    {
        if (Id == 0 || Body.Length > MaxBytes) throw InvalidMessage();
        var first = new byte[Math.Min(Frame, Header + Body.Length)];
        first[0] = Code;
        BinaryPrimitives.WriteUInt32BigEndian(first.AsSpan(1), Id);
        BinaryPrimitives.WriteInt32BigEndian(first.AsSpan(5), Body.Length);
        var offset = first.Length - Header;
        Body.AsSpan(0, offset).CopyTo(first.AsSpan(Header));
        try { await write(first, token).ConfigureAwait(false); }
        finally { if (Code == Manage) Array.Clear(first); }
        while (offset < Body.Length)
        {
            var count = Math.Min(Frame, Body.Length - offset);
            await write(Body.AsMemory(offset, count), token).ConfigureAwait(false);
            offset += count;
        }
    }

    internal static InvalidDataException InvalidMessage() => new("Invalid companion application message.");
}

// Explicit metadata also works in a trimmed browser without reflection.
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(RuntimeShellNavigationSnapshot))]
[JsonSerializable(typeof(RuntimeShellNavigationUpdate))]
[JsonSerializable(typeof(RuntimeShellNavigationCommit))]
[JsonSerializable(typeof(RuntimeCompanionPackagePage))]
[JsonSerializable(typeof(RuntimeCompanionMenuRequest))]
[JsonSerializable(typeof(RuntimeCompanionMenuPage))]
[JsonSerializable(typeof(RuntimeCompanionManagementRequest))]
[JsonSerializable(typeof(RuntimeCompanionManagementResult))]
[JsonSerializable(typeof(RuntimeBrowserPageRequest))]
[JsonSerializable(typeof(RuntimeBrowserPage))]
[JsonSerializable(typeof(RuntimeBrowserChunkRequest))]
[JsonSerializable(typeof(RuntimeBrowserChunk))]
[JsonSerializable(typeof(RuntimeBrowserServiceFrame))]
internal sealed partial class CompanionJson : JsonSerializerContext
{
    internal static readonly CompanionJson Strict = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8,
    });
}
