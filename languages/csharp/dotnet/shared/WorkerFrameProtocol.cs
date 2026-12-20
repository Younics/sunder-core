using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Sunder.Package.Hosting;

internal interface IWorkerFrameLimits
{
    int MaximumHeaderBytes { get; }
    int MaximumFrameBytes { get; }
    int MaximumMessageDepth { get; }
}

// The Host and SDK share the wire format. Each side owns its envelope policy
// and exception types; neither assembly depends on the other.
internal sealed class WorkerFrameProtocol<TLimits>(
    string peer,
    Func<string, Exception?, Exception> protocolError,
    Action<JsonElement, int, TLimits> validateEnvelope,
    bool requireFiniteNumbers) where TLimits : IWorkerFrameLimits
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static ReadOnlySpan<byte> Prefix => "Content-Length: "u8;
    private static ReadOnlySpan<byte> Terminator => "\r\n\r\n"u8;

    internal async ValueTask<JsonDocument> ReadAsync(Stream stream, TLimits limits, CancellationToken cancellationToken)
    {
        // A positive Int32 has at most ten decimal digits. Read up to the
        // shortest legal header in one go, without consuming any body bytes.
        var minimum = Prefix.Length + 1 + Terminator.Length;
        var buffer = new byte[Math.Min(limits.MaximumHeaderBytes, Prefix.Length + 10 + Terminator.Length)];
        var count = 0;
        while (count < buffer.Length)
        {
            var size = Math.Min(buffer.Length - count, Math.Max(1, minimum - count));
            var read = await stream.ReadAsync(buffer.AsMemory(count, size), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException(count > 0 ? $"{peer} protocol stream closed in a frame header."
                    : peer == "Host" ? "Host protocol stream closed before shutdown completed." : "Worker protocol stream closed.");
            }

            count += read;
            var header = buffer.AsSpan(0, count);
            var end = header.IndexOf(Terminator);
            if (end < 0) continue;
            if (!TryGetLength(header[..end], limits.MaximumFrameBytes, out var length)) break;

            // JsonDocument retains its input. Read straight into the final buffer.
            var body = new byte[length];
            await stream.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
            return Parse(body, limits);
        }

        throw protocolError(count == limits.MaximumHeaderBytes && !buffer.AsSpan(0, count).EndsWith(Terminator)
            ? $"{peer} frame header exceeded the configured limit."
            : $"{peer} frame must contain exactly one canonical bounded Content-Length header.", null);
    }

    private static bool TryGetLength(ReadOnlySpan<byte> header, int maximum, out int length)
    {
        length = 0;
        if (!header.StartsWith(Prefix)) return false;
        var digits = header[Prefix.Length..];
        return !digits.IsEmpty && digits[0] != '0'
            && digits.IndexOfAnyExceptInRange((byte)'0', (byte)'9') < 0
            && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out length)
            && length <= maximum;
    }

    private JsonDocument Parse(byte[] body, TLimits limits)
    {
        if (body.AsSpan().StartsWith(Encoding.UTF8.Preamble))
            throw protocolError($"{peer} JSON frames must not contain a UTF-8 byte-order mark.", null);
        try
        {
            _ = StrictUtf8.GetCharCount(body);
            ValidateJsonTokens(body, limits.MaximumMessageDepth);
            var document = JsonDocument.Parse(body.AsMemory(), new JsonDocumentOptions { MaxDepth = limits.MaximumMessageDepth });
            try
            {
                validateEnvelope(document.RootElement, body.Length, limits);
                return document;
            }
            catch
            {
                document.Dispose();
                throw;
            }
        }
        catch (Exception exception) when (exception is JsonException or DecoderFallbackException or InvalidOperationException)
        {
            throw protocolError($"{peer} frame is not strict UTF-8 JSON.", exception);
        }
    }

    private void ValidateJsonTokens(ReadOnlySpan<byte> utf8, int maximumDepth)
    {
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = maximumDepth });
        var objects = new Stack<HashSet<string>>();
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    objects.Push(new(WorkerAsciiCaseInsensitiveComparer.Instance));
                    break;
                case JsonTokenType.EndObject:
                    objects.Pop();
                    break;
                case JsonTokenType.PropertyName:
                    var name = reader.GetString()!;
                    if (!objects.Peek().Add(name))
                        throw protocolError($"{peer} JSON contains duplicate or case-colliding property '{name}'.", null);
                    break;
                case JsonTokenType.Number when requireFiniteNumbers:
                    if (!reader.TryGetDouble(out var number) || !double.IsFinite(number))
                        throw protocolError($"{peer} JSON numbers must be finite IEEE 754 values.", null);
                    break;
            }
        }
    }
}

// Protocol names fold ASCII letters only. Exact matches also collide.
internal sealed class WorkerAsciiCaseInsensitiveComparer : IEqualityComparer<string>
{
    public static WorkerAsciiCaseInsensitiveComparer Instance { get; } = new();

    public bool Equals(string? left, string? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.Length != right.Length) return false;
        for (var index = 0; index < left.Length; index++)
        {
            if (Fold(left[index]) != Fold(right[index])) return false;
        }
        return true;
    }

    public int GetHashCode(string value)
    {
        var hash = new HashCode();
        foreach (var character in value) hash.Add(Fold(character));
        return hash.ToHashCode();
    }

    private static char Fold(char value)
        => value is >= 'A' and <= 'Z' ? (char)(value + ('a' - 'A')) : value;
}
