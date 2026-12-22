using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Sunder.Host.Guardian;
using Sunder.Package.Hosting;
using Sunder.Runtime.LocalState;

namespace Sunder.Runtime.Host.Services;

internal static class SunderWorkerProtocol
{
    public const string V2Capability = Sunder.Package.Format.SunderPackageFormat.WorkerProtocolV2Capability;
    public const string Name = ExecutionRuntimeProcessGuardian.WorkerProtocol;
    public const int Version = 2;
    public const long MaximumSafeInteger = 9_007_199_254_740_991;
    public const int EnvelopeReserveBytes = 64 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static ValueTask<JsonDocument> ReadFrameAsync(
        Stream stream,
        RuntimeProcessPolicyOptions policy,
        CancellationToken cancellationToken)
        => ReadFrameAsync(
            stream,
            CreateTransportLimits(
                policy.EffectiveResourcePolicy ?? RuntimeResourcePolicies.Standard,
                policy),
            cancellationToken);

    private static readonly WorkerFrameProtocol<WorkerTransportLimits> Protocol = new(
        "Worker", static (message, inner) => new SunderWorkerProtocolException(message, inner),
        ValidateEnvelopeBounds, requireFiniteNumbers: false);

    public static ValueTask<JsonDocument> ReadFrameAsync(
        Stream stream,
        WorkerTransportLimits limits,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return Protocol.ReadAsync(stream, limits, cancellationToken);
    }

    public static byte[] SerializeFrameBody(object value, WorkerTransportLimits limits)
    {
        using var buffer = new BoundedPooledBufferWriter(limits.MaximumFrameBytes);
        try
        {
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
            {
                Encoder = WorkerJson.Encoder,
                Indented = false,
                MaxDepth = limits.MaximumMessageDepth,
                SkipValidation = false,
            }))
            {
                JsonSerializer.Serialize(writer, value, value.GetType(), WorkerJson.Options);
                writer.Flush();
            }

            if (buffer.WrittenCount == 0)
            {
                throw new WorkerTransportResourceException(
                    WorkerTransportFailureKind.FrameEncoding, "Host worker protocol envelope serialized to an empty frame.");
            }
            var body = buffer.WrittenSpan.ToArray();
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = limits.MaximumMessageDepth,
            });
            ValidateEnvelopeBounds(document.RootElement, body.Length, limits);
            return body;
        }
        catch (WorkerTransportResourceException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            throw new SunderWorkerProtocolException("Host could not serialize a worker protocol envelope.", exception);
        }
    }

    public static WorkerTransportLimits CreateTransportLimits(
        RuntimeResourcePolicy resourcePolicy,
        RuntimeProcessPolicyOptions processPolicy)
        => WorkerTransportLimits.Create(resourcePolicy, processPolicy.MaxHeaderBytes);

    public static object ResourceProfileToWire(RuntimeResourcePolicy policy)
        => new
        {
            version = RuntimeResourcePolicyContract.EffectiveProfileFormatVersion,
            rpcValueBytes = policy.MaximumRpcValueBytes,
            valueDepth = policy.MaximumValueDepth,
            valueNodes = policy.MaximumValueNodes,
            objectMembers = policy.MaximumObjectMembers,
            inlineDecodedBytes = policy.MaximumInlineDecodedBytes,
            contentReferenceBytes = policy.MaximumContentReferenceBytes,
        };

    public static int GetSerializedValueByteCount(JsonElement value, WorkerTransportLimits limits)
        => SerializeValue(value, limits).Length;

    public static JsonElement CloneValueForQueue(
        JsonElement value,
        WorkerTransportLimits limits,
        out int serializedBytes)
    {
        var body = SerializeValue(value, limits);
        serializedBytes = body.Length;
        using var document = JsonDocument.Parse(body, new JsonDocumentOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = limits.MaximumValueDepth,
        });
        return document.RootElement.Clone();
    }

    private static byte[] SerializeValue(JsonElement value, WorkerTransportLimits limits)
    {
        ValidateValueBounds(value, limits);
        using var buffer = new BoundedPooledBufferWriter(limits.MaximumRpcValueBytes);
        try
        {
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
            {
                Encoder = WorkerJson.Encoder,
                Indented = false,
                MaxDepth = limits.MaximumValueDepth,
                SkipValidation = false,
            }))
            {
                value.WriteTo(writer);
                writer.Flush();
            }
            return buffer.WrittenSpan.ToArray();
        }
        catch (WorkerTransportResourceException)
        {
            throw;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
        {
            throw new WorkerTransportResourceException(
                WorkerTransportFailureKind.ValueEncoding, "RPC value exceeds the negotiated worker transport limits.",
                innerException: exception);
        }
    }

    public static async Task WriteFrameBodyAsync(
        Stream stream,
        byte[] body,
        CancellationToken cancellationToken)
    {
        var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static string ReadEnvelopeType(JsonElement root)
    {
        RequireObject(root, "worker envelope");
        return RequiredString(root, "type", 64);
    }

    public static string RequiredId(JsonElement root)
    {
        var id = RequiredString(root, "id", 128);
        if (!id.All(static character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
        {
            throw new SunderWorkerProtocolException("Worker message id contains unsupported characters.");
        }
        return id;
    }

    public static string RequiredString(JsonElement root, string propertyName, int maximumLength)
    {
        if (!root.TryGetProperty(propertyName, out var value)
            || value.ValueKind != JsonValueKind.String
            || string.IsNullOrEmpty(value.GetString())
            || value.GetString()!.Length > maximumLength)
        {
            throw new SunderWorkerProtocolException(
                $"Worker envelope property '{propertyName}' must be a non-empty bounded string.");
        }
        return value.GetString()!;
    }

    public static long RequiredNonNegativeInt64(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value)
            || value.ValueKind != JsonValueKind.Number
            || !IsCanonicalNonNegativeIntegerToken(value.GetRawText())
            || !value.TryGetInt64(out var result)
            || result is < 0 or > MaximumSafeInteger)
        {
            throw new SunderWorkerProtocolException(
                $"Worker envelope property '{propertyName}' must be an integer from 0 through {MaximumSafeInteger}.");
        }
        return result;
    }

    public static int RequiredInt32(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value)
            || value.ValueKind != JsonValueKind.Number
            || !IsCanonicalIntegerToken(value.GetRawText())
            || !value.TryGetInt32(out var result))
        {
            throw new SunderWorkerProtocolException(
                $"Worker envelope property '{propertyName}' must be a signed 32-bit integer.");
        }
        return result;
    }

    public static bool IsCanonicalNonNegativeIntegerToken(string value)
        => value.Length > 0
           && (value == "0"
               || value[0] is >= '1' and <= '9'
               && value.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0);

    private static bool IsCanonicalIntegerToken(string value)
        => IsCanonicalNonNegativeIntegerToken(value)
           || value.Length > 1
           && value[0] == '-'
           && value[1] is >= '1' and <= '9'
           && value.AsSpan(2).IndexOfAnyExceptInRange('0', '9') < 0;

    public static JsonElement RequiredValue(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            throw new SunderWorkerProtocolException($"Worker envelope is missing property '{propertyName}'.");
        }
        return value;
    }

    public static void RequireOnlyProperties(JsonElement root, params string[] allowedProperties)
    {
        RequireObject(root, "worker envelope");
        var allowed = allowedProperties.ToHashSet(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
            {
                throw new SunderWorkerProtocolException(
                    $"Worker envelope type contains unsupported property '{property.Name}'.");
            }
        }
    }

    public static void RequireObject(JsonElement value, string label)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new SunderWorkerProtocolException($"{label} must be a JSON object.");
        }
    }

    private static void ValidateEnvelopeBounds(
        JsonElement root,
        int bodyBytes,
        WorkerTransportLimits limits)
    {
        RequireObject(root, "worker envelope");
        JsonElement rpcValue = default;
        var hasRpcValue = root.TryGetProperty("request", out rpcValue)
                          || root.TryGetProperty("value", out rpcValue)
                          || TryGetErrorDetails(root, out rpcValue);
        var valueBytes = hasRpcValue
            ? StrictUtf8.GetByteCount(rpcValue.GetRawText())
            : 0;
        if (valueBytes > limits.MaximumRpcValueBytes)
        {
            throw new WorkerTransportResourceException(
                WorkerTransportFailureKind.ValueBytes, "Worker RPC value exceeded the negotiated byte limit.", valueBytes, limits.MaximumRpcValueBytes);
        }
        if (bodyBytes - valueBytes > EnvelopeReserveBytes)
        {
            throw new WorkerTransportResourceException(
                WorkerTransportFailureKind.EnvelopeBytes, "Worker protocol envelope metadata exceeded its reserved byte limit.", bodyBytes - valueBytes, EnvelopeReserveBytes);
        }
        if (hasRpcValue) ValidateValueBounds(rpcValue, limits);
    }

    private static bool TryGetErrorDetails(JsonElement root, out JsonElement details)
    {
        if (root.TryGetProperty("error", out var error)
            && error.ValueKind == JsonValueKind.Object
            && error.TryGetProperty("details", out details))
        {
            return true;
        }
        details = default;
        return false;
    }

    private static void ValidateValueBounds(JsonElement value, WorkerTransportLimits limits)
    {
        var maximum = 0;
        var nodes = 0;
        var pending = new Stack<(JsonElement Value, int Depth)>();
        pending.Push((value, 1));
        while (pending.TryPop(out var item))
        {
            maximum = Math.Max(maximum, item.Depth);
            if (maximum > limits.MaximumValueDepth)
            {
                throw new WorkerTransportResourceException(
                    WorkerTransportFailureKind.ValueDepth, "Worker RPC value exceeded the negotiated depth limit.", maximum, limits.MaximumValueDepth);
            }
            if (++nodes > limits.MaximumValueNodes)
            {
                throw new WorkerTransportResourceException(
                    WorkerTransportFailureKind.ValueNodes, "Worker RPC value exceeded the negotiated node-count limit.", nodes, limits.MaximumValueNodes);
            }
            if (item.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in item.Value.EnumerateArray())
                {
                    pending.Push((child, item.Depth + 1));
                }
            }
            else if (item.Value.ValueKind == JsonValueKind.Object)
            {
                var members = 0;
                foreach (var property in item.Value.EnumerateObject())
                {
                    if (++members > limits.MaximumObjectMembers)
                    {
                        throw new WorkerTransportResourceException(
                            WorkerTransportFailureKind.ObjectMembers, "Worker RPC value exceeded the negotiated object-member limit.", members, limits.MaximumObjectMembers);
                    }
                    pending.Push((property.Value, item.Depth + 1));
                }
            }
        }
    }

    private sealed class BoundedPooledBufferWriter : IBufferWriter<byte>, IDisposable
    {
        private readonly int _capacity;
        private byte[]? _buffer;

        public BoundedPooledBufferWriter(int capacity)
        {
            _capacity = capacity;
            _buffer = ArrayPool<byte>.Shared.Rent(4096);
        }

        public int WrittenCount { get; private set; }
        public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, WrittenCount);

        public void Advance(int count)
        {
            if (count < 0 || count > _capacity - WrittenCount)
            {
                throw new WorkerTransportResourceException(
                    WorkerTransportFailureKind.FrameBytes, "Worker protocol frame exceeded the negotiated byte limit.", (long)WrittenCount + count, _capacity);
            }
            WrittenCount += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            EnsureAvailable(sizeHint);
            return _buffer.AsMemory(WrittenCount);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            EnsureAvailable(sizeHint);
            return _buffer.AsSpan(WrittenCount);
        }

        public void Dispose()
        {
            if (_buffer is null) return;
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = null;
        }

        private void EnsureAvailable(int sizeHint)
        {
            if (sizeHint < 0) throw new ArgumentOutOfRangeException(nameof(sizeHint));
            if (sizeHint == 0) sizeHint = 1;
            if (_buffer is not null && sizeHint <= _buffer.Length - WrittenCount) return;
            // Utf8JsonWriter can request more scratch space than it advances.
            // Preserve the original maximum pool bucket and enforce the exact
            // negotiated limit in Advance, without reserving it on every thread.
            var maximum = System.Numerics.BitOperations.RoundUpToPowerOf2((uint)checked(_capacity + EnvelopeReserveBytes));
            var required = (long)WrittenCount + sizeHint;
            if (_buffer is null || required > maximum)
            {
                throw new WorkerTransportResourceException(
                    WorkerTransportFailureKind.FrameBytes, "Worker protocol frame exceeded the negotiated byte limit.", required, _capacity);
            }
            var next = ArrayPool<byte>.Shared.Rent((int)required);
            WrittenSpan.CopyTo(next);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = next;
        }
    }
}

internal sealed record WorkerTransportLimits(
    int MaximumRpcValueBytes,
    int MaximumValueDepth,
    int MaximumValueNodes,
    int MaximumObjectMembers,
    long MaximumContentReferenceBytes,
    int MaximumFrameBytes,
    int MaximumHeaderBytes,
    int MaximumMessageDepth,
    long MaximumWriteQueueBytes,
    long MaximumStreamQueueBytes) : IWorkerFrameLimits
{
    public static WorkerTransportLimits Create(RuntimeResourcePolicy policy, int maximumHeaderBytes)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (maximumHeaderBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumHeaderBytes));
        }

        return new WorkerTransportLimits(
            policy.MaximumRpcValueBytes,
            policy.MaximumValueDepth,
            policy.MaximumValueNodes,
            policy.MaximumObjectMembers,
            policy.MaximumContentReferenceBytes,
            checked(policy.MaximumRpcValueBytes + SunderWorkerProtocol.EnvelopeReserveBytes),
            maximumHeaderBytes,
            checked(policy.MaximumValueDepth + 8),
            checked((long)policy.MaximumRpcValueBytes * 8),
            checked((long)policy.MaximumRpcValueBytes * 2));
    }
}

internal static class WorkerJson
{
    public static JavaScriptEncoder Encoder { get; } = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        Encoder = Encoder,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };
}

internal class ProcessRuntimeWorkerException : Exception
{
    public ProcessRuntimeWorkerException(string message)
        : base(message)
    {
    }

    public ProcessRuntimeWorkerException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

internal sealed class SunderWorkerProtocolException : ProcessRuntimeWorkerException
{
    public SunderWorkerProtocolException(string message)
        : base(message)
    {
    }

    public SunderWorkerProtocolException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

internal enum WorkerTransportFailureKind
{
    Unknown, FrameEncoding, FrameBytes, EnvelopeBytes, ValueEncoding, ValueBytes,
    ValueDepth, ValueNodes, ObjectMembers, WriteQueueAdmission, WriteQueueClosed,
}

internal sealed class WorkerTransportResourceException : ProcessRuntimeWorkerException
{
    internal WorkerTransportFailureKind Kind { get; }
    internal long? Observed { get; }
    internal long? Limit { get; }

    internal WorkerTransportResourceException(WorkerTransportFailureKind kind, string message,
        long? observed = null, long? limit = null, Exception? innerException = null)
        : base(message, innerException)
    { Kind = kind; Observed = observed; Limit = limit; }

    public WorkerTransportResourceException(string message)
        : base(message)
    {
    }

    public WorkerTransportResourceException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
