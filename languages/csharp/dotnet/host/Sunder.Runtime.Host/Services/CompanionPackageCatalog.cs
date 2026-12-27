using Sunder.Package.Format;
using Sunder.Runtime.Contracts;
using static Sunder.Companions.CompanionPackageRules;
using static Sunder.Runtime.Contracts.RuntimeCompanionPackagePage;

namespace Sunder.Runtime.Host.Services;

internal static class CompanionPackageCatalog
{
    internal static RuntimeCompanionPackagePage Read(RuntimeSessionOwner sessions, int page)
    {
        if (page < 0) throw new RuntimeValidationException("Invalid package page.");
        // Publication takes the state lock before the snapshot lock. Do not
        // reverse that order. Retry if replacement raced the source lookup.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var (snapshot, phase) = sessions.CaptureSnapshot();
            var sources = sessions.State.GetActivePackageSources();
            if (sessions.Generation != snapshot.SessionGeneration) continue;
            var installed = sources.Where(s => s.Kind == PackageSourceKind.Installed)
                .ToDictionary(s => s.PackageId, StringComparer.Ordinal);
            var eligible = snapshot.SessionPackages.Where(p =>
                p.IsEnabled && p.Readiness != PackageReadinessState.Disabled && installed.TryGetValue(p.PackageId, out var source)
                && source.Manifest?.Id == p.PackageId && source.Manifest.Version == p.Version
                && RuntimeRpcPackageMetadata.IsSha256(source.ContentIdentity)
                && source.ContentIdentity == p.SourceContentIdentity
                && Token(p.PackageId, MaxIdLength) && Token(p.Version, MaxVersionLength))
                .OrderBy(p => p.PackageId, StringComparer.Ordinal).ToArray();
            var current = Math.Min(page, Math.Max(0, eligible.Length - 1) / PageSize);
            var rows = eligible.Skip(current * PageSize).Take(PageSize)
                .Select(p => new RuntimeCompanionPackage(p.PackageId, ValidLabel(p.DisplayName) ? p.DisplayName : "", p.Version,
                    p.SourceContentIdentity!, p.Readiness, (p.HostRoles & PackageHostRoles.App) != 0,
                    (p.HostRoles & PackageHostRoles.App) != 0
                    && installed[p.PackageId].Manifest is { ManifestVersion: SunderPackageFormat.BrowserManifestVersion } manifest
                    && SunderPackageTargetResolver.TryResolveTarget(manifest, BrowserPresentationSource.Target, out _))).ToArray();
            return new(snapshot.RuntimeInstanceId, snapshot.SessionGeneration, snapshot.EventSequence,
                snapshot.BootstrapState, phase == RuntimeOperationPhase.PackageOperation, current, eligible.Length, rows);
        }
        throw new RuntimeStaleGenerationException("Package publication in progress.");
    }
}
