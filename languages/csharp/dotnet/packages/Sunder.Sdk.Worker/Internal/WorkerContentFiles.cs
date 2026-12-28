using System.Buffers;
using Sunder.Sdk.Rpc;

namespace Sunder.Sdk.Worker.Internal;

// File I/O is identical on both sides of a call. Each authority owns its
// cancellation, handle reservation, revocation and release protocol.
internal static class WorkerContentFiles
{
    private const int BufferSize = 128 * 1024;

    internal static async ValueTask<SunderRpcContentReference> RegisterAsync(
        WorkerEnvironment environment, WorkerLimits limits, string prefix, Stream source,
        SunderRpcContentRegistrationOptions options, Func<string, CancellationToken, ValueTask<SunderRpcContentReference>> register,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var root = environment.PackageDataPath ?? throw WorkerInvocationAuthority.ContentPathsUnavailable();
        var directory = Path.Combine(root, "tmp", "sunder-sdk-worker", "rpc-content");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, prefix + "-" + Guid.NewGuid().ToString("N") + ".content");
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            long length = 0;
            await using (file.ConfigureAwait(false))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
                try
                {
                    while (true)
                    {
                        var read = await source.ReadAsync(buffer, token).ConfigureAwait(false);
                        if (read == 0) break;
                        length += read;
                        if (length > limits.MaximumContentBytes)
                            throw new InvalidDataException($"RPC content exceeds the {limits.MaximumContentBytes} byte worker limit.");
                        await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    }
                    await file.FlushAsync(token).ConfigureAwait(false);
                }
                finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
            }
            if (options.Length is { } expected && expected != length)
                throw new InvalidDataException("RPC content length does not match the declared length.");
            token.ThrowIfCancellationRequested();
            return await register(path, token).ConfigureAwait(false);
        }
        finally { WorkerInvocationAuthority.TryDelete(path); }
    }

    internal static WorkerContentReadStream Open(WorkerEnvironment environment, WorkerContentFileHandle handle,
        SunderRpcContentReference reference, IWorkerContentHandleOwner owner, WorkerResourceReservation reservation,
        CancellationToken revocation, Action<WorkerContentReadStream> retain)
    {
        var path = WorkerInvocationAuthority.ResolveHostContentFile(environment, handle.FilePath);
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            if (file.Length != reference.Length)
                throw new WorkerProtocolException("Host RPC content file length does not match its reference.");
            var stream = new WorkerContentReadStream(file, owner, handle.HandleId, reservation, revocation);
            retain(stream);
            return stream;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }
}
