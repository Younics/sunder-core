using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;

namespace Sunder.Runtime.Host.Services;

internal sealed partial class RegistryPackageArtifactDownloader
{
    // Do not resolve a tag, negotiate another native install or accept an origin
    // from the requesting device. Reconcile the exact release with the artifacts
    // verified at native installation before requesting any presentation bytes.
    internal async Task<SunderPackageProjectionArchiveValidationResult> ExtractBrowserAsync(
        InstalledPackageRecord package, SunderPackageManifest manifest, string destination, CancellationToken token)
    {
        var provenance = package.Provenance;
        if (provenance.SourceKind != InstalledPackageSourceKind.Registry || provenance.RegistryOrigin is null
            || provenance.SourcePackageId != package.PackageId || package.AcquiredTargets is null
            || !PackageSensitiveCapabilityPolicy.IsSha256(provenance.ProjectionFingerprint)
            || provenance.SourceIdentity != package.SourcePackageContentIdentity)
            throw new InvalidDataException("The installed package has no verified Registry acquisition.");

        var origin = RegistryOrigin.Normalize(provenance.RegistryOrigin);
        var uri = new Uri(origin, RegistryApiRoutes.ToHttpClientRelativePath(
            RegistryApiRoutes.PackageVersion(package.PackageId, package.Version)));
        await _transfers.WaitAsync(token);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await registryClient.SendAsync(request, token);
            await registryClient.EnsureSuccessAsync(response, token);
            var release = await registryClient.ReadJsonAsync<RegistryPackageVersionDetails>(response, token)
                ?? throw new InvalidDataException("The Registry returned no release.");
            var artifact = ResolveBrowserArtifact(package, manifest, release);
            var origins = BuildAllowedOrigins(origin, release.TrustedArtifactOrigins);
            var upload = await DownloadProjectionAsync(origin, origins, package.PackageId, package.Version, artifact, token, null);
            try
            {
                var lease = transfers.AcquireUpload(upload.UploadId, RuntimeUploadKind.Package,
                    packageSessions.Generation, consume: false)
                    ?? throw new InvalidDataException("The Browser projection expired before inspection.");
                var inspection = await BrowserPresentationSource.InspectAsync(lease.FilePath, artifact.Sha256, destination, token);
                ValidateProjection(package.PackageId, package.Version, artifact, inspection);
                return inspection;
            }
            finally { transfers.DiscardUpload(upload.UploadId); }
        }
        finally { _transfers.Release(); }
    }

    private static RegistryPackageProjectionArtifact ResolveBrowserArtifact(
        InstalledPackageRecord package, SunderPackageManifest manifest, RegistryPackageVersionDetails release)
    {
        var targets = SunderPackageTargetResolver.EnumerateTargets(manifest).ToHashSet();
        if (release.PackageId != package.PackageId || release.Version != package.Version
            || release.Information is null || release.Information.PackageContentIdentity != package.Provenance.SourceIdentity
            || release.ManifestFormatVersion != SunderPackageFormat.BrowserManifestVersion
            || release.ArchiveFormatVersion != SunderPackageFormat.CurrentArchiveFormatVersion
            || release.CanonicalArtifact is not { Size: > 0 and <= SunderPackageFormat.MaxArchiveBytes } canonical
            || !PackageSensitiveCapabilityPolicy.IsSha256(canonical.Sha256) || release.TrustedArtifactOrigins is null
            || release.Targets is null || release.Targets.Count != targets.Count
            || release.Projections is null || release.Projections.Count != targets.Count + 1)
            throw new InvalidDataException("The Registry release differs from the installed package.");

        var expected = new HashSet<SunderPackageProjectionKey> { SunderPackageProjectionKey.Shared };
        foreach (var target in release.Targets)
        {
            if (target is null || !SunderPackageTargetKey.TryCreate(target.Role, target.Rid, out var key)
                || !targets.Remove(key) || !SunderPackageTargetResolver.TryResolveTarget(manifest, key, out var source)
                || source is null || !TargetMatches(target, source))
                throw new InvalidDataException("The Registry target inventory differs from the installed manifest.");
            expected.Add(new(key.Role, key.Rid));
        }

        var acquired = InstalledPackageProjection.Keys(package)!;
        var manifestSha = PackageSensitiveCapabilityPolicy.GetManifestSha256(package);
        var native = new List<RegistryPackageProjectionArtifact>();
        RegistryPackageProjectionArtifact? browser = null;
        foreach (var artifact in release.Projections)
        {
            if (artifact is null || !SunderPackageProjectionKey.TryCreate(artifact.Kind, artifact.Rid, out var key)
                || !expected.Remove(key) || artifact.SourceArchiveSha256 != canonical.Sha256
                || artifact.ManifestSha256 != manifestSha || !PackageSensitiveCapabilityPolicy.IsSha256(artifact.Sha256)
                || !PackageSensitiveCapabilityPolicy.IsSha256(artifact.ProjectionContentIdentity)
                || artifact.ProjectionFormatVersion != SunderPackageProjectionFormat.CurrentProjectionFormatVersion
                || artifact.Size is <= 0 or > MaxArtifactBytes)
                throw new InvalidDataException("Invalid Registry release projection inventory.");
            if (key.Rid == SunderPackageFormat.BrowserRid) browser = artifact;
            else if (key == SunderPackageProjectionKey.Shared || InstalledPackageProjection.Includes(acquired, key.Kind, key.Rid))
                native.Add(artifact);
        }
        if (native.Count != acquired.Count + 1
            || PackageRuntimePrerequisiteService.ProjectionFingerprint(native) != package.Provenance.ProjectionFingerprint)
            throw new InvalidDataException("The Registry release no longer matches the verified native acquisition.");
        if (browser is null || browser.Size > BrowserPresentationSource.MaxArchiveBytes
            || string.IsNullOrWhiteSpace(browser.DownloadUrl))
            throw new InvalidDataException("The Registry Browser projection is missing or invalid.");
        return browser;
    }
}
