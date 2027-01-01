using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using Sunder.App.Services;
using Sunder.Runtime.Contracts;
using static Sunder.Companions.CompanionBrowserRules;

namespace Sunder.Companions;

// The authenticated Host resolves the projection. A catalog row, remembered
// view, previous download or locally cached file never authorizes activation.
internal sealed class CompanionPresentation(ICompanionAssetStore? store = null)
{
    internal sealed record Inventory(RuntimeBrowserPage First, RuntimeBrowserView[] Views, RuntimeBrowserFile[] Files);

    // Keep only completed inventories. A new session discovers the current
    // projection from the Host before it can reuse any continuation pages.
    private const int MaxInventories = 64;
    private readonly List<(RememberedHost Host, Inventory Index)> _recent = [];

    internal async Task<Inventory> DiscoverAsync(IRemoteSession session, RuntimeBrowserPresentationKey key,
        CancellationToken token)
    {
        var first = await ReadAsync(session, new(key, null, 0), token);
        var previous = _recent.FindIndex(item => item.Host == session.Host && item.Index.First.Key.PackageId == key.PackageId);
        if (previous >= 0)
        {
            var cached = _recent[previous];
            _recent.RemoveAt(previous);
            if (cached.Index.First.Key == key && cached.Index.First.ProjectionIdentity == first.ProjectionIdentity)
            {
                RequireSamePage(cached.Index.First, first);
                _recent.Add(cached);
                return cached.Index;
            }
        }
        var index = await InspectAsync(session, first, token);
        if (_recent.Count == MaxInventories) _recent.RemoveAt(0);
        _recent.Add((session.Host, index));
        return index;
    }

    internal static async Task<Inventory> InspectAsync(IRemoteSession session, RuntimeBrowserPresentationKey key,
        CancellationToken token)
        => await InspectAsync(session, await ReadAsync(session, new(key, null, 0), token), token);

    private static async Task<Inventory> InspectAsync(IRemoteSession session, RuntimeBrowserPage first,
        CancellationToken token)
    {
        var key = first.Key;
        var views = new List<RuntimeBrowserView>(first.TotalViews);
        var files = new List<RuntimeBrowserFile>(first.TotalFiles);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sizes = new Dictionary<string, int>(StringComparer.Ordinal);
        var total = 0;
        var page = first;
        bool? batches = session.CanPrepare ? null : false;
        while (true)
        {
            if (page.TotalFiles != first.TotalFiles || page.TotalViews != first.TotalViews) throw Invalid();
            foreach (var view in page.Views)
            {
                if (!ids.Add(view.ViewId) || views.Count != 0 && string.CompareOrdinal(views[^1].ViewId, view.ViewId) >= 0)
                    throw Invalid();
                views.Add(view);
            }
            foreach (var file in page.Files)
            {
                if (!paths.Add(file.Name) || files.Count != 0 && string.CompareOrdinal(files[^1].Name, file.Name) >= 0
                    || file.Size > MaxPayloadBytes - total
                    || !sizes.TryAdd(file.Sha256, file.Size) && sizes[file.Sha256] != file.Size)
                    throw Invalid();
                total += file.Size;
                files.Add(file);
            }
            if (views.Count == first.TotalViews && files.Count == first.TotalFiles) break;

            // A non-final reply always covers an integral number of pages.
            // Keep discovery and every live page-zero check small and unchanged.
            var next = Math.Max(views.Count, files.Count) / RuntimeBrowserPage.PageSize;
            var request = new RuntimeBrowserPageRequest(key, first.ProjectionIdentity, next)
            {
                BatchFiles = batches != false && views.Count == first.TotalViews
                    && first.TotalFiles - files.Count > RuntimeBrowserPage.PageSize,
            };
            try
            {
                page = await ReadAsync(session, request, token);
                if (request.BatchFiles) batches = true;
            }
            catch (CompanionRequestException e) when (request.BatchFiles && batches is null
                && e.Code is CompanionMessage.Invalid or CompanionMessage.Unsupported)
            {
                // An older Supervisor or Runtime rejected the first batch.
                // Retry only this exact offset under the same projection.
                batches = false;
                page = await ReadAsync(session, request with { BatchFiles = false }, token);
            }
        }
        var entry = first.Ui?.Entry ?? "index.html";
        if (!files.Any(f => f.Name == entry && f.Size > 0)) throw Invalid();
        if (first.Ui?.Links is { } links && sizes.TryGetValue(links.Sha256, out var size) && size != links.Size)
            throw Invalid();
        return new(first, views.ToArray(), files.ToArray());
    }

    internal static async Task RevalidateAsync(IRemoteSession session, Inventory inventory, CancellationToken token)
    {
        var expected = inventory.First;
        var page = await ReadAsync(session, new(expected.Key, expected.ProjectionIdentity, 0), token);
        RequireSamePage(expected, page);
    }

    private static void RequireSamePage(RuntimeBrowserPage expected, RuntimeBrowserPage page)
    {
        if (page.TotalFiles != expected.TotalFiles || page.TotalViews != expected.TotalViews || page.Ui != expected.Ui
            || !page.Views.SequenceEqual(expected.Views) || !page.Files.SequenceEqual(expected.Files)) throw Invalid();
    }

    internal async Task<BrowserViewLink[]> LinksAsync(IRemoteSession session, Inventory inventory,
        IReadOnlyDictionary<string, byte[]> files, CancellationToken token)
    {
        var first = inventory.First;
        var publicViews = inventory.Views.Where(v => v.ShowInHotbar).Select(v => v.ViewId);
        if (first.Ui is null)
            return files.TryGetValue(BrowserViewLink.FileName, out var bytes)
                ? BrowserViewLink.Read(first.Key.PackageId, publicViews, bytes) : [];
        if (first.Ui.Links is not { } links) return [];
        var metadata = await DownloadAsync(session, new(first, inventory.Views, [links]), static _ => { }, token);
        return BrowserViewLink.Read(first.Key.PackageId, publicViews, metadata[links.Name], portable: true);
    }

    // V2 releases lack an entry module. Supply the shell's own adapter only
    // for that format, outside the verified file cache. Remove at V2 cutover.
    internal static (string Entry, IReadOnlyDictionary<string, byte[]> Files) Module(
        Inventory inventory, IReadOnlyDictionary<string, byte[]> files)
    {
        if (inventory.First.Ui is { } ui) return (ui.Entry, files);
        const string entry = "sunder-bridge-v2.mjs";
        using var module = typeof(CompanionPresentation).Assembly.GetManifestResourceStream("Companion." + entry)
            ?? throw Invalid();
        var bytes = new byte[checked((int)module.Length)];
        module.ReadExactly(bytes);
        var bundle = new Dictionary<string, byte[]>(files, StringComparer.Ordinal);
        if (!bundle.TryAdd(entry, bytes)) throw Invalid();
        return (entry, bundle);
    }

    private static async Task<RuntimeBrowserPage> ReadAsync(IRemoteSession session, RuntimeBrowserPageRequest request,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var page = await session.ReadBrowserPageAsync(request, token);
        token.ThrowIfCancellationRequested();
        return Matches(request, page) ? page : throw Invalid();
    }

    // Framework files are often identical across many packages. A new
    // authenticated inventory must name the same digest and size to reuse
    // one. An unfinished range is specific to its original projection.
    private readonly record struct Source(RuntimeBrowserPresentationKey Key, string Projection);

    private sealed class Download(byte[] data, int offset, Source source)
    {
        internal readonly byte[] Data = data;
        internal Source Origin = source;
        internal int Offset = offset;
        internal long LastUse;
        internal bool NeedsSave;
        internal WeakReference<IRemoteSession>? FailedSave;
    }

    private readonly SemaphoreSlim _gate = new(1);
    private readonly List<Func<bool>> _waiting = [];
    // One LRU budget across all pairings. Even byte-identical files must
    // have been acquired for this enrollment before they can be reused.
    private const int MaxCachedBytes = 96 * 1024 * 1024;
    private readonly Dictionary<(RememberedHost Host, string Digest), Download> _cache = [];
    private long _use;
    private int _bytes;

    // The dispatcher drops only the removed enrollment. Its active selection
    // is cancelled in the same turn, including pending storage and range reads.
    internal void Forget(Guid enrollment) => DropWhere(host => host.Profile.DeviceId == enrollment);

    internal void Retain(IReadOnlySet<RememberedHost> saved) => DropWhere(host => !saved.Contains(host));

    private void DropWhere(Func<RememberedHost, bool> removed)
    {
        _recent.RemoveAll(item => removed(item.Host));
        foreach (var key in _cache.Keys.Where(key => removed(key.Host)).ToArray()) Remove(key);
    }

    private void Remove((RememberedHost Host, string Digest) key)
    {
        if (!_cache.Remove(key, out var entry)) return;
        _bytes -= entry.Data.Length;
#if BROWSER
        Browser.BrowserCompanionSurface.ReleaseAsset(entry.Data);
#endif
    }

    // The menu and a projection can name the same artwork. As with a disk
    // read, the caller must verify the bytes against the current declaration.
    internal byte[]? CompletedFile(RememberedHost host, string digest, int size)
    {
        if (!_cache.TryGetValue((host, digest), out var item) || item.Data.Length != size || item.Offset != size)
            return null;
        item.LastUse = ++_use;
        return item.Data;
    }

    // Desktop has no persistent asset store. Keep verified menu artwork in
    // spare cache space without displacing an in-flight presentation transfer.
    internal void RememberArtwork(RememberedHost host, string digest, byte[] data)
    {
        if (store is not null || data.Length > MaxCachedBytes - _bytes || _cache.Count >= ICompanionAssetStore.MaxEntries)
            return;
        if (_cache.TryAdd((host, digest), new(data, data.Length, default) { LastUse = ++_use }))
            _bytes += data.Length;
    }

    // At most one group belongs to the current holder of the transfer gate.
    // Drop unread results on yield, cancellation or failure. A large file is
    // read alone, up to the normal per-file limit.
    private sealed class AssetReads(CompanionPresentation owner, ICompanionAssetBatchStore batch, RememberedHost host,
        RuntimeBrowserFile[] files) : IDisposable
    {
        private int _end;
        private readonly HashSet<string> _requested = new(StringComparer.Ordinal);
        private ICompanionAssetBatch? _saved;

        public void Dispose() => ReleaseGroup();

        private void ReleaseGroup()
        {
            _saved?.Dispose();
            _saved = null;
        }

        internal async Task<byte[]?> ReadAsync(int index, CancellationToken token)
        {
            var file = files[index];
            if (index < _end)
            {
                // This sibling may have been in memory when we requested
                // the group, then evicted or rejected as a partial download
                // from another projection. It still merits a disk lookup.
                if (!_requested.Contains(file.Sha256))
                    return await batch.ReadAsync(host, file.Sha256, file.Size, token);
            }
            else
            {
                ReleaseGroup();
                _requested.Clear();
                _end = index;
                var bytes = 0;
                while (_end < files.Length && _end - index < 32)
                {
                    if (_end > index && bytes + files[_end].Size > 8 * 1024 * 1024) break;
                    bytes += files[_end++].Size;
                }
                var group = files[index.._end].Where(f => !owner._cache.ContainsKey((host, f.Sha256))
                    && _requested.Add(f.Sha256)).ToArray();
                _saved = await batch.ReadBatchAsync(host, group, token);
            }
            token.ThrowIfCancellationRequested();
            var data = _saved?.Take(file);
            if (index + 1 == _end) ReleaseGroup();
            return data;
        }
    }

    private async Task<Download> GetAsync(RememberedHost host, Source source, RuntimeBrowserFile file,
        AssetReads? reads, int index, CancellationToken token)
    {
        var key = (host, file.Sha256);
        if (_cache.TryGetValue(key, out var hit) && hit.Data.Length == file.Size
            && (hit.Offset == file.Size || hit.Origin == source)) return hit;
        Remove(key);
        while (_bytes + file.Size > MaxCachedBytes || _cache.Count >= ICompanionAssetStore.MaxEntries)
            Remove(_cache.MinBy(pair => pair.Value.LastUse).Key);
        byte[]? saved = null;
        if (store is not null)
        {
            try
            {
                saved = reads is null ? await store.ReadAsync(host, file.Sha256, file.Size, token)
                    : await reads.ReadAsync(index, token);
            }
            catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { }
            token.ThrowIfCancellationRequested();
        }
        _bytes += file.Size;
        return _cache[key] = saved?.Length == file.Size
            ? new(saved, file.Size, source) : new(new byte[file.Size], 0, source);
    }

    private static async Task ReadBlockAsync(IRemoteSession session, RuntimeBrowserChunkRequest request,
        byte[] data, int count, CancellationToken token)
    {
        // Reserve a disjoint extent before dispatch so that a plain reply to
        // an incompressible block never shifts any other outstanding request.
        var end = request.Offset + count;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            RuntimeBrowserChunk chunk;
            try { chunk = await session.ReadBrowserChunkAsync(request, token); }
            catch (CompanionRequestException e) when (request.AcceptZlib && session.ZlibRanges is null
                && e.Code is CompanionMessage.Invalid or CompanionMessage.Unsupported)
            {
                // Only a rejection of the first request can select the old
                // format. Retry at the same offset under the same projection.
                session.ZlibRanges = false;
                request = request with { AcceptZlib = false };
                continue;
            }
            token.ThrowIfCancellationRequested();
            if (!Matches(request, chunk) || chunk.FileSize != data.Length) throw Invalid();
            if (request.AcceptZlib && session.ZlibRanges is null) session.ZlibRanges = true;
            var destination = data.AsSpan(request.Offset, end - request.Offset);
            if (chunk.Zlib)
            {
                using var decoder = new ZLibDecoder();
                if (decoder.Decompress(chunk.Data.Span, destination, out var used, out var written) != OperationStatus.Done
                    || used != chunk.Data.Length || written != destination.Length) throw Invalid();
                return;
            }
            if (chunk.Data.Length > destination.Length) throw Invalid();
            chunk.Data.Span.CopyTo(destination);
            if (chunk.Data.Length == destination.Length) return;
            request = request with { Offset = request.Offset + chunk.Data.Length, AcceptZlib = false };
        }
    }

    private static async Task ReadRangesAsync(IRemoteSession session, RuntimeBrowserPage first, RuntimeBrowserFile file,
        Download item, int end, Action<int> report, Func<bool> shouldYield, CancellationToken token)
    {
        // Keep a small window in flight on a high-latency link. Even when
        // replies arrive out of order, only a verified contiguous prefix is
        // eligible for resumption. Drain the window before releasing _gate.
        var window = Math.Clamp(session.DownloadWindow, 1, CompanionMessage.MaxChunks);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = new Queue<(int Offset, int Count, Task Reply)>(window);
        var next = item.Offset;
        var template = new RuntimeBrowserChunkRequest(first.Key, first.ProjectionIdentity, file.Sha256, next);
        try
        {
            while (item.Offset < end)
            {
                token.ThrowIfCancellationRequested();
                // Stop filling the window as soon as a selected view needs
                // the connection. Finish the ranges already requested.
                while (next < end && pending.Count < window && !shouldYield())
                {
                    var compress = session.CanPrepare && session.ZlibRanges != false && end - next > 1024;
                    var request = template with { Offset = next, AcceptZlib = compress };
                    var count = Math.Min(compress ? RuntimeBrowserChunk.CompressedBlockBytes : RuntimeBrowserChunk.MaxBytes, end - next);
                    pending.Enqueue((next, count, ReadBlockAsync(session, request, item.Data, count, stop.Token)));
                    next += count;
                    // Wait for the first reply before pipelining this format.
                    if (compress && session.ZlibRanges is null) break;
                }
                if (pending.Count == 0) return;
                var (offset, length, reply) = pending.Dequeue();
                await reply;
                token.ThrowIfCancellationRequested();
                if (offset != item.Offset) throw Invalid();
                item.Offset += length;
                report(item.Offset);
            }
        }
        finally
        {
            if (pending.Count != 0)
            {
                stop.Cancel();
                try { await Task.WhenAll(pending.Select(part => part.Reply)); }
                catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { }
            }
        }
    }

    private static ValueTask<bool> VerifiedAsync(RuntimeBrowserFile file, Download item, CancellationToken token)
    {
#if BROWSER
        // A projection can include tens of MiB of shared assemblies. Avoid
        // blocking the shell dispatcher on a synchronous WASM hash per view.
        if (file.Size >= 64 * 1024) return VerifyLargeFileAsync(file, item.Data, token);
#endif
        return ValueTask.FromResult(Convert.ToHexStringLower(SHA256.HashData(item.Data)) == file.Sha256);
    }

#if BROWSER
    private static async ValueTask<bool> VerifyLargeFileAsync(RuntimeBrowserFile file, byte[] bytes, CancellationToken token)
    {
        var digest = await Browser.BrowserProfiles.HashAssetAsync(bytes);
        token.ThrowIfCancellationRequested();
        if (file.Sha256 == digest) return true;
        // A damaged complete entry may be repaired in the same array.
        Browser.BrowserCompanionSurface.ReleaseAsset(bytes);
        return false;
    }
#endif

    private async Task TryReuseModuleAsync(IRemoteSession session, RuntimeBrowserPage first,
        RuntimeBrowserFile file, Download item, Action<int> report, Func<bool> shouldYield, CancellationToken token)
    {
        // Large WASM modules built with the same toolchain can differ only in
        // their initial memory declaration. Try a single complete local copy
        // after reading the new header. Never advance the resumable prefix
        // over guessed bytes unless the entire declared digest matches.
        const int header = CompanionMessage.MaxChunks * RuntimeBrowserChunk.MaxBytes;
        if (file.Size < 1024 * 1024 || !file.Name.EndsWith(".wasm", StringComparison.Ordinal)) return;
        var candidate = _cache.Where(pair => pair.Key.Host == session.Host).Select(pair => pair.Value)
            .Where(other => other.Data.Length == file.Size && other.Offset == file.Size)
            .MaxBy(other => other.LastUse);
        if (candidate is null) return;
        await ReadRangesAsync(session, first, file, item, header, report, shouldYield, token);
        if (item.Offset < header) return;
        candidate.Data.AsSpan(header).CopyTo(item.Data.AsSpan(header));
        if (await VerifiedAsync(file, item, token)) item.Offset = file.Size;
    }

    private async Task<Download?> ReadFileAsync(IRemoteSession session, RuntimeBrowserPage first, Source source,
        RuntimeBrowserFile file, Download item, Action<int> report, Func<bool> shouldYield, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var resumed = item.Offset > 0 && item.Offset < file.Size;
        if (item.Offset == file.Size)
        {
            if (await VerifiedAsync(file, item, token)) return item;
            if (file.Size == 0) throw Invalid();
            // A damaged complete entry gets one clean transfer.
            item.Offset = 0;
            item.Origin = source;
        }
        // A sibling may fail after this file completes. Remember to persist
        // it once a subsequent attempt verifies and accepts the same bytes.
        item.NeedsSave = true;
        if (!resumed) await TryReuseModuleAsync(session, first, file, item, report, shouldYield, token);
        while (item.Offset < file.Size)
        {
            await ReadRangesAsync(session, first, file, item, file.Size, report, shouldYield, token);
            if (item.Offset < file.Size) return null;
            if (await VerifiedAsync(file, item, token)) break;
            item.Offset = 0;
            // A resumed prefix can also be damaged. Retry only that case.
            if (!resumed) throw Invalid();
            resumed = false;
        }
        return item;
    }

    // Share the existing range budget across adjacent small files. Reserve for
    // the entire file, even if it might be on disk: a damaged entry can require
    // a full read. The first compression probe and large modules run alone.
    private int WindowSize(IRemoteSession session, RuntimeBrowserFile[] files, int start)
    {
        if (!session.CanPrepare || session.ZlibRanges is null || session.DownloadWindow <= 1
            || _cache.ContainsKey((session.Host, files[start].Sha256))) return 1;
        var remaining = Math.Min(session.DownloadWindow, CompanionMessage.MaxChunks);
        var block = session.ZlibRanges == true ? RuntimeBrowserChunk.CompressedBlockBytes : RuntimeBrowserChunk.MaxBytes;
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        for (var i = start; i < files.Length; i++)
        {
            var file = files[i];
            remaining -= Math.Max(1, (file.Size + block - 1) / block);
            if (remaining < 0 || _cache.ContainsKey((session.Host, file.Sha256)) || !hashes.Add(file.Sha256)) break;
        }
        return Math.Max(1, hashes.Count);
    }

    private async Task<Download?[]> ReadWindowAsync(IRemoteSession session, Inventory inventory, Source source,
        AssetReads? assets, int start, Action<int> report, Func<bool> shouldYield, CancellationToken token)
    {
        var files = inventory.Files;
        var count = WindowSize(session, files, start);
        var first = await GetAsync(session.Host, source, files[start], assets, start, token);
        first.LastUse = ++_use;
        if (count == 1)
            return [await ReadFileAsync(session, inventory.First, source, files[start], first, report, shouldYield, token)];

        // Only range reads and verification overlap. Allocate and publish in
        // order, and drain every outstanding read before yielding the gate.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var reads = new List<Task<Download?>>(count);
        try
        {
            reads.Add(FetchAsync(files[start], first));
            for (var i = 1; i < count && !shouldYield(); i++)
            {
                stop.Token.ThrowIfCancellationRequested();
                var file = files[start + i];
                var item = await GetAsync(session.Host, source, file, assets, start + i, stop.Token);
                item.LastUse = ++_use;
                reads.Add(FetchAsync(file, item));
            }
        }
        catch
        {
            stop.Cancel();
            await Task.WhenAll(reads);
            throw;
        }
        return await Task.WhenAll(reads);

        async Task<Download?> FetchAsync(RuntimeBrowserFile file, Download item)
        {
            try { return await ReadFileAsync(session, inventory.First, source, file, item, static _ => { }, shouldYield, stop.Token); }
            catch { stop.Cancel(); throw; }
        }
    }

    private async Task SaveWindowAsync(IRemoteSession session, Inventory inventory, int start, Download?[] reads,
        CancellationToken token)
    {
        if (store is null) return;
        foreach (var item in reads)
        {
            if (item is null) break;
            var file = inventory.Files[start++];
            if (!item.NeedsSave || item.FailedSave is { } failed && failed.TryGetTarget(out var prior)
                && ReferenceEquals(prior, session)) continue;
            token.ThrowIfCancellationRequested();
            try
            {
                await store.SaveAsync(session.Host, file.Sha256, item.Data, token);
                item.NeedsSave = false;
                item.FailedSave = null;
            }
            catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
            {
                // Retry on reconnect without keeping a connection alive
                // or hitting unavailable storage once per prepared view.
                token.ThrowIfCancellationRequested();
                item.FailedSave = new(session);
            }
            token.ThrowIfCancellationRequested();
        }
    }

    internal async Task<IReadOnlyDictionary<string, byte[]>> DownloadAsync(IRemoteSession session, Inventory inventory,
        Action<int> progress, CancellationToken token, Func<bool>? selected = null)
    {
        var source = new Source(inventory.First.Key, inventory.First.ProjectionIdentity);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var total = inventory.Files.Sum(f => f.Size);
        var received = 0;
        var percent = -1;
        void Report(int count)
        {
            var value = (int)(100L * (received + count) / total);
            if (value > percent) progress(percent = value);
        }
        // Selection can change while a transfer is queued or already running.
        // A parked view must not hold up an opening for a whole projection.
        selected ??= static () => true;
        bool ShouldYield()
        {
            if (selected()) return false;
            lock (_waiting) return _waiting.Any(visible => visible());
        }
        while (result.Count < inventory.Files.Length)
        {
            lock (_waiting) _waiting.Add(selected);
            try { await _gate.WaitAsync(token); }
            finally { lock (_waiting) _waiting.Remove(selected); }
            try
            {
                if (ShouldYield()) continue;
                await RevalidateAsync(session, inventory, token);
                using var assets = store is ICompanionAssetBatchStore batch ? new AssetReads(this, batch, session.Host, inventory.Files) : null;
                Task<Download?[]> ReadNextAsync()
                    => ReadWindowAsync(session, inventory, source, assets, result.Count, Report, ShouldYield, token);
                Task<Download?[]>? next = null;
                while (result.Count < inventory.Files.Length && !ShouldYield())
                {
                    token.ThrowIfCancellationRequested();
                    var start = result.Count;
                    var reads = await (next ?? ReadNextAsync());
                    next = null;
                    foreach (var item in reads)
                    {
                        if (item is null) break;
                        token.ThrowIfCancellationRequested();
                        var file = inventory.Files[result.Count];
                        result.Add(file.Name, item.Data);
                        received += file.Size;
                        Report(0);
                    }
                    if (store is null || !reads.Any(item => item?.NeedsSave == true)) continue;

                    // Queue the next cache lookup ahead of the write transaction
                    // so a miss can transfer while the verified files commit.
                    // Avoid reusing a digest mid-save. Drain both operations
                    // before yielding, retrying or releasing the gate.
                    if (result.Count < inventory.Files.Length && !ShouldYield()
                        && !_cache.ContainsKey((session.Host, inventory.Files[result.Count].Sha256)))
                        next = ReadNextAsync();
                    var commit = SaveWindowAsync(session, inventory, start, reads, token);
                    if (next is null) await commit;
                    else await Task.WhenAll(next, commit);
                }
            }
            finally { _gate.Release(); }
        }
        await RevalidateAsync(session, inventory, token);
        return result;
    }

    private static InvalidDataException Invalid() => new("Invalid companion presentation.");
}
