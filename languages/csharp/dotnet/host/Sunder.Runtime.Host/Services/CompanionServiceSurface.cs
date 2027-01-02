using System.Text.Json;
using System.Threading.Channels;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Rpc;
using static Sunder.Runtime.Contracts.RuntimeBrowserServiceFrame;
using static Sunder.Runtime.Host.Services.CompanionBrowserServices;

namespace Sunder.Runtime.Host.Services;

// One receive operation multiplexes all the package's streams. Each stream
// may produce just one item before the recipient asks for another.
internal sealed class CompanionServiceSurface
{
    private sealed class Call(CancellationToken lifetime) : IDisposable
    {
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        internal TaskCompletionSource<ReadOnlyMemory<byte>>? Advance;
        internal int RequestedBytes;
        public void Dispose() => Stop.Dispose();
    }

    private readonly RuntimeRpcAppCallerSession? _caller;
    private readonly CompanionPackageSettings? _settings;
    private readonly CompanionPackageCallbacks? _callbacks;
    private readonly RuntimeRpcBroker _broker;
    private readonly CancellationTokenSource _stop;
    private readonly Channel<RuntimeBrowserServiceFrame> _output = Channel.CreateBounded<RuntimeBrowserServiceFrame>(8);
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly Dictionary<int, Call> _calls = [];
    private readonly MemoryStream _partial = new();
    private int _last;
    private int _reading;
    private int _retired;

    internal Guid Id { get; }
    internal RuntimeBrowserPresentationKey Key { get; }
    internal CancellationToken Lifetime { get; }

    internal CompanionServiceSurface(Guid id, RuntimeBrowserPresentationKey key, RuntimeRpcAppCallerSession? caller,
        RuntimeRpcBroker broker, CancellationToken generation, CompanionPackageSettings? settings = null,
        CompanionPackageCallbacks? callbacks = null)
    {
        if (caller is { BrowserMethods: null }) throw Invalid();
        Id = id;
        Key = key;
        _caller = caller;
        _settings = settings;
        _callbacks = callbacks;
        _broker = broker;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(generation);
        Lifetime = _stop.Token;
        if (callbacks is not null) Lifetime.Register(() => callbacks.Retire(Lifetime));
    }

    internal void Arm(Action expired)
    {
        Lifetime.Register(expired);
        Touch();
    }

    internal void Touch()
    {
        if (Volatile.Read(ref _retired) != 0 || Lifetime.IsCancellationRequested) throw Unavailable();
        _stop.CancelAfter(TimeSpan.FromSeconds(40));
    }

    internal void Retire()
    {
        if (Interlocked.Exchange(ref _retired, 1) != 0) return;
        _caller?.Retire();
        _output.Writer.TryComplete();
        _ = StopAsync();
    }

    private async Task StopAsync()
    {
        try { await RuntimeCancellation.Signal(_stop); }
        finally { _stop.Dispose(); }
    }

    internal void Accept(RuntimeBrowserServiceFrame frame)
    {
        var number = frame.Call;
        if (frame.Kind == "cancel")
        {
            lock (_calls)
            {
                if (number > _last || Volatile.Read(ref _retired) != 0) throw Invalid();
                if (_calls.TryGetValue(number, out var pending)) _ = RuntimeCancellation.Signal(pending.Stop);
            }
            // A start reply may have left the queue before cancellation. The
            // document and start call still identify exactly that pending flow.
            _callbacks?.Retire(Lifetime, number);
            return;
        }
        Call call;
        byte[] bytes;
        lock (_calls)
        {
            if (Volatile.Read(ref _retired) != 0) throw Unavailable();
            if (frame.Kind is "advance" or "supply")
            {
                if (number > _last) throw Invalid();
                if (!_calls.TryGetValue(number, out var pending)) return;
                if ((frame.Kind == "supply") != (pending.RequestedBytes > 0)
                    || frame.Data.Length > pending.RequestedBytes || pending.Advance?.TrySetResult(frame.Data) != true)
                    throw Invalid();
                return;
            }
            if (frame.Kind is not ("part" or "submit") || number != _last + 1
                || _partial.Length + frame.Data.Length > MaxMessageBytes) throw Invalid();
            _partial.Write(frame.Data.Span);
            if (frame.Kind == "part") return;
            if (_calls.Count >= 32) throw Unavailable();
            bytes = _partial.ToArray();
            _partial.SetLength(0);
            _last = number;
            _calls.Add(number, call = new Call(Lifetime));
        }
        _ = RunAsync(number, call, bytes);
    }

    internal async Task<RuntimeBrowserServiceFrame> TakeAsync(CancellationToken token,
        CompanionServiceSurface[]? siblings = null, Task? changed = null)
    {
        if (Interlocked.Exchange(ref _reading, 1) != 0) throw Invalid();
        try
        {
            if (!_output.Reader.TryPeek(out _))
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime);
                // Keep a full rotation within the original observation budget.
                deadline.CancelAfter(TimeSpan.FromSeconds(15d / (1 + (siblings?.Length ?? 0))));
                var waits = new List<Task> { _output.Reader.WaitToReadAsync(deadline.Token).AsTask() };
                if (changed is not null) waits.Add(changed);
                foreach (var sibling in siblings ?? [])
                    waits.Add(sibling._output.Reader.WaitToReadAsync(deadline.Token).AsTask());
                await Task.WhenAny(waits);
                await deadline.CancelAsync();
            }
            token.ThrowIfCancellationRequested();
            Lifetime.ThrowIfCancellationRequested();
            return _output.Reader.TryRead(out var frame) ? frame : new(Id, "idle", 0, default);
        }
        finally { Volatile.Write(ref _reading, 0); }
    }

    private async Task RunAsync(int number, Call call, byte[] bytes)
    {
        var token = call.Stop.Token;
        var outstanding = Task.CompletedTask;
        Task Emit(JsonElement item, CancellationToken streamLifetime) => Exchange(item, 0, streamLifetime);
        Task<ReadOnlyMemory<byte>> RequestInput(int size, CancellationToken streamLifetime)
            => Exchange(JsonSerializer.SerializeToElement(size), size, streamLifetime);
        async Task<ReadOnlyMemory<byte>> Exchange(JsonElement item, int requestedBytes, CancellationToken streamLifetime)
        {
            var advance = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_calls)
            {
                call.RequestedBytes = requestedBytes;
                call.Advance = advance;
            }
            await SendAsync(number, "item", JsonSerializer.SerializeToUtf8Bytes(item), streamLifetime);
            outstanding = advance.Task;
            var data = await advance.Task.WaitAsync(streamLifetime);
            lock (_calls) call.Advance = null;
            return data;
        }
        try
        {
            try
            {
                var message = JsonElement.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
                var operation = message.GetProperty("operation").GetString();
                var result = operation switch
                {
                    "callbacks.start" or "callbacks.status" or "callbacks.cancel" or "callbacks.launch" when _callbacks is not null
                        => await _callbacks.DispatchAsync(number, message, Lifetime, token),
                    "settings.get" or "settings.stored" or "settings.set" or "settings.delete" when _settings is not null
                        => await _settings.DispatchAsync(message, token),
                    _ when _caller is not null => await _broker.DispatchPresentationAsync(_caller, message, Emit, RequestInput, token),
                    _ => throw Invalid(),
                };
                if (result is { } value) await SendAsync(number, operation == "callbacks.launch" ? "launch" : "value",
                    JsonSerializer.SerializeToUtf8Bytes(value), token);
                else await SendAsync(number, "end", default, token);
            }
            catch (SunderRpcException error) when (!token.IsCancellationRequested)
            {
                // The broker has already released its leases. Wait only for
                // the frame to consume the last item before replying again.
                await outstanding.WaitAsync(token);
                var safe = new SunderRpcError(error.Error.Kind, error.Error.Code, "The package service rejected the operation.",
                    error.Error.DispatchState, error.Error.RetrySafety);
                await SendAsync(number, "error", JsonSerializer.SerializeToUtf8Bytes(
                    new { error = safe }, JsonSerializerOptions.Web), token);
            }
            catch (Exception error) when (error is not OutOfMemoryException && !token.IsCancellationRequested)
            {
                await outstanding.WaitAsync(token);
                await SendAsync(number, "failed", default, token);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException && token.IsCancellationRequested) { }
        catch (ChannelClosedException) { }
        finally
        {
            lock (_calls) _calls.Remove(number);
            call.Dispose();
        }
    }

    private async Task SendAsync(int number, string kind, ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        if (bytes.Length > MaxMessageBytes || kind == "launch" && bytes.Length > MaxFragmentBytes) throw Invalid();
        await _write.WaitAsync(token);
        try
        {
            // Once a reply starts, finish it or retire the entire surface.
            // The client discards completed replies for cancelled calls.
            while (bytes.Length > MaxFragmentBytes)
            {
                await _output.Writer.WriteAsync(new(Id, "part", number, bytes[..MaxFragmentBytes]), Lifetime);
                bytes = bytes[MaxFragmentBytes..];
            }
            await _output.Writer.WriteAsync(new(Id, kind, number, bytes), Lifetime);
        }
        finally { _write.Release(); }
    }
}
