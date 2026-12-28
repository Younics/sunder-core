using Sunder.Companions;
using Sunder.Runtime.Contracts;
using static Sunder.Runtime.Host.Services.CompanionBrowserAccess;

namespace Sunder.Runtime.Host.Services;

internal sealed class CompanionBrowserDelivery(CompanionBrowserAccess access, BrowserPresentationSource source)
{
    // One cold acquisition at a time. Two verified payloads (at most 128 MiB)
    // can be shared by devices. No session, credential or grant is cached.
    private readonly SemaphoreSlim _loading = new(1);
    private readonly List<Payload> _recent = [];

    private sealed record Payload(RuntimeBrowserPresentationKey Key, InstalledPackageRecord Installed, string Identity,
        RuntimeBrowserView[] Views, RuntimeBrowserFile[] Files, Dictionary<string, byte[]> Bytes);

    internal async Task RequireViewAsync(RuntimeBrowserPageRequest request, string viewId, CancellationToken token)
    {
        if (request.ProjectionIdentity is null || request.Page != 0 || !CompanionBrowserRules.Valid(request)) throw Invalid();
        var payload = await GetAsync(request.Key, request.ProjectionIdentity, token);
        if (!payload.Views.Any(view => view.ViewId == viewId)) throw Invalid();
    }

    internal async Task<RuntimeBrowserPage> PageAsync(RuntimeBrowserPageRequest request, CancellationToken token)
    {
        if (!CompanionBrowserRules.Valid(request)) throw Invalid();
        var payload = await GetAsync(request.Key, request.ProjectionIdentity, token);
        var start = request.Page * RuntimeBrowserPage.PageSize;
        if (start >= Math.Max(payload.Files.Length, payload.Views.Length)) throw Invalid();
        return new(request.Key, payload.Identity, request.Page, payload.Views.Length, payload.Files.Length,
            payload.Views.Skip(start).Take(RuntimeBrowserPage.PageSize).ToArray(),
            payload.Files.Skip(start).Take(RuntimeBrowserPage.PageSize).ToArray());
    }

    internal async Task<RuntimeBrowserChunk> ChunkAsync(RuntimeBrowserChunkRequest request, CancellationToken token)
    {
        if (!CompanionBrowserRules.Valid(request)) throw Invalid();
        var payload = await GetAsync(request.Key, request.ProjectionIdentity, token);
        if (!payload.Bytes.TryGetValue(request.FileSha256, out var file) || request.Offset >= file.Length) throw Invalid();
        var count = Math.Min(file.Length - request.Offset, RuntimeBrowserChunk.MaxBytes);
        return new(request, file.Length, file.AsMemory(request.Offset, count));
    }

    private async Task<Payload> GetAsync(RuntimeBrowserPresentationKey key, string? projection, CancellationToken token)
    {
        Payload? payload;
        try { payload = Find(key, await access.RequireAsync(key, token)); }
        catch (RuntimeUnavailableException) when (projection is null)
        {
            // Only a new, unbound discovery may refresh distribution authority.
            // Range reads and already-open views never extend their own lease.
            payload = null;
        }
        payload ??= await LoadAsync(key, projection, token);
        if (projection is not null && payload.Identity != projection) throw Stale();
        return payload;
    }

    private Payload? Find(RuntimeBrowserPresentationKey key, InstalledPackageRecord installed)
    {
        lock (_recent)
        {
            var hit = _recent.Find(item => item.Key == key);
            if (hit is null) return null;
            if (!ReferenceEquals(hit.Installed, installed)
                && !PackageStorePolicy.CatalogBindingsEqual([hit.Installed], [installed])) throw Stale();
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
            var result = new Payload(key, installed, presentation.Identity, views, files, bytes);
            lock (_recent) _recent.Add(result);
            return result;
        }
        finally { _loading.Release(); }
    }

    private static RuntimeValidationException Invalid() => new("Invalid Browser presentation range.");
}
