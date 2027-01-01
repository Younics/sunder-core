using System.Buffers.Binary;

namespace Sunder.Companions;

// The shell may ask the native launcher to show one of these windows.
// The owner decides what to do there. The shell receives no private data.
internal enum DesktopPanel : byte { Devices = 1, RemoteAccess = 2, Packages = 3 }

// One exchange after Desktop authentication, before the ordinary companion
// protocol. A check never starts a stopped Runtime. A start must name the
// generation observed by this window when it offered the explicit action.
internal readonly record struct DesktopRuntime(bool Ready, long? StoppedAt)
{
    private const byte Check = 0x11, Start = 0x12;
    internal const byte Show = 0x16;

    internal static async Task ShowAsync(CompanionChannel channel, DesktopPanel panel, CancellationToken token)
    {
        if (!Enum.IsDefined(panel)) throw new InvalidDataException();
        await channel.WriteAsync(new byte[] { Show, (byte)panel }, token).ConfigureAwait(false);
        if (await channel.ReadAsync(token, 2).ConfigureAwait(false) is not [Show, 1])
            throw new InvalidOperationException();
    }

    internal static long? ReadRequest(byte[] request)
    {
        if (request is [Check]) return null;
        if (request.Length == 9 && request[0] == Start &&
            BinaryPrimitives.ReadInt64BigEndian(request.AsSpan(1)) is >= 0 and var generation) return generation;
        throw new InvalidDataException();
    }

    private static byte[] Generation(long generation)
    {
        if (generation < 0) throw new InvalidDataException();
        var buffer = new byte[9];
        buffer[0] = Start;
        BinaryPrimitives.WriteInt64BigEndian(buffer.AsSpan(1), generation);
        return buffer;
    }

    internal byte[] Reply() => StoppedAt is { } generation ? Generation(generation) : [Check, Ready ? (byte)1 : (byte)0];

    internal static async Task<DesktopRuntime> ConnectAsync(CompanionChannel channel, long? startAt, CancellationToken token)
    {
        byte[] request = startAt is { } generation ? Generation(generation) : [Check];
        await channel.WriteAsync(request, token).ConfigureAwait(false);
        var reply = await channel.ReadAsync(token, 9).ConfigureAwait(false);
        return reply switch
        {
            [Check, 0] => default,
            [Check, 1] => new(true, null),
            [Start, ..] => new(false, ReadRequest(reply)),
            _ => throw new InvalidDataException(),
        };
    }
}
