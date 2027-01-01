using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Sunder.Runtime.Contracts;
using static Sunder.Companions.CompanionMessage;

namespace Sunder.Companions;

internal sealed class CompanionRequestException(byte code) : IOException(code switch
{
    Invalid => "The Host rejected the request.",
    Conflict => "The selection changed. Read it again before making another change.",
    Stale => "The Runtime changed. Reconnect to the Host.",
    Unsupported => "This Host does not support the requested operation.",
    Cancelled => "The Host cancelled the request.",
    _ => "The Runtime is unavailable.",
})
{
    internal byte Code { get; } = code;
}

// Owns an admitted channel for its entire lifetime. A cancelled call keeps its
// slot until the final reply, even when an already-committed result wins the race.
internal sealed class CompanionApplicationClient : IAsyncDisposable
{
    private readonly CompanionChannel _channel;
    private readonly CancellationTokenSource _closed = new();
    private readonly SemaphoreSlim _writer = new(1);
    private readonly SemaphoreSlim _capacity = new(MaxCalls, MaxCalls);
    private readonly SemaphoreSlim _chunks = new(MaxChunks, MaxChunks);
    private readonly SemaphoreSlim _observers = new(CompanionBrowserRules.MaxSurfaces, CompanionBrowserRules.MaxSurfaces);
    private readonly Dictionary<uint, TaskCompletionSource<CompanionMessage>> _pending = [];
    private readonly Task _reader;
    private uint _last;
    private volatile bool _invalidReply;

    internal CompanionApplicationClient(CompanionChannel channel)
    {
        _channel = channel;
        _reader = ReceiveAsync();
    }

    internal CancellationToken Lifetime => _closed.Token;
    // Cancellation wakes all outstanding observers. Preserve the reason even
    // when an unrelated observer is the first to report the closure to the UI.
    internal bool Rejected => _invalidReply || _channel.Rejected;

    internal Task<RuntimeShellNavigationSnapshot> ReadNavigationAsync(CancellationToken token)
        => CallAsync(ReadNavigation, [], CompanionJson.Strict.RuntimeShellNavigationSnapshot, ValidSnapshot, token);

    internal Task<RuntimeShellNavigationCommit> UpdateNavigationAsync(RuntimeShellNavigationUpdate update, CancellationToken token)
        => CallAsync(UpdateNavigation, JsonSerializer.SerializeToUtf8Bytes(update, CompanionJson.Strict.RuntimeShellNavigationUpdate),
            CompanionJson.Strict.RuntimeShellNavigationCommit, receipt =>
                receipt.MutationId == update.MutationId && receipt.AcceptedRevision == update.ExpectedRevision + 1
                && ValidSnapshot(receipt.Current) && receipt.Current.RuntimeInstanceId == update.RuntimeInstanceId
                && (receipt.Current.Revision > receipt.AcceptedRevision
                    || receipt.Current.Revision == receipt.AcceptedRevision
                    && receipt.Current.LastMutationId == update.MutationId && receipt.Current.Navigation == update.Navigation), token);

    internal Task<RuntimeShellNavigationSnapshot> WaitNavigationAsync(RuntimeShellNavigationSnapshot after, CancellationToken token)
    {
        var cursor = new byte[24];
        after.RuntimeInstanceId.TryWriteBytes(cursor, bigEndian: true, out _);
        BinaryPrimitives.WriteInt64BigEndian(cursor.AsSpan(16), after.SequenceId);
        return CallAsync(WaitNavigation, cursor, CompanionJson.Strict.RuntimeShellNavigationSnapshot,
            result => ValidSnapshot(result) && result.RuntimeInstanceId == after.RuntimeInstanceId
                && result.Revision >= after.Revision && result.SequenceId >= after.SequenceId, token);
    }

    internal Task<RuntimeCompanionPackagePage> ReadPackagesAsync(Guid instance, int page, CancellationToken token)
        => PackagesAsync(instance, page, null, token);

    internal Task<RuntimeCompanionPackagePage> WaitPackagesAsync(RuntimeCompanionPackagePage after, CancellationToken token)
        => PackagesAsync(after.RuntimeInstanceId, after.Page, after, token);

    internal Task<RuntimeCompanionMenuPage> ReadMenuAsync(RuntimeCompanionMenuRequest request, CancellationToken token)
    {
        if (!CompanionMenuRules.Valid(request)) throw InvalidMessage();
        return CallAsync(ReadMenu, JsonSerializer.SerializeToUtf8Bytes(request, CompanionJson.Strict.RuntimeCompanionMenuRequest),
            CompanionJson.Strict.RuntimeCompanionMenuPage, result => CompanionMenuRules.Matches(request, result), token);
    }

    internal static bool FitsManagementRequest(RuntimeCompanionManagementRequest request)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, CompanionJson.Strict.RuntimeCompanionManagementRequest);
        try { return bytes.Length <= 4096; }
        finally { Array.Clear(bytes); }
    }

    internal async Task<RuntimeCompanionManagementResult> ManageAsync(RuntimeCompanionManagementRequest request, CancellationToken token)
    {
        if (!CompanionManagementRules.Valid(request)) throw InvalidMessage();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, CompanionJson.Strict.RuntimeCompanionManagementRequest);
        try
        {
            if (bytes.Length > 4096) throw InvalidMessage();
            return await CallAsync(Manage, bytes, CompanionJson.Strict.RuntimeCompanionManagementResult,
                result => CompanionManagementRules.Matches(request, result), token).ConfigureAwait(false);
        }
        finally { if (request.Answers is not null) Array.Clear(bytes); }
    }

    internal Task<RuntimeBrowserPage> ReadBrowserPageAsync(RuntimeBrowserPageRequest request, CancellationToken token)
    {
        if (!CompanionBrowserRules.Valid(request)) throw InvalidMessage();
        return CallAsync(ReadBrowserPage, JsonSerializer.SerializeToUtf8Bytes(request, CompanionJson.Strict.RuntimeBrowserPageRequest),
            CompanionJson.Strict.RuntimeBrowserPage, result => CompanionBrowserRules.Matches(request, result), token);
    }

    internal Task<RuntimeBrowserChunk> ReadBrowserChunkAsync(RuntimeBrowserChunkRequest request, CancellationToken token)
    {
        if (!CompanionBrowserRules.Valid(request)) throw InvalidMessage();
        return CallAsync(ReadBrowserChunk, JsonSerializer.SerializeToUtf8Bytes(request, CompanionJson.Strict.RuntimeBrowserChunkRequest),
            CompanionJson.Strict.RuntimeBrowserChunk, result => CompanionBrowserRules.Matches(request, result), token);
    }

    internal Task<RuntimeBrowserServiceFrame> ExchangeAsync(RuntimeBrowserServiceFrame frame, CancellationToken token)
    {
        if (!CompanionBrowserRules.Valid(frame)) throw InvalidMessage();
        var type = CompanionJson.Strict.RuntimeBrowserServiceFrame;
        if (frame.Kind == "observe")
            return CallAsync(ObserveBrowserService, frame.SurfaceId.ToByteArray(bigEndian: true), type,
                result => CompanionBrowserRules.Matches(frame, result), token);
        return CallAsync(BrowserService, JsonSerializer.SerializeToUtf8Bytes(frame, type), type,
            result => CompanionBrowserRules.Matches(frame, result), token);
    }

    internal async Task<bool> SupportsPreloadingAsync(CancellationToken token)
    {
        try
        {
            await ExchangeAsync(new(Guid.NewGuid(), "preload", 0, default), token).ConfigureAwait(false);
            return true;
        }
        catch (CompanionRequestException error) when (error.Code is Invalid or Unsupported)
        {
            // Earlier Supervisors reject the unknown kind on their existing
            // service route. Never send a new message code to those peers.
            return false;
        }
    }

    private Task<RuntimeCompanionPackagePage> PackagesAsync(Guid instance, int page,
        RuntimeCompanionPackagePage? after, CancellationToken token)
    {
        if (instance == Guid.Empty || page < 0) throw InvalidMessage();
        var body = new byte[after is null ? 20 : 28];
        instance.TryWriteBytes(body, bigEndian: true, out _);
        if (after is not null) BinaryPrimitives.WriteInt64BigEndian(body.AsSpan(16), after.SequenceId);
        BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(^4), page);
        return CallAsync(after is null ? ReadPackages : WaitPackages, body, CompanionJson.Strict.RuntimeCompanionPackagePage,
            result => result.RuntimeInstanceId == instance && CompanionPackageRules.ValidPage(result, page)
                && (after is null || result.SequenceId >= after.SequenceId && result.SessionGeneration >= after.SessionGeneration), token);
    }

    private static bool ValidSnapshot(RuntimeShellNavigationSnapshot snapshot)
        => snapshot.RuntimeInstanceId != Guid.Empty && snapshot.SequenceId >= 0 && snapshot.Navigation is not null
            && (snapshot.Revision == 0 ? snapshot.LastMutationId is null
                : snapshot.Revision > 0 && snapshot.LastMutationId is { } id && id != Guid.Empty);

    private async Task<T> CallAsync<T>(byte code, byte[] body, JsonTypeInfo<T> resultType,
        Func<T, bool> validate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (body.Length > MaxBytes) throw InvalidMessage();
        var capacity = code switch
        {
            ReadBrowserChunk => _chunks,
            ObserveBrowserService => _observers,
            _ => _capacity,
        };
        if (!await capacity.WaitAsync(0, token).ConfigureAwait(false))
            throw new InvalidOperationException("Too many active companion requests.");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
            deadline.CancelAfter(TimeSpan.FromSeconds(40));
            var completion = new TaskCompletionSource<CompanionMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            uint id;
            using (var admission = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token))
                await _writer.WaitAsync(admission.Token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                lock (_pending)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    id = checked(++_last);
                    _pending.Add(id, completion);
                }
                // Cancellation between fragments would corrupt every other call.
                // Finish the write or retire the connection.
                await SendAsync(new(code, id, body), deadline.Token).ConfigureAwait(false);
            }
            finally { _writer.Release(); }

            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
            CompanionMessage reply;
            try { reply = await completion.Task.WaitAsync(waiting.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested && !deadline.IsCancellationRequested)
            {
                try
                {
                    using var drain = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                    drain.CancelAfter(TimeSpan.FromSeconds(5));
                    await _writer.WaitAsync(drain.Token).ConfigureAwait(false);
                    try
                    {
                        if (!completion.Task.IsCompleted)
                            await SendAsync(new(Cancel, id, []), drain.Token).ConfigureAwait(false);
                    }
                    finally { _writer.Release(); }
                    await completion.Task.WaitAsync(drain.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is OperationCanceledException or IOException or WebSocketException
                    or ObjectDisposedException) { Close(); }
                throw new OperationCanceledException(token);
            }
            catch (OperationCanceledException)
            {
                Close();
                throw;
            }
            token.ThrowIfCancellationRequested();
            Lifetime.ThrowIfCancellationRequested();
            if (reply.Code != Ok) throw new CompanionRequestException(reply.Code);
            try
            {
                var result = JsonSerializer.Deserialize(reply.Body, resultType);
                return result is not null && validate(result) ? result : throw InvalidMessage();
            }
            catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException)
            {
                _invalidReply = true;
                Close();
                throw InvalidMessage();
            }
        }
        finally { capacity.Release(); }
    }

    private async Task SendAsync(CompanionMessage message, CancellationToken token)
    {
        try { await message.WriteAsync(_channel.WriteAsync, token).ConfigureAwait(false); }
        catch
        {
            Close();
            throw;
        }
    }

    private async Task ReceiveAsync()
    {
        try
        {
            while (true)
            {
                var first = await _channel.ReadAsync(Lifetime).ConfigureAwait(false);
                var reply = await CompanionMessage.ReadAsync(first, false, ct => _channel.ReadAsync(ct), Lifetime)
                    .ConfigureAwait(false);
                lock (_pending)
                {
                    if (!_pending.Remove(reply.Id, out var completion)) throw InvalidMessage();
                    completion.SetResult(reply);
                }
            }
        }
        catch (InvalidDataException) { _invalidReply = true; }
        catch (Exception error) when (error is OperationCanceledException or IOException or WebSocketException
            or ObjectDisposedException) { }
        finally
        {
            Close();
            lock (_pending)
            {
                foreach (var call in _pending.Values) call.TrySetCanceled(Lifetime);
                _pending.Clear();
            }
        }
    }

    private void Close()
    {
        _channel.Dispose();
        _closed.Cancel();
    }

    public async ValueTask DisposeAsync()
    {
        Close();
        await _reader.ConfigureAwait(false);
    }
}
