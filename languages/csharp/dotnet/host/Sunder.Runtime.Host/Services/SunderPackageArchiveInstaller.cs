using System.Security.Cryptography;
using Sunder.Package.Format;
using Sunder.Runtime.Contracts;

namespace Sunder.Runtime.Host.Services;

internal sealed class SunderPackageArchiveInstaller(RuntimePackagePaths paths)
{
    internal RuntimePackagePaths Paths => paths;

    public async Task<PackageArchiveMutationPreparationResult> PrepareAsync(
        string packagePath,
        bool isEnabled,
        CancellationToken cancellationToken = default,
        InstalledPackageProvenanceRecord? provenance = null,
        string? consentManifestSha256 = null,
        IReadOnlyList<SunderPackageTargetKey>? registryProjectionTargets = null,
        bool stageBrowserProjection = true,
        RegistryBrowserInput? registryBrowser = null)
    {
        if (string.IsNullOrWhiteSpace(packagePath))
        {
            return PreparationFailure("Package path is required.");
        }

        packagePath = Path.GetFullPath(packagePath);
        if (!File.Exists(packagePath))
        {
            return PreparationFailure($"Package file '{packagePath}' does not exist.");
        }

        if (!string.Equals(Path.GetExtension(packagePath), ".sunderpkg", StringComparison.OrdinalIgnoreCase))
        {
            return PreparationFailure($"Package file '{packagePath}' must use the .sunderpkg extension.");
        }

        provenance ??= InstalledPackageProvenanceRecord.LocalArchive(
            await ComputeFileHashAsync(packagePath, cancellationToken));

        Directory.CreateDirectory(paths.StagingRootPath);
        var sourceStagingPath = paths.CreateStagingPath();
        var stagingPath = paths.CreateStagingPath();
        string? browserStagingDirectory = null;
        try
        {
            if (registryProjectionTargets is not null && provenance.SourceKind != InstalledPackageSourceKind.Registry)
                throw new InvalidDataException("Partial package input requires the private Registry projection handoff.");
            var currentRid = PackageTargetSelection.GetCurrentRuntimeIdentifier();
            if (provenance.SourceKind == InstalledPackageSourceKind.LocalArchive || registryProjectionTargets is not null)
            {
                await using var input = File.OpenRead(packagePath);
                if (await SunderPortableArchive.IsPortableAsync(input, cancellationToken))
                {
                    if (registryBrowser is not null)
                        throw new InvalidDataException("A portable package cannot select a separate Browser projection.");
                    SunderPortableProjection? selection = null;
                    if (registryProjectionTargets is not null)
                    {
                        if (consentManifestSha256 is null || provenance.SourceIdentity is null
                            || registryProjectionTargets.Count > 1 || registryProjectionTargets.Any(target =>
                                target.Role != SunderPackageFormat.RuntimeHostRole || target.Rid != currentRid))
                            throw new InvalidDataException("Invalid portable Registry acquisition scope.");
                        selection = new(provenance.SourceIdentity, IncludeUi: null,
                            registryProjectionTargets.Count == 0 ? null : currentRid);
                    }
                    else
                    {
                        input.Position = 0;
                        if (provenance.SourceIdentity != Convert.ToHexStringLower(await SHA256.HashDataAsync(input, cancellationToken)))
                            throw new InvalidDataException("The selected portable package archive changed.");
                    }
                    input.Position = 0;
                    var portable = await SunderPortableArchive.InspectAsync(input, selection, cancellationToken, (stagingPath, currentRid),
                        stageUiObject: stageBrowserProjection ? StageObject : null);
                    var selected = registryProjectionTargets ?? SunderPackageTargetResolver.EnumerateTargets(portable.Package)
                        .Where(key => key.Rid == currentRid).ToArray();
                    PackageManifestAdmissionPolicy.EnsureSupported(portable.Package);
                    return Complete(portable.Package, portable.Index, portable.ContentIdentity, selected, null);
                }
            }
            var sourceValidation = registryProjectionTargets is null
                ? await SunderPackageArchiveInspector.ExtractAndValidateAsync(packagePath, sourceStagingPath, cancellationToken)
                : await SunderPackageArchiveInspector.ExtractAndValidateProjectionSetAsync(packagePath, sourceStagingPath, registryProjectionTargets, cancellationToken);
            if (!sourceValidation.Success
                || sourceValidation.Manifest is null
                || sourceValidation.ContentIndex is null)
            {
                TryDeleteDirectory(sourceStagingPath);
                TryDeleteDirectory(stagingPath);
                return new PackageArchiveMutationPreparationResult(
                    null,
                    new PackageOperationResult(
                        false,
                        "Package validation failed.",
                        RuntimeSessionApplied: false,
                        RequiresAppRestart: false,
                        sourceValidation.Warnings,
                        sourceValidation.Errors));
            }

            // Reject wholly foreign archives before projection can turn them into
            // shared-only acquisitions. A validated full archive may also declare
            // roles for other platforms; retain the existing current-RID scope.
            if (registryProjectionTargets is null)
            {
                var targets = SunderPackageTargetResolver.EnumerateTargets(sourceValidation.Manifest);
                if (targets.Count > 0 && !targets.Any(target => target.Rid == currentRid))
                    throw new InvalidDataException(
                        $"Package '{sourceValidation.Manifest.Id}' {sourceValidation.Manifest.Version} does not provide a target for current RID '{currentRid}'. "
                        + $"Supported targets: {string.Join(", ", targets.Select(target => target.ToString()).Order(StringComparer.Ordinal))}.");
            }
            var sourceContentIdentity = ComputeContentIdentity(sourceStagingPath);
            var validation = await PackageProjectionMaterializer.MaterializeCurrentRidInstallPackageAsync(
                sourceStagingPath,
                stagingPath,
                sourceValidation.Manifest,
                sourceValidation.ContentIndex,
                currentRid,
                cancellationToken,
                registryProjectionTargets);
            string? browserArchiveSha256 = null;
            var sourceManifestSha256 = PackageSensitiveCapabilityPolicy.GetManifestSha256(sourceValidation.ContentIndex);
            var needsRegistryBrowser = stageBrowserProjection && provenance.SourceKind == InstalledPackageSourceKind.Registry
                && sourceValidation.Manifest.ManifestVersion == SunderPackageFormat.BrowserManifestVersion
                && registryProjectionTargets?.Any(target => target.Role == SunderPackageFormat.AppHostRole) == true;
            if (needsRegistryBrowser != (registryBrowser is not null))
                throw new InvalidDataException("The selected Registry installation and Browser projection disagree.");
            if (registryBrowser is not null)
            {
                if (registryBrowser.RegistryOrigin != provenance.RegistryOrigin
                    || registryBrowser.SourceIdentity != provenance.SourceIdentity
                    || registryBrowser.NativeFingerprint != provenance.ProjectionFingerprint
                    || registryBrowser.Artifact.ManifestSha256 != sourceManifestSha256
                    || registryBrowser.Artifact.Sha256 != registryBrowser.Upload.ContentHash
                    || registryBrowser.Artifact.Size != registryBrowser.Upload.Length)
                    throw new InvalidDataException("The Browser projection belongs to a different Registry acquisition.");
                browserStagingDirectory = paths.CreateStagingPath();
                browserArchiveSha256 = await LocalBrowserProjectionStore.StageRegistryAsync(
                    paths, browserStagingDirectory, registryBrowser, cancellationToken);
            }
            if (stageBrowserProjection && provenance.SourceKind == InstalledPackageSourceKind.LocalArchive
                && sourceValidation.Manifest.ManifestVersion == SunderPackageFormat.BrowserManifestVersion)
            {
                if (provenance.SourceIdentity != await ComputeFileHashAsync(packagePath, cancellationToken))
                    throw new InvalidDataException("Local Browser presentation source archive changed during installation.");
                browserStagingDirectory = paths.CreateStagingPath();
                browserArchiveSha256 = await LocalBrowserProjectionStore.StageAsync(
                    paths, browserStagingDirectory, sourceStagingPath, sourceValidation.Manifest,
                    sourceValidation.ContentIndex, provenance.SourceIdentity, cancellationToken);
            }
            TryDeleteDirectory(sourceStagingPath);
            return Complete(validation.Manifest!, validation.ContentIndex!,
                provenance.SourceKind == InstalledPackageSourceKind.Registry ? provenance.SourceIdentity : sourceContentIdentity,
                registryProjectionTargets ?? SunderPackageTargetResolver.EnumerateTargets(validation.Manifest!)
                    .Where(key => key.Rid == currentRid).ToArray(), browserArchiveSha256);
        }
        catch (OperationCanceledException)
        {
            TryDeleteDirectory(browserStagingDirectory);
            TryDeleteDirectory(sourceStagingPath);
            TryDeleteDirectory(stagingPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteDirectory(browserStagingDirectory);
            TryDeleteDirectory(sourceStagingPath);
            TryDeleteDirectory(stagingPath);
            return PreparationFailure($"Failed to prepare package '{packagePath}': {ex.Message}");
        }

        void StageObject(string digest, ReadOnlyMemory<byte> bytes)
        {
            browserStagingDirectory ??= paths.CreateStagingPath();
            LocalBrowserProjectionStore.StageObject(paths, browserStagingDirectory, digest, bytes);
        }

        PackageArchiveMutationPreparationResult Complete(SunderPackageManifest manifest, SunderPackageContentIndex index,
            string? sourceIdentity, IReadOnlyList<SunderPackageTargetKey> targets, string? browserArchiveSha256)
        {
            var activeManifestSha256 = PackageSensitiveCapabilityPolicy.GetManifestSha256(index);
            consentManifestSha256 ??= activeManifestSha256;
            if (!PackageSensitiveCapabilityPolicy.IsSha256(consentManifestSha256))
            {
                throw new InvalidDataException("Package consent manifest identity is not a lowercase SHA-256 hash.");
            }
            if (manifest.ManifestVersion == SunderPortableManifest.Version && consentManifestSha256 != activeManifestSha256)
                throw new InvalidDataException("The portable manifest differs from the consented release.");
            var installedPath = Path.GetFullPath(paths.GetInstalledPackagePath(manifest.Id!, manifest.Version!));
            var installedRecord = CreateInstalledPackageRecord(
                manifest,
                index,
                stagingPath,
                installedPath,
                isEnabled,
                provenance) with
            {
                SourcePackageContentIdentity = sourceIdentity,
                LocalBrowserArchiveSha256 = browserArchiveSha256,
                RegistryBrowserSourceArchiveSha256 = registryBrowser?.Artifact.SourceArchiveSha256,
                AcquiredTargets = targets.OrderBy(key => key.Role, StringComparer.Ordinal).ThenBy(key => key.Rid, StringComparer.Ordinal)
                    .Select(key => new InstalledPackageTargetRecord(key.Role, key.Rid)).ToArray(),
            };
            InstalledPackageProjection.ValidateReceipt(installedRecord, manifest);
            return new PackageArchiveMutationPreparationResult(
                new PreparedPackageArchiveMutation(
                    stagingPath,
                    installedPath,
                    manifest,
                    installedRecord,
                    consentManifestSha256,
                    activeManifestSha256,
                    PackageSensitiveCapabilityPolicy.GetRequiredCapabilities(manifest, InstalledPackageProjection.Keys(installedRecord)),
                    browserStagingDirectory),
                null);
        }
    }

    private static InstalledPackageRecord CreateInstalledPackageRecord(
        SunderPackageManifest manifest,
        SunderPackageContentIndex contentIndex,
        string sourcePath,
        string installedPath,
        bool isEnabled,
        InstalledPackageProvenanceRecord provenance)
        => new(
            manifest.Id!,
            manifest.Name!,
            manifest.Summary,
            manifest.Version!,
            manifest.Icon,
            installedPath,
            Path.Combine(installedPath, SunderPackageFormat.ManifestPath.Replace('/', Path.DirectorySeparatorChar)),
            ComputeContentIdentity(sourcePath),
            contentIndex.Files!
                .Select(entry => new InstalledPackageContentRecord(entry!.Path!, entry.Sha256!, entry.Size))
                .OrderBy(static entry => entry.Path, StringComparer.Ordinal)
                .ToArray(),
            (manifest.DependsOn ?? [])
                .Select(dependency => new InstalledPackageDependencyRecord(dependency.PackageId!, dependency.VersionRange!))
                .ToArray(),
            isEnabled,
            DateTimeOffset.UtcNow,
            provenance,
            []);

    private static async Task<string> ComputeFileHashAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
    }

    private static string ComputeContentIdentity(string sourcePath)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var relativePath in new[] { SunderPackageFormat.ManifestPath, SunderPackageFormat.ContentIndexPath })
        {
            var path = Path.Combine(sourcePath, relativePath.Replace('/', Path.DirectorySeparatorChar));
            using var stream = File.OpenRead(path);
            hash.AppendData(SHA256.HashData(stream));
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static PackageArchiveMutationPreparationResult PreparationFailure(string message)
        => new(null, PackageOperationResults.Failure(message));

    internal static void TryDeleteDirectory(string? path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Staging and committed garbage collection retries this cleanup later.
        }
    }
}
