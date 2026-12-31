using System.Buffers.Binary;
using System.Text;

namespace Sunder.Companions;

// This exchange is available on an authenticated Desktop launch only. A
// snapshot contains display preferences, never package state or credentials.
internal sealed record DesktopPreferences(Guid Revision, string Layout)
{
    internal const byte Load = 0x13, Save = 0x14, Unavailable = 0x15;
    private const int HeaderSize = 21;
    private const int MaxBytes = 65536;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static async Task<DesktopPreferences?> LoadAsync(CompanionChannel channel, CancellationToken token)
    {
        await channel.WriteAsync(new byte[] { Load }, token);
        var header = await channel.ReadAsync(token, HeaderSize);
        if (header is [Unavailable]) return null;
        return await ReceiveAsync(Load, header, ct => channel.ReadAsync(ct), token);
    }

    internal async Task<Guid> SaveAsync(CompanionChannel channel, CancellationToken token)
    {
        await SendAsync(Save, channel.WriteAsync, token);
        var ack = await channel.ReadAsync(token, 17);
        if (ack.Length != 17 || ack[0] != Save) throw new InvalidDataException();
        var revision = new Guid(ack.AsSpan(1), true);
        return revision != Guid.Empty && revision != Revision ? revision : throw new InvalidDataException();
    }

    internal async Task SendAsync(byte code, Func<ReadOnlyMemory<byte>, CancellationToken, Task> write, CancellationToken token)
    {
        var bytes = Utf8.GetBytes(Layout);
        if (bytes.Length is <= 0 or > MaxBytes) throw new InvalidDataException();
        var header = new byte[HeaderSize];
        header[0] = code;
        Revision.TryWriteBytes(header.AsSpan(1), true, out _);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(17), bytes.Length);
        await write(header, token);
        for (var offset = 0; offset < bytes.Length; offset += CompanionChannel.MaxFrameBytes)
            await write(bytes.AsMemory(offset, Math.Min(bytes.Length - offset, CompanionChannel.MaxFrameBytes)), token);
    }

    internal static async Task<DesktopPreferences> ReceiveAsync(byte code, byte[] header,
        Func<CancellationToken, Task<byte[]>> read, CancellationToken token)
    {
        if (header.Length != HeaderSize || header[0] != code) throw new InvalidDataException();
        var size = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(17));
        if (size is <= 0 or > MaxBytes) throw new InvalidDataException();
        var bytes = new byte[size];
        for (var offset = 0; offset < size; offset += CompanionChannel.MaxFrameBytes)
        {
            var block = await read(token);
            if (block.Length != Math.Min(CompanionChannel.MaxFrameBytes, size - offset)) throw new InvalidDataException();
            block.CopyTo(bytes, offset);
        }
        var text = Utf8.GetString(bytes);
        if (CompanionLayout.Parse(text).Serialize() != text) throw new InvalidDataException();
        return new(new Guid(header.AsSpan(1, 16), true), text);
    }
}
