using System.Text.Json;
using Sunder.Package.Format;
using Sunder.Registry.Contracts;

namespace Sunder.Runtime.Host.Services;

internal sealed partial class RegistryPackageArtifactDownloader
{
    // The version endpoint supplies the independently compressed UI. It cannot
    // change the reviewed release, native selection or allowed download origins.
    private async Task<RegistryPackageProjectionArtifact> ResolveBrowserAsync(
        RegistryArtifactAcquisition acquisition, CancellationToken token)
    {
        var (origin, item, _, trustedOrigins) = acquisition;
        if (item.Version is null || !PackageSensitiveCapabilityPolicy.IsSha256(item.PackageContentIdentity))
            throw new InvalidDataException("A Browser projection requires an exact Registry release.");
        var uri = new Uri(origin, RegistryApiRoutes.ToHttpClientRelativePath(
            RegistryApiRoutes.PackageVersion(item.PackageId, item.Version)));
        await _transfers.WaitAsync(token);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await registryClient.SendAsync(request, token);
            await registryClient.EnsureSuccessAsync(response, token);
            RegistryPackageVersionDetails release;
            try
            {
                release = await registryClient.ReadJsonAsync<RegistryPackageVersionDetails>(response, token)
                    ?? throw new InvalidDataException("The Registry returned no release.");
            }
            catch (Exception error) when (error is JsonException or ArgumentException)
            {
                throw new InvalidDataException("The Registry returned invalid release metadata.", error);
            }
            var browser = ResolveBrowserArtifact(item, release);
            ValidateArtifactUri(origin, browser.DownloadUrl, BuildAllowedOrigins(origin, trustedOrigins));
            ValidateArtifactUri(origin, browser.DownloadUrl, BuildAllowedOrigins(origin, release.TrustedArtifactOrigins));
            return browser;
        }
        finally { _transfers.Release(); }
    }

    private static RegistryPackageProjectionArtifact ResolveBrowserArtifact(
        RegistryPackageInstallPlanItem item, RegistryPackageVersionDetails release)
    {
        // Distribution policy still fences an exact repair of a yanked version.
        if (release.PackageId != item.PackageId || release.Version != item.Version
            || release.IsYanked && (item.CurrentVersion != item.Version || item.ActionKind != RegistryPackageActionKinds.PackageUpdate)
            || release.Information?.PackageContentIdentity != item.PackageContentIdentity
            || release.ManifestFormatVersion != SunderPackageFormat.BrowserManifestVersion
            || release.ArchiveFormatVersion != SunderPackageFormat.CurrentArchiveFormatVersion
            || release.CanonicalArtifact is not { Size: > 0 and <= SunderPackageFormat.MaxArchiveBytes } canonical
            || !PackageSensitiveCapabilityPolicy.IsSha256(canonical.Sha256) || release.TrustedArtifactOrigins is null
            || release.Targets is null || release.Targets.Count != item.Targets.Count
            || release.Projections is null || release.Projections.Count != item.Targets.Count + 1)
            throw new InvalidDataException("The Registry release differs from the selected package.");

        var targets = item.Targets.ToDictionary(t => new SunderPackageTargetKey(t.Role, t.Rid));
        var expected = new HashSet<SunderPackageProjectionKey> { SunderPackageProjectionKey.Shared };
        foreach (var target in release.Targets)
        {
            if (target is null || !SunderPackageTargetKey.TryCreate(target.Role, target.Rid, out var key)
                || !targets.Remove(key, out var planned)
                || target.Kind != planned.Kind || target.EntryPoint != planned.EntryPoint
                || target.TargetFramework != planned.TargetFramework || target.SdkVersion != planned.SdkVersion
                || target.AvaloniaVersion != planned.AvaloniaVersion || target.ExecutionRuntime != planned.ExecutionRuntime
                || !target.RequiredHostCapabilities.SequenceEqual(planned.RequiredHostCapabilities)
                || !target.Views.SequenceEqual(planned.Views))
                throw new InvalidDataException("The Registry target inventory differs from the installation plan.");
            expected.Add(new(target.Role, target.Rid));
        }

        var native = item.Artifacts.ToDictionary(a => new SunderPackageProjectionKey(a.Kind, a.Rid));
        var manifestSha = item.Artifacts[0].ManifestSha256;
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
            else if (native.Remove(key, out var planned) && artifact with { DownloadUrl = planned.DownloadUrl } != planned)
                throw new InvalidDataException("The Registry release differs from the selected native projections.");
        }
        if (native.Count != 0 || browser is null || browser.Size > BrowserPresentationSource.MaxArchiveBytes
            || string.IsNullOrWhiteSpace(browser.DownloadUrl))
            throw new InvalidDataException("The Registry Browser projection is missing or invalid.");
        return browser;
    }
}
