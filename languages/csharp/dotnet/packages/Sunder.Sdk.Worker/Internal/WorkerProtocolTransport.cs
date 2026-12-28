using System.Globalization;
using System.Text;
using System.Text.Json;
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

    public ValueTask WriteAsync(byte[] body, Action? onPublishing = null)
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
        return WriteReservedAsync(body, onPublishing);
    }

    private async ValueTask WriteReservedAsync(byte[] body, Action? onPublishing)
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
                // Only the current writer can expose a frame. A queued write
                // or a failed queue reservation cannot release inbound capacity.
                onPublishing?.Invoke();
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
