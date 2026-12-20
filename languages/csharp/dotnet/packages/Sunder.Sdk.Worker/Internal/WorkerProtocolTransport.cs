using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Sunder.Package.Hosting;

namespace Sunder.Sdk.Worker.Internal;

internal sealed class WorkerFrameReader(Stream stream, WorkerLimits limits)
{
    private static readonly WorkerFrameProtocol<WorkerLimits> Protocol = new(
        "Host", static (message, inner) => new WorkerProtocolException(message, inner),
        ValidateEnvelope, requireFiniteNumbers: true);

    public ValueTask<JsonDocument> ReadAsync(CancellationToken cancellationToken)
        => Protocol.ReadAsync(stream, limits, cancellationToken);

    private static void ValidateEnvelope(JsonElement root, int bodyBytes, WorkerLimits limits)
    {
        try
        {
            WorkerJson.ValidateEnvelopeBounds(root, bodyBytes, limits);
        }
        catch (WorkerTransportResourceException exception)
        {
            throw new WorkerProtocolException("Host envelope exceeds the negotiated worker transport limits.", exception);
        }
    }
}

internal sealed class WorkerProtocolOutput
{
    private readonly Stream _stream;
    private readonly WorkerLimits _limits;
    private readonly CancellationToken _stopping;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly object _queueGate = new();
    private int _queuedWrites;
    private long _queuedBytes;

    public WorkerProtocolOutput(Stream stream, WorkerLimits limits, CancellationToken stopping)
    {
        _stream = stream;
        _limits = limits;
        _stopping = stopping;
    }

    public ValueTask WriteAsync(byte[] body)
    {
        if (body.Length == 0 || body.Length > _limits.MaximumFrameBytes)
        {
            throw new WorkerTransportResourceException("Worker protocol frame exceeded the configured limit.");
        }

        lock (_queueGate)
        {
            if (_queuedWrites >= _limits.MaximumWriteQueueMessages
                || body.Length > _limits.MaximumWriteQueueBytes - _queuedBytes)
            {
                throw new WorkerTransportResourceException(
                    "Worker protocol write queue exceeded its count or byte bound.");
            }
            _queuedWrites++;
            _queuedBytes += body.Length;
        }
        return WriteReservedAsync(body);
    }

    private async ValueTask WriteReservedAsync(byte[] body)
    {
        var dequeued = false;
        try
        {
            await _writer.WaitAsync(_stopping).ConfigureAwait(false);
            ReleaseQueueReservation(body.Length);
            dequeued = true;
            try
            {
                var header = Encoding.ASCII.GetBytes(
                    $"Content-Length: {body.Length.ToString(CultureInfo.InvariantCulture)}\r\n\r\n");
                await _stream.WriteAsync(header, _stopping).ConfigureAwait(false);
                await _stream.WriteAsync(body, _stopping).ConfigureAwait(false);
                await _stream.FlushAsync(_stopping).ConfigureAwait(false);
            }
            finally
            {
                _writer.Release();
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or NotSupportedException)
        {
            throw new WorkerProtocolException("Worker protocol output failed.", exception);
        }
        finally
        {
            if (!dequeued) ReleaseQueueReservation(body.Length);
        }
    }

    private void ReleaseQueueReservation(int bodyBytes)
    {
        lock (_queueGate)
        {
            _queuedWrites--;
            _queuedBytes -= bodyBytes;
            if (_queuedWrites < 0 || _queuedBytes < 0)
            {
                throw new InvalidOperationException("Worker write-queue accounting underflowed.");
            }
        }
    }
}

internal sealed class WorkerJsonEventQueue
{
    private readonly Channel<QueuedValue> _channel;
    private readonly int _maximumMessages;
    private readonly long _maximumBytes;
    private readonly object _gate = new();
    private int _queuedMessages;
    private long _queuedBytes;

    public WorkerJsonEventQueue(int maximumMessages, long maximumBytes)
    {
        _maximumMessages = maximumMessages;
        _maximumBytes = maximumBytes;
        _channel = Channel.CreateBounded<QueuedValue>(new BoundedChannelOptions(maximumMessages)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = true,
            AllowSynchronousContinuations = false,
        });
    }

    public WorkerJsonEventQueueRejection? TryWrite(JsonElement value, int bytes)
    {
        lock (_gate)
        {
            var exceededLimit = WorkerJsonEventQueueLimit.None;
            if (_queuedMessages >= _maximumMessages) exceededLimit |= WorkerJsonEventQueueLimit.Count;
            if (bytes > _maximumBytes - _queuedBytes) exceededLimit |= WorkerJsonEventQueueLimit.Bytes;
            if (exceededLimit != WorkerJsonEventQueueLimit.None)
            {
                return new WorkerJsonEventQueueRejection(
                    exceededLimit,
                    _queuedMessages,
                    _queuedBytes,
                    _maximumMessages,
                    _maximumBytes,
                    bytes);
            }
            _queuedMessages++;
            _queuedBytes += bytes;
        }
        if (_channel.Writer.TryWrite(new QueuedValue(value, bytes))) return null;
        Release(bytes);
        throw new InvalidOperationException("Worker event queue rejected an admitted value.");
    }

    public async IAsyncEnumerable<JsonElement> ReadAllAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var item in _channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            Release(item.Bytes);
            yield return item.Value;
        }
    }

    public void Complete() => _channel.Writer.TryComplete();

    public void Fail(Exception exception)
    {
        _channel.Writer.TryComplete(exception);
        while (_channel.Reader.TryRead(out var item)) Release(item.Bytes);
    }

    private void Release(int bytes)
    {
        lock (_gate)
        {
            _queuedMessages--;
            _queuedBytes -= bytes;
            if (_queuedMessages < 0 || _queuedBytes < 0)
            {
                throw new InvalidOperationException("Worker event-queue accounting underflowed.");
            }
        }
    }

    private sealed record QueuedValue(JsonElement Value, int Bytes);
}

[Flags]
internal enum WorkerJsonEventQueueLimit
{
    None = 0,
    Count = 1,
    Bytes = 2,
}

internal readonly record struct WorkerJsonEventQueueRejection(
    WorkerJsonEventQueueLimit Limit,
    int QueuedMessages,
    long QueuedBytes,
    int MaximumMessages,
    long MaximumBytes,
    int IncomingBytes);
