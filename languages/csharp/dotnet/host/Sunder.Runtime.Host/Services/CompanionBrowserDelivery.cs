using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Sunder.Companions;
using Sunder.Package.Format;
using Sunder.Runtime.Contracts;
using static Sunder.Runtime.Host.Services.CompanionBrowserAccess;

namespace Sunder.Runtime.Host.Services;

internal sealed class CompanionBrowserDelivery(CompanionBrowserAccess access, BrowserPresentationSource source)
{
    // Keep inventories separate from the two payloads (at most 128 MiB).
    // Checking a live view must not evict another package's transfer.
    private readonly SemaphoreSlim _loading = new(1);
    private readonly List<Payload> _recent = [];
    private readonly List<Inventory> _inventories = [];

    private sealed record Inventory(RuntimeBrowserPresentationKey Key, InstalledPackageRecord? Installed, string Identity,
        RuntimeBrowserView[] Views, RuntimeBrowserFile[] Files, RuntimeBrowserUi? Ui = null, string? Shadow = null);
    private sealed record Payload(Inventory Index, Dictionary<string, ReadOnlyMemory<byte>> Bytes);

    internal async Task RequireViewAsync(RuntimeBrowserPageRequest request, string viewId, CancellationToken token, bool desktop = false)
    {
        if (request.ProjectionIdentity is null || request.Page != 0 || !CompanionBrowserRules.Valid(request)) throw Invalid();
        var payload = await InspectAsync(request.Key, request.ProjectionIdentity, token, desktop);
        if (!payload.Views.Any(view => view.ViewId == viewId)) throw Invalid();
    }

    internal async Task<RuntimeBrowserPage> PageAsync(RuntimeBrowserPageRequest request, CancellationToken token, bool desktop = false)
    {
        if (!CompanionBrowserRules.Valid(request)) throw Invalid();
        var payload = await InspectAsync(request.Key, request.ProjectionIdentity, token, desktop);
        var start = request.Page * RuntimeBrowserPage.PageSize;
        if (start >= Math.Max(payload.Files.Length, payload.Views.Length)
            || request.BatchFiles && start < payload.Views.Length) throw Invalid();
        var limit = request.BatchFiles ? RuntimeBrowserPage.FileBatchSize : RuntimeBrowserPage.PageSize;
        return new(request.Key, payload.Identity, request.Page, payload.Views.Length, payload.Files.Length,
            payload.Views.Skip(start).Take(RuntimeBrowserPage.PageSize).ToArray(),
            payload.Files.Skip(start).Take(limit).ToArray()) { Ui = start == 0 ? payload.Ui : null };
    }

    internal async Task<RuntimeBrowserChunk> ChunkAsync(RuntimeBrowserChunkRequest request, CancellationToken token, bool desktop = false)
    {
        if (!CompanionBrowserRules.Valid(request)) throw Invalid();
        var current = await access.RequireAsync(request.Key, token, desktop);
        var payload = Find(request.Key, current) ?? await LoadAsync(request.Key, request.ProjectionIdentity, token, desktop);
        if (payload.Index.Identity != request.ProjectionIdentity) throw Stale();
        ReadOnlyMemory<byte> file;
        lock (_recent) payload.Bytes.TryGetValue(request.FileSha256, out file);
        if (file.IsEmpty && payload.Index.Ui is not null)
            file = await ReadObjectAsync(payload, request, token, desktop);
        if (request.Offset >= file.Length) throw Invalid();
        var remaining = file.Length - request.Offset;
        if (request.AcceptZlib && remaining > 1024)
        {
            // Each stream covers exactly one block of one authenticated asset.
            // Avoid a second allocation or a larger reply for incompressible data.
            var count = Math.Min(remaining, RuntimeBrowserChunk.CompressedBlockBytes);
            var encoded = new byte[Math.Min(count - 1, RuntimeBrowserChunk.MaxBytes)];
            if (ZLibEncoder.TryCompress(file.Span.Slice(request.Offset, count), encoded, out var length, quality: 3))
                return new(request, file.Length, encoded.AsMemory(0, length)) { Zlib = true };
        }
        return new(request, file.Length, file.Slice(request.Offset, Math.Min(remaining, RuntimeBrowserChunk.MaxBytes)));
    }

    private async Task<ReadOnlyMemory<byte>> ReadObjectAsync(Payload payload, RuntimeBrowserChunkRequest request,
        CancellationToken token, bool desktop)
    {
        var row = payload.Index.Files.FirstOrDefault(file => file.Sha256 == request.FileSha256);
        if (row is null || request.Offset >= row.Size) throw Invalid();
        await _loading.WaitAsync(token);
        try
        {
            var current = await access.RequireAsync(request.Key, token, desktop);
            RequireBinding(payload.Index, current);
            lock (_recent)
            {
                if (payload.Bytes.TryGetValue(row.Sha256, out var cached)) return cached;
            }
            byte[] bytes;
            using (access.PinShadow(current, request.Key.SessionGeneration))
                bytes = await source.ObjectAsync(current, row, token);
            RequireAfterRead(payload.Index, current, await access.RequireAsync(request.Key, token, desktop));
            lock (_recent) payload.Bytes.Add(row.Sha256, bytes);
            return bytes;
        }
        finally { _loading.Release(); }
    }

    private async Task<Inventory> InspectAsync(RuntimeBrowserPresentationKey key, string? projection, CancellationToken token, bool desktop)
    {
        Inventory? inventory;
        var current = await access.RequireAsync(key, token, desktop);
        lock (_recent)
        {
            inventory = _inventories.Find(item => item.Key == key);
            if (inventory is not null)
            {
                RequireBinding(inventory, current);
                _inventories.Remove(inventory);
                _inventories.Add(inventory);
            }
        }
        inventory ??= (await LoadAsync(key, projection, token, desktop)).Index;
        if (projection is not null && inventory.Identity != projection) throw Stale();
        return inventory;
    }

    private static void RequireBinding(Inventory hit, Admission current)
    {
        if (current.Installed is not { } installed)
        {
            if (hit.Installed is not null || hit.Shadow is null || hit.Shadow != current.Source.SnapshotFolder) throw Stale();
            return;
        }
        // RequireAsync already consulted current policy. Renewable policy
        // evidence may change without replacing the installed source.
        if (hit.Installed is null || !ReferenceEquals(hit.Installed, installed)
            && !PackageStorePolicy.CatalogBindingsEqual([hit.Installed], [installed])) throw Stale();
    }

    private static void RequireAfterRead(Inventory inventory, Admission before, Admission after)
    {
        // A newly attached local policy can authorize previously verified
        // bytes, but one file read must not span two policy authorities.
        RequireBinding(inventory, after);
        if (before.Installed?.Policy?.RegistryOrigin != after.Installed?.Policy?.RegistryOrigin) throw Stale();
    }

    private Payload? Find(RuntimeBrowserPresentationKey key, Admission current)
    {
        lock (_recent)
        {
            var hit = _recent.Find(item => item.Index.Key == key);
            if (hit is null) return null;
            RequireBinding(hit.Index, current);
            _recent.Remove(hit);
            _recent.Add(hit);
            return hit;
        }
    }

    private async Task<Payload> LoadAsync(RuntimeBrowserPresentationKey key, string? projection, CancellationToken token, bool desktop)
    {
        await _loading.WaitAsync(token);
        try
        {
            // A bound request may have been evicted during the transfer. It
            // can restore the verified bytes only under existing authority.
            var current = await access.RequireAsync(key, token, desktop);
            if (Find(key, current) is { } hit) return hit;
            lock (_recent)
            {
                if (_recent.Count == 2) _recent.RemoveAt(0);
            }
            var result = current.Source.Manifest!.Ui is { } ui ? await ReadPortableAsync(key, current, ui, token)
                : await ReadBrowserAsync(key, current.Installed!, token);
            if (projection is not null && result.Index.Identity != projection) throw Stale();
            RequireAfterRead(result.Index, current, await access.RequireAsync(key, token, desktop));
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

    private async Task<Payload> ReadBrowserAsync(RuntimeBrowserPresentationKey key, InstalledPackageRecord installed,
        CancellationToken token)
    {
        var presentation = await source.OpenAsync(installed, token);
        var identity = presentation.Descriptor.ProjectionSha256!;
        var views = presentation.Target.Views!.Select(v => new RuntimeBrowserView(v!.ViewId!,
                CompanionPackageRules.ValidLabel(v.DisplayName) ? v.DisplayName! : "", v.DefaultPlacement!, v.ShowInHotbar == true))
            .OrderBy(v => v.ViewId, StringComparer.Ordinal).ToArray();
        var files = presentation.Files.OrderBy(f => f.Name, StringComparer.Ordinal)
            .Select(f => new RuntimeBrowserFile(f.Name, f.Bytes.Length, f.Sha256)).ToArray();
        var bytes = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        foreach (var file in presentation.Files) bytes.TryAdd(file.Sha256, file.Bytes);
        return new(new(key, installed, identity, views, files), bytes);
    }

    private async Task<Payload> ReadPortableAsync(RuntimeBrowserPresentationKey key, Admission current,
        SunderUiDeclaration ui, CancellationToken token)
    {
        // A warm client only needs the release declaration and file table.
        // Open and verify individual objects lazily on the first range miss.
        SunderUiInventory inventory;
        using (access.PinShadow(current, key.SessionGeneration))
            inventory = await source.InventoryAsync(current, ui, token);
        var views = ui.Views.Select(CompanionPackageCatalog.View).OrderBy(view => view.ViewId, StringComparer.Ordinal).ToArray();
        var files = inventory.Files.Select(file => new RuntimeBrowserFile(file.Path, file.Size, file.Sha256)).ToArray();
        var bytes = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        RuntimeBrowserFile? links = null;
        if (!ui.Links.IsEmpty)
        {
            var declarations = ui.Links.Select(link =>
                $"{link.FromPackage}:{link.FromView}:{link.ToPackage}:{link.ToView}:{string.Join(',', link.Parameters)}");
            var data = Encoding.UTF8.GetBytes(string.Join('\n', declarations.Order(StringComparer.Ordinal)));
            if (data.Length > RuntimeBrowserUi.MaxLinksBytes) throw Invalid();
            links = new(RuntimeBrowserUi.LinksName, data.Length, Convert.ToHexStringLower(SHA256.HashData(data)));
            bytes.Add(links.Sha256, data);
        }
        var module = new RuntimeBrowserUi(ui.Protocol, inventory.Entry, links);
        return new(new(key, current.Installed, inventory.Sha256, views, files, module,
            current.Installed is null ? current.Source.SnapshotFolder : null), bytes);
    }

    private static RuntimeValidationException Invalid() => new("Invalid Browser presentation range.");
}
