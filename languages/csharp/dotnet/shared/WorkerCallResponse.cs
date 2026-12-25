using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;

namespace Sunder.Package.Hosting;

// A failed stream must never fault a second, unobserved unary task. The Host
// and the Worker each allocate only the receiver that the caller will read.
internal readonly struct WorkerCallResponse(bool streaming, int maximumMessages, long maximumBytes)
{
    private readonly TaskCompletionSource<JsonElement>? _unary = streaming
        ? null : new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly WorkerJsonEventQueue? _events = streaming ? new(maximumMessages, maximumBytes) : null;

    public TaskCompletionSource<JsonElement> Unary => _unary
        ?? throw new InvalidOperationException("A stream has no unary result.");
    public WorkerJsonEventQueue Events => _events
        ?? throw new InvalidOperationException("A unary call has no event queue.");

    // A peer's validated terminal frame follows the events it already sent.
    // Local failures (including overflow and transport loss) abort immediately.
    public void CompleteWithError(Exception error)
    {
        if (_unary is not null) _unary.TrySetException(error);
        else Events.Complete(error);
    }

    public void Fail(Exception error)
    {
        if (_unary is not null) _unary.TrySetException(error);
        else Events.Fail(error);
    }

    public void Cancel(CancellationToken token)
    {
        if (_unary is not null) _unary.TrySetCanceled(token);
        else Events.Fail(new OperationCanceledException(token));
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
        throw new InvalidOperationException("The RPC event queue rejected an admitted value.");
    }

    public async IAsyncEnumerable<JsonElement> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var item in _channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            Release(item.Bytes);
            cancellationToken.ThrowIfCancellationRequested();
            yield return item.Value;
        }
    }

    public void Complete(Exception? error = null) => _channel.Writer.TryComplete(error);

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
                throw new InvalidOperationException("RPC event-queue accounting underflowed.");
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
