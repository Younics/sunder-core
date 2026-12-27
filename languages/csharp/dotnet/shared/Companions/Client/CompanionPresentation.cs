using System.Security.Cryptography;
using Sunder.Runtime.Contracts;
using static Sunder.Companions.CompanionBrowserRules;

namespace Sunder.Companions;

// The authenticated Host resolves the projection. A catalog row, remembered
// view, previous download or locally cached file never authorizes activation.
internal sealed class CompanionPresentation
{
    internal sealed record Inventory(RuntimeBrowserPage First, RuntimeBrowserView[] Views, RuntimeBrowserFile[] Files);

    internal static async Task<Inventory> InspectAsync(IRemoteSession session, RuntimeBrowserPresentationKey key,
        CancellationToken token)
    {
        var first = await ReadAsync(session, new(key, null, 0), token);
        var views = new List<RuntimeBrowserView>(first.TotalViews);
        var files = new List<RuntimeBrowserFile>(first.TotalFiles);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sizes = new Dictionary<string, int>(StringComparer.Ordinal);
        var total = 0;
        for (var i = 0; i * RuntimeBrowserPage.PageSize < Math.Max(first.TotalViews, first.TotalFiles); ++i)
        {
            var page = i == 0 ? first : await ReadAsync(session, new(key, first.ProjectionIdentity, i), token);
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
        }
        if (!files.Any(f => f.Name == "index.html" && f.Size > 0)) throw Invalid();
        return new(first, views.ToArray(), files.ToArray());
    }

    internal static async Task RevalidateAsync(IRemoteSession session, Inventory inventory, CancellationToken token)
    {
        var expected = inventory.First;
        var page = await ReadAsync(session, new(expected.Key, expected.ProjectionIdentity, 0), token);
        if (page.TotalFiles != expected.TotalFiles || page.TotalViews != expected.TotalViews
            || !page.Views.SequenceEqual(expected.Views) || !page.Files.SequenceEqual(expected.Files)) throw Invalid();
    }

    private static async Task<RuntimeBrowserPage> ReadAsync(IRemoteSession session, RuntimeBrowserPageRequest request,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var page = await session.ReadBrowserPageAsync(request, token);
        token.ThrowIfCancellationRequested();
        return Matches(request, page) ? page : throw Invalid();
    }

    // One in-memory projection, including at most one unfinished file. Bytes can
    // survive a reconnect to this enrollment, but grants and view instances cannot.
    private sealed record CacheKey(CompanionProfile Profile, string Package, string Version, string Source, string Projection);
    private sealed class Download(int size)
    {
        internal readonly byte[] Data = new byte[size];
        internal int Offset;
    }

    private readonly SemaphoreSlim _gate = new(1);
    private readonly Dictionary<string, Download> _cache = new(StringComparer.Ordinal);
    private CacheKey? _key;

    internal async Task<IReadOnlyDictionary<string, byte[]>> DownloadAsync(IRemoteSession session, Inventory inventory,
        Action<int> progress, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            await RevalidateAsync(session, inventory, token);
            var key = inventory.First.Key;
            var identity = new CacheKey(session.Host.Profile, key.PackageId, key.Version, key.SourceContentIdentity,
                inventory.First.ProjectionIdentity);
            if (identity != _key) _cache.Clear();
            _key = identity;
            var needed = inventory.Files.Select(f => f.Sha256).ToHashSet(StringComparer.Ordinal);
            foreach (var id in _cache.Keys.Where(k => !needed.Contains(k)).ToArray()) _cache.Remove(id);
            var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var total = inventory.Files.Sum(f => f.Size);
            var received = 0;
            var percent = -1;
            void Report(int count)
            {
                var value = (int)(100L * (received + count) / total);
                if (value != percent) progress(percent = value);
            }
            foreach (var file in inventory.Files)
            {
                token.ThrowIfCancellationRequested();
                if (!_cache.TryGetValue(file.Sha256, out var item) || item.Data.Length != file.Size)
                    _cache[file.Sha256] = item = new(file.Size);
                var reuse = item.Offset > 0;
                while (true)
                {
                    while (item.Offset < file.Size)
                    {
                        token.ThrowIfCancellationRequested();
                        var request = new RuntimeBrowserChunkRequest(key, identity.Projection, file.Sha256, item.Offset);
                        var chunk = await session.ReadBrowserChunkAsync(request, token);
                        token.ThrowIfCancellationRequested();
                        if (!Matches(request, chunk) || chunk.FileSize != file.Size) throw Invalid();
                        chunk.Data.Span.CopyTo(item.Data.AsSpan(item.Offset));
                        item.Offset += chunk.Data.Length;
                        Report(item.Offset);
                    }
                    if (Convert.ToHexStringLower(SHA256.HashData(item.Data)) == file.Sha256) break;
                    item.Offset = 0;
                    // Repair corrupt cached bytes once. A fresh mismatch fails closed.
                    if (!reuse) throw Invalid();
                    reuse = false;
                }
                result.Add(file.Name, item.Data);
                received += file.Size;
                Report(0);
            }
            await RevalidateAsync(session, inventory, token);
            return result;
        }
        finally { _gate.Release(); }
    }

    private static InvalidDataException Invalid() => new("Invalid companion presentation.");
}
