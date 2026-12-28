using Sunder.Companions;
using Sunder.Runtime.Contracts;

namespace Sunder.Runtime.Host.Services;

// Authenticated Desktop access. The companion channel cannot call these
// operations, obtain transfer handles or read the contents of a saved file.
internal sealed class StackLibraryOperations(RuntimeStackLibrary library, RuntimeContentTransferStore transfers,
    RuntimeSessionOwner sessions)
{
    public async Task<RuntimeStackLibrarySnapshot> ListAsync(CancellationToken token)
        => new(sessions.Stamp.RuntimeInstanceId, (await library.ListAsync(token)).Select(Describe).ToArray());

    public async Task<RuntimeStackLibraryItem> SaveAsync(RuntimeStackLibrarySave request, CancellationToken token)
    {
        var stamp = sessions.Stamp;
        if (request.RuntimeInstanceId != stamp.RuntimeInstanceId || !CompanionManagementRules.StackId(request.Id)
            || !CompanionBrowserRules.Hash(request.Sha256) || !Guid.TryParseExact(request.UploadId, "N", out _))
            throw Changed();
        var lease = transfers.AcquireUpload(request.UploadId, RuntimeUploadKind.Stack, stamp.SessionGeneration, consume: true)
            ?? throw Changed();
        try
        {
            if (lease.ContentHash != request.Sha256) throw Changed();
            return Describe(await library.SaveAsync(lease, request.Id, null, token));
        }
        finally { transfers.ReleaseUpload(lease); }
    }

    public async Task<ContentDownloadDescriptor> OpenAsync(RuntimeStackLibrarySelection request, CancellationToken token)
    {
        var item = await SelectAsync(request, token);
        var generation = sessions.Generation;
        var upload = await library.UploadAsync(item, generation, token);
        var lease = transfers.AcquireUpload(upload.UploadId, RuntimeUploadKind.Stack, generation, consume: true)
            ?? throw Changed();
        try
        {
            token.ThrowIfCancellationRequested();
            return transfers.RegisterDownload(lease.FilePath, lease.ContentHash, lease.Length, "stack.sunderstack",
                "application/vnd.sunder.stack", generation);
        }
        catch
        {
            transfers.ReleaseUpload(lease);
            throw;
        }
    }

    public async Task<RuntimeStackLibraryItem> RemoveAsync(RuntimeStackLibrarySelection request, CancellationToken token)
    {
        var item = await SelectAsync(request, token);
        await library.RemoveAsync(item, token);
        return Describe(item);
    }

    private async Task<SavedStack> SelectAsync(RuntimeStackLibrarySelection request, CancellationToken token)
    {
        if (request.RuntimeInstanceId != sessions.Stamp.RuntimeInstanceId || !CompanionManagementRules.StackId(request.Id))
            throw Changed();
        var item = await library.FindAsync(request.Id, token);
        return item.Revision == request.Revision ? item : throw Changed();
    }

    private static RuntimeStackLibraryItem Describe(SavedStack item)
        => new(item.Id, item.Name, item.Revision, item.Sha256, item.Bytes, item.Packages, item.Fragments, item.MarketplaceRevision);

    private static RuntimeConflictException Changed() => new("Refresh the Host library and choose the Stack again.");
}
