using System.IO.Compression;
using Sunder.Companions;
using Sunder.Runtime.Contracts;
using static Sunder.Runtime.Host.Services.CompanionBrowserAccess;

namespace Sunder.Runtime.Host.Services;

internal sealed class CompanionBrowserDelivery(CompanionBrowserAccess access, BrowserPresentationSource source)
{
    // Keep inventories separate from the two payloads (at most 128 MiB).
    // Checking a live view must not evict another package's transfer or go
    // back to the Registry just because the files have left memory.
    private readonly SemaphoreSlim _loading = new(1);
    private readonly List<Payload> _recent = [];
    private readonly List<Inventory> _inventories = [];

    private sealed record Inventory(RuntimeBrowserPresentationKey Key, InstalledPackageRecord Installed, string Identity,
        RuntimeBrowserView[] Views, RuntimeBrowserFile[] Files);
    private sealed record Payload(Inventory Index, Dictionary<string, byte[]> Bytes);

    internal async Task RequireViewAsync(RuntimeBrowserPageRequest request, string viewId, CancellationToken token)
    {
        if (request.ProjectionIdentity is null || request.Page != 0 || !CompanionBrowserRules.Valid(request)) throw Invalid();
        var payload = await InspectAsync(request.Key, request.ProjectionIdentity, token);
        if (!payload.Views.Any(view => view.ViewId == viewId)) throw Invalid();
    }

    internal async Task<RuntimeBrowserPage> PageAsync(RuntimeBrowserPageRequest request, CancellationToken token)
    {
        if (!CompanionBrowserRules.Valid(request)) throw Invalid();
        var payload = await InspectAsync(request.Key, request.ProjectionIdentity, token);
        var start = request.Page * RuntimeBrowserPage.PageSize;
        if (start >= Math.Max(payload.Files.Length, payload.Views.Length)
            || request.BatchFiles && start < payload.Views.Length) throw Invalid();
        var limit = request.BatchFiles ? RuntimeBrowserPage.FileBatchSize : RuntimeBrowserPage.PageSize;
        return new(request.Key, payload.Identity, request.Page, payload.Views.Length, payload.Files.Length,
            payload.Views.Skip(start).Take(RuntimeBrowserPage.PageSize).ToArray(),
            payload.Files.Skip(start).Take(limit).ToArray());
    }

    internal async Task<RuntimeBrowserChunk> ChunkAsync(RuntimeBrowserChunkRequest request, CancellationToken token)
    {
        if (!CompanionBrowserRules.Valid(request)) throw Invalid();
        var current = await access.RequireAsync(request.Key, token);
        var payload = Find(request.Key, current) ?? await LoadAsync(request.Key, request.ProjectionIdentity, token);
        if (payload.Index.Identity != request.ProjectionIdentity) throw Stale();
        if (!payload.Bytes.TryGetValue(request.FileSha256, out var file) || request.Offset >= file.Length) throw Invalid();
        var remaining = file.Length - request.Offset;
        if (request.AcceptZlib && remaining > 1024)
        {
            // Each stream covers exactly one block of one authenticated asset.
            // Avoid a second allocation or a larger reply for incompressible data.
            var count = Math.Min(remaining, RuntimeBrowserChunk.CompressedBlockBytes);
            var encoded = new byte[Math.Min(count - 1, RuntimeBrowserChunk.MaxBytes)];
            if (ZLibEncoder.TryCompress(file.AsSpan(request.Offset, count), encoded, out var length, quality: 3))
                return new(request, file.Length, encoded.AsMemory(0, length)) { Zlib = true };
        }
        return new(request, file.Length, file.AsMemory(request.Offset, Math.Min(remaining, RuntimeBrowserChunk.MaxBytes)));
    }

    private async Task<Inventory> InspectAsync(RuntimeBrowserPresentationKey key, string? projection, CancellationToken token)
    {
        Inventory? inventory;
        try
        {
            var installed = await access.RequireAsync(key, token);
            lock (_recent)
            {
                inventory = _inventories.Find(item => item.Key == key);
                if (inventory is not null)
                {
                    RequireBinding(inventory, installed);
                    _inventories.Remove(inventory);
                    _inventories.Add(inventory);
                }
            }
        }
        catch (RuntimeUnavailableException) when (projection is null)
        {
            // Only a new, unbound discovery may refresh distribution authority.
            // Range reads and already-open views never extend their own lease.
            inventory = null;
        }
        inventory ??= (await LoadAsync(key, projection, token)).Index;
        if (projection is not null && inventory.Identity != projection) throw Stale();
        return inventory;
    }

    private static void RequireBinding(Inventory hit, InstalledPackageRecord installed)
    {
        // RequireAsync already consulted current policy. Renewable policy
        // evidence may change without replacing the installed source.
        if (!ReferenceEquals(hit.Installed, installed)
            && !PackageStorePolicy.CatalogBindingsEqual([hit.Installed], [installed])) throw Stale();
    }

    private Payload? Find(RuntimeBrowserPresentationKey key, InstalledPackageRecord installed)
    {
        lock (_recent)
        {
            var hit = _recent.Find(item => item.Index.Key == key);
            if (hit is null) return null;
            RequireBinding(hit.Index, installed);
            _recent.Remove(hit);
            _recent.Add(hit);
            return hit;
        }
    }

    private async Task<Payload> LoadAsync(RuntimeBrowserPresentationKey key, string? projection, CancellationToken token)
    {
        await _loading.WaitAsync(token);
        try
        {
            // A bound request may have been evicted during the transfer. It
            // can restore the verified bytes only under existing authority.
            var installed = projection is null
                ? await access.AuthorizeAcquisitionAsync(key, token)
                : await access.RequireAsync(key, token);
            if (Find(key, installed) is { } hit) return hit;
            lock (_recent)
            {
                if (_recent.Count == 2) _recent.RemoveAt(0);
            }
            using var presentation = await source.OpenAsync(installed, token);
            if (projection is not null && presentation.Identity != projection) throw Stale();
            var views = presentation.Target.Views!.Select(v => new RuntimeBrowserView(v!.ViewId!,
                    CompanionPackageRules.ValidLabel(v.DisplayName) ? v.DisplayName! : "", v.DefaultPlacement!, v.ShowInHotbar == true))
                .OrderBy(v => v.ViewId, StringComparer.Ordinal).ToArray();
            var files = presentation.Files.OrderBy(f => f.Name, StringComparer.Ordinal)
                .Select(f => new RuntimeBrowserFile(f.Name, checked((int)f.Size), f.Sha256)).ToArray();
            var bytes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var file in files)
                if (!bytes.ContainsKey(file.Sha256)) bytes.Add(file.Sha256, await presentation.ReadAsync(file.Name, token));

            var current = await access.RequireAsync(key, token);
            if (!PackageStorePolicy.CatalogBindingsEqual([installed], [current])
                || installed.Policy?.RegistryOrigin != current.Policy?.RegistryOrigin) throw Stale();
            var result = new Payload(new(key, installed, presentation.Identity, views, files), bytes);
            lock (_recent)
            {
                _inventories.RemoveAll(item => item.Key == key);
                if (_inventories.Count == 64) _inventories.RemoveAt(0);
                _inventories.Add(result.Index);
                _recent.Add(result);
            }
            return result;
        }
        finally { _loading.Release(); }
    }

    private static RuntimeValidationException Invalid() => new("Invalid Browser presentation range.");
}
