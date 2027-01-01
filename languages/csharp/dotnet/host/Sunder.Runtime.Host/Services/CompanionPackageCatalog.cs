using System.Security.Cryptography;
using Sunder.Companions;
using Sunder.Package.Format;
using Sunder.Presentation;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Stacks;
using static Sunder.Companions.CompanionPackageRules;
using static Sunder.Runtime.Contracts.RuntimeCompanionPackagePage;

namespace Sunder.Runtime.Host.Services;

internal static class CompanionPackageCatalog
{
    internal static RuntimeCompanionPackagePage Read(RuntimeSessionOwner sessions, int page, bool desktop = false)
    {
        if (page < 0) throw new RuntimeValidationException("Invalid package page.");
        var (snapshot, phase, packages) = Capture(sessions, desktop);
        var current = Math.Min(page, Math.Max(0, packages.Length - 1) / PageSize);
        return new(snapshot.RuntimeInstanceId, snapshot.SessionGeneration, snapshot.EventSequence,
            snapshot.BootstrapState, phase == RuntimeOperationPhase.PackageOperation, current, packages.Length,
            packages.Skip(current * PageSize).Take(PageSize).Select(p => p.Package).ToArray());
    }

    internal sealed record Entry(RuntimeCompanionPackage Package, RuntimePackageSource Source);

    internal static CompanionStackScope StackScope(RuntimeSessionOwner sessions)
    {
        var (snapshot, _, packages) = Capture(sessions);
        var ready = packages.Where(p => p.Package.Readiness == PackageReadinessState.Ready).ToArray();
        return new(snapshot.SessionGeneration, ready.Select(p => p.Package.PackageId).ToHashSet(StringComparer.Ordinal),
            ready.SelectMany(StackProviders).ToHashSet());
    }

    private static IEnumerable<(string Package, string Provider)> StackProviders(Entry entry)
    {
        if (!entry.Package.HasBrowserPresentation || entry.Package.Readiness != PackageReadinessState.Ready
            || (entry.Source.HostRoles & PackageHostRoles.Runtime) == 0 || entry.Source.Manifest is not { } manifest) yield break;
        // Only the shell performs Stack operations. A view's selection never
        // grants the frame a contributor or management service.
        IEnumerable<string> selected;
        if (manifest.Ui is { } ui) selected = ui.Views.SelectMany(view => view.Access.StackProviders);
        else if (SunderPackageTargetResolver.TryResolveTarget(manifest, BrowserPresentationSource.Target, out var target)
            && target?.BrowserAccess?.StackProviders is { Count: > 0 } providers) selected = providers;
        else yield break;
        foreach (var provider in manifest.Provides ?? [])
            if (provider is { Role: SunderPackageFormat.RuntimeHostRole, ContractId: SunderStackContributorRpc.ContractId, ProviderId: { } id }
                && selected.Contains(id, StringComparer.Ordinal))
                yield return (entry.Package.PackageId, id);
    }

    internal static bool Visible(RuntimePackageSource source, bool desktop)
        => source.Kind == PackageSourceKind.Installed || desktop && source is
            { Kind: PackageSourceKind.Dev, Manifest.Ui: not null, ContentIndex: not null,
              SnapshotDirectory: not null, SnapshotFolder.Length: > 0 } && (source.HostRoles & PackageHostRoles.Ui) != 0;

    // Keep a development shadow alive only for the duration of a local file
    // read. Never use the author's mutable build output to serve a view.
    internal static PackageSessionLease? PinShadow(RuntimeSessionOwner sessions, RuntimePackageSource source, long generation)
    {
        if (source.Kind != PackageSourceKind.Dev) return null;
        var lease = sessions.State.AcquireLease();
        if (lease.Generation == generation && lease.Session.TryGetPackageSource(source.PackageId, out var current)
            && ReferenceEquals(current, source)) return lease;
        lease.Dispose();
        throw CompanionBrowserAccess.Stale();
    }

    internal static (RuntimePackageSnapshot, RuntimeOperationPhase, Entry[]) Capture(RuntimeSessionOwner sessions, bool desktop = false)
    {
        // Publication takes the state lock before the snapshot lock. Do not
        // reverse that order. Retry if replacement raced the source lookup.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var (snapshot, phase) = sessions.CaptureSnapshot();
            var sources = sessions.State.GetActivePackageSources();
            if (sessions.Generation != snapshot.SessionGeneration) continue;
            var visible = sources.Where(s => Visible(s, desktop))
                .ToDictionary(s => s.PackageId, StringComparer.Ordinal);
            var eligible = snapshot.SessionPackages.Where(p =>
                p.IsEnabled && p.Readiness != PackageReadinessState.Disabled && visible.TryGetValue(p.PackageId, out var source)
                && source.Manifest?.Id == p.PackageId && source.Manifest.Version == p.Version
                && RuntimeRpcPackageMetadata.IsSha256(source.ContentIdentity)
                && source.ContentIdentity == p.SourceContentIdentity
                && Token(p.PackageId, MaxIdLength) && Token(p.Version, MaxVersionLength))
                .OrderBy(p => p.PackageId, StringComparer.Ordinal)
                .Select(p => new Entry(new(p.PackageId, ValidLabel(p.DisplayName) ? p.DisplayName : "", p.Version,
                    p.SourceContentIdentity!, p.Readiness, (p.HostRoles & (PackageHostRoles.App | PackageHostRoles.Ui)) != 0,
                    (p.HostRoles & PackageHostRoles.Ui) != 0 && visible[p.PackageId].Manifest?.Ui is not null
                    || (p.HostRoles & PackageHostRoles.App) != 0
                    && visible[p.PackageId].Manifest is { ManifestVersion: SunderPackageFormat.BrowserManifestVersion } manifest
                    && SunderPackageTargetResolver.TryResolveTarget(manifest, BrowserPresentationSource.Target, out _)),
                    visible[p.PackageId])).ToArray();
            return (snapshot, phase, eligible);
        }
        throw new RuntimeStaleGenerationException("Package publication in progress.");
    }

    internal static RuntimeBrowserView View(SunderUiView view) =>
        new(view.ViewId, ValidLabel(view.DisplayName) ? view.DisplayName : "", view.DefaultPlacement, view.ShowInHotbar);

    internal static IEnumerable<(RuntimeBrowserView View, string? Icon, bool Stack)> Views(SunderPackageManifest manifest, bool stack)
    {
        if (manifest.Ui is { } ui)
        {
            foreach (var view in ui.Views) yield return (View(view), view.Icon, stack && !view.Access.StackProviders.IsEmpty);
        }
        else if (SunderPackageTargetResolver.TryResolveTarget(manifest, BrowserPresentationSource.Target, out var target)
            && target?.Views is { } views)
        {
            foreach (var view in views)
                yield return (new(view!.ViewId!, ValidLabel(view.DisplayName) ? view.DisplayName! : "",
                    view.DefaultPlacement!, view.ShowInHotbar == true), view.Icon, stack);
        }
    }

    // Enumerating the drawer must not acquire every remote projection, refresh
    // distribution policy, start package UIs or call a Stack provider.
    internal static async Task<RuntimeCompanionMenuPage> ReadMenuAsync(RuntimeSessionOwner sessions,
        RuntimeCompanionMenuRequest request, CancellationToken token, bool desktop = false)
    {
        if (!CompanionMenuRules.Valid(request)) throw new RuntimeValidationException("Invalid menu request.");
        var (snapshot, _, packages) = Capture(sessions, desktop);
        if (snapshot.RuntimeInstanceId != request.RuntimeInstanceId || snapshot.SessionGeneration != request.SessionGeneration
            || snapshot.BootstrapState != RuntimeBootstrapState.Ready) throw CompanionBrowserAccess.Stale();
        const int size = RuntimeCompanionMenuPage.PageSize;
        var first = request.Page * size;
        var items = new List<RuntimeCompanionMenuItem>(size);
        List<string>? settings = request.IncludeSettingsGroups ? [] : null;
        var total = 0;
        foreach (var entry in packages)
        {
            token.ThrowIfCancellationRequested();
            var (package, source) = entry;
            var manifest = source.Manifest!;
            var stack = source.Kind == PackageSourceKind.Installed && StackProviders(entry).Any();
            if (package.HasBrowserPresentation && package.Readiness == PackageReadinessState.Ready)
            {
                foreach (var (view, icon, contributor) in Views(manifest, stack))
                {
                    // The parent may be on a different page. Only an actual
                    // editor in the same installed menu can own this group.
                    if (settings is not null && !view.ShowInHotbar
                        && view.ViewId == package.PackageId + ".settings") settings.Add(package.PackageId);
                    if (total++ < first || items.Count == size) continue;
                    // Shell artwork comes only from an indexed shared asset
                    // declared by this view. The client supplies no filename.
                    var path = view.ShowInHotbar && icon?.StartsWith("assets/", StringComparison.Ordinal) == true
                        ? icon : null;
                    var file = path is null ? null : source.ContentIndex?.Files?.FirstOrDefault(f =>
                        f.Path == "payload/shared/" + path && f.Size is > 0 and <= RuntimeCompanionMenuPage.MaxIconBytes);
                    if (file is not null && request.IconSha256 is not null && file.Sha256 == request.IconSha256)
                    {
                        using var shadow = PinShadow(sessions, source, request.SessionGeneration);
                        var root = shadow is null ? source.SourceFolder : source.SnapshotFolder!;
                        var bytes = await ReadIconAsync(root, path!, file.Size, file.Sha256!, request.Offset, token);
                        if (sessions.Generation != request.SessionGeneration) throw CompanionBrowserAccess.Stale();
                        return new(request, 0, [], bytes);
                    }
                    items.Add(new(package, view, contributor, file?.Sha256, (int)(file?.Size ?? 0)));
                }
            }
            else if (stack && total++ >= first && items.Count < size) items.Add(new(package, null, true));
        }
        if (request.IconSha256 is not null || first >= Math.Max(1, total)) throw CompanionBrowserAccess.Stale();
        if (settings is { Count: > 1 } && items.Any(CompanionMenuRules.IsSettings))
        {
            var installed = packages.Select(p => p.Package.PackageId).ToHashSet(StringComparer.Ordinal);
            var parents = PackageSettingsNavigation.Parents(settings,
                snapshot.SessionPackages.Where(p => installed.Contains(p.PackageId)));
            for (var i = 0; i < items.Count; i++)
                if (CompanionMenuRules.IsSettings(items[i]) && parents.TryGetValue(items[i].Package.PackageId, out var parent))
                    items[i] = items[i] with { SettingsParentId = parent };
        }
        return new(request, total, items, default);
    }

    internal static async Task<ReadOnlyMemory<byte>> ReadIconAsync(string root, string icon, long size,
        string sha256, int offset, CancellationToken token)
    {
        var path = PackageAssetPathResolver.TryResolveInstalledAssetPath(root, icon);
        if (path is null || size is <= 0 or > RuntimeCompanionMenuPage.MaxIconBytes || offset < 0 || offset >= size)
            throw CompanionBrowserAccess.Stale();
        PackageStoreFileSystem.EnsureRegularFile(path);
        await using var stream = File.OpenRead(path);
        if (stream.Length != size) throw CompanionBrowserAccess.Stale();
        var bytes = new byte[(int)size];
        await stream.ReadExactlyAsync(bytes, token);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != sha256) throw CompanionBrowserAccess.Stale();
        return bytes.AsMemory(offset, Math.Min(bytes.Length - offset, RuntimeBrowserChunk.MaxBytes));
    }
}
