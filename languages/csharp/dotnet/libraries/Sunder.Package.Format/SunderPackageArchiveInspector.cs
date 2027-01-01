using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sunder.Package.Format;

public static class SunderPackageArchiveInspector
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    private static readonly SunderPackageJsonContext JsonContext = new(JsonOptions);
    private static readonly ArchiveRelativePath ManifestPath = ArchiveRelativePath.Parse(SunderPackageFormat.ManifestPath);
    private static readonly ArchiveRelativePath ContentIndexPath = ArchiveRelativePath.Parse(SunderPackageFormat.ContentIndexPath);

    /// <summary>Inspect a private snapshot without executing package or project code.</summary>
    public static async Task<SunderPackageArchiveValidationResult> InspectArchiveAsync(
        string packagePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = SunderPackageInspectionFiles.Normalize(packagePath);
        var temporary = Directory.CreateTempSubdirectory("sunder-inspect-");
        try
        {
            var copy = Path.Combine(temporary.FullName, "candidate.sunderpkg");
            var hash = await SunderPackageInspectionFiles.HashArchiveAsync(source, copy, cancellationToken);
            var root = Path.Combine(temporary.FullName, "extracted");
            var result = await ExtractAndInspectReleaseAsync(copy, root, cancellationToken);
            if (!result.Success) return result;
            if (hash != await SunderPackageInspectionFiles.HashArchiveAsync(source, null, cancellationToken))
                throw new IOException("The selected archive changed during inspection.");
            return result with { ArchiveSha256 = hash };
        }
        finally { SunderArchiveFileSystem.TryDeleteDirectory(temporary.FullName); }
    }

    // CLI export, explicit candidates and Registry publication all inspect
    // complete releases. No projected archive is accepted here.
    // The caller owns a new private directory and removes it on every exit.
    internal static async Task<SunderPackageArchiveValidationResult> ExtractAndInspectReleaseAsync(
        string packagePath, string destination, CancellationToken token, SunderArchiveExtractionOptions? limits = null)
    {
        var options = (limits ?? SunderArchiveExtractionOptions.Default) with { CancellationToken = token };
        await using var input = File.OpenRead(packagePath);
        try
        {
            if (await SunderPortableArchive.IsPortableAsync(input, token))
            {
                input.Position = 0;
                var inspected = await SunderPortableArchive.InspectAsync(input, token: token, extract: (destination, null), limits: options);
                return PortableResult(inspected);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            return new(null, [], [ex.Message]);
        }
        await SunderArchive.ExtractAtomicAsync(packagePath, destination, options);
        return await ValidateExtractedPackageCoreAsync(destination, options.MaxMetadataJsonBytes,
            token, ioObserver: null, inspect: true);
    }

    private static SunderPackageArchiveValidationResult PortableResult(SunderPortableInspection verified)
        => new(verified.Package, [], []) { ContentIndex = verified.Index, SourceContentIdentity = verified.ContentIdentity };

    /// <summary>Validate all local output and bind the exact metadata to its reload identity.</summary>
    public static Task<SunderPackageArchiveValidationResult> InspectDevelopmentAsync(
        string folder, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var root = SunderPackageInspectionFiles.Normalize(folder);
        SunderPackageInspectionFiles.EnsureSafePath(root);
        return ValidateExtractedPackageCoreAsync(root, SunderArchiveExtractionOptions.Default.MaxMetadataJsonBytes,
            cancellationToken, ioObserver: null, inspect: true, development: true);
    }

    public static Task<SunderPackageArchiveValidationResult> ExtractAndValidateAsync(
        string packagePath,
        string stagingPath,
        CancellationToken cancellationToken = default)
        => ExtractAndValidateAsync(
            packagePath,
            stagingPath,
            SunderArchiveExtractionOptions.Default with { CancellationToken = cancellationToken });

    public static async Task<SunderPackageArchiveValidationResult> ExtractAndValidateAsync(
        string packagePath,
        string stagingPath,
        SunderArchiveExtractionOptions options)
    {
        await SunderArchive.ExtractAtomicAsync(packagePath, stagingPath, options);
        return await ValidateExtractedPackageAsync(stagingPath, options.MaxMetadataJsonBytes, options.CancellationToken);
    }

    public static void ExtractArchive(string packagePath, string stagingPath)
        => SunderArchive.ExtractAtomic(packagePath, stagingPath);

    public static Task<SunderPackageArchiveValidationResult> ValidateExtractedPackageAsync(
        string stagingPath,
        CancellationToken cancellationToken = default)
        => ValidateExtractedPackageAsync(
            stagingPath,
            SunderArchiveExtractionOptions.Default.MaxMetadataJsonBytes,
            cancellationToken);

    public static async Task<SunderPackageArchiveValidationResult> ValidateExtractedPackageAsync(
        string stagingPath,
        int maxMetadataJsonBytes,
        CancellationToken cancellationToken = default)
        => await ValidateExtractedPackageCoreAsync(
            stagingPath,
            maxMetadataJsonBytes,
            cancellationToken,
            ioObserver: null);

    internal static Task<SunderPackageArchiveValidationResult> ValidateExtractedPackageAsync(
        string stagingPath,
        CancellationToken cancellationToken,
        ISunderPackageValidationIoObserver ioObserver)
        => ValidateExtractedPackageCoreAsync(
            stagingPath,
            SunderArchiveExtractionOptions.Default.MaxMetadataJsonBytes,
            cancellationToken,
            ioObserver);

    // A Host development source contains every declared file.
    internal static Task<SunderPackageArchiveValidationResult> ValidateDevelopmentAsync(
        string folder, CancellationToken token, ISunderPackageValidationIoObserver? observer = null)
        => ValidateExtractedPackageCoreAsync(folder, SunderArchiveExtractionOptions.Default.MaxMetadataJsonBytes,
            token, observer, development: true);

    // Host-owned installed projections retain the complete source manifest. Their
    // acquisition scope is supplied by the trusted installation transaction, never
    // inferred from missing files or accepted from an ordinary package archive.
    internal static Task<SunderPackageArchiveValidationResult> ValidateExtractedProjectionSetAsync(
        string stagingPath,
        IReadOnlyList<SunderPackageTargetKey> acquiredTargets,
        CancellationToken cancellationToken = default,
        ISunderPackageValidationIoObserver? ioObserver = null,
        string? installedContentIdentity = null,
        IEnumerable<(string Sha256, long Size, Func<Stream> Open)>? installedUiObjects = null)
    {
        ArgumentNullException.ThrowIfNull(acquiredTargets);
        return ValidateExtractedPackageCoreAsync(stagingPath,
            SunderArchiveExtractionOptions.Default.MaxMetadataJsonBytes, cancellationToken, ioObserver, acquiredTargets,
            installedContentIdentity: installedContentIdentity, installedUiObjects: installedUiObjects);
    }

    internal static async Task<SunderPackageArchiveValidationResult> ExtractAndValidateProjectionSetAsync(
        string packagePath,
        string stagingPath,
        IReadOnlyList<SunderPackageTargetKey> acquiredTargets,
        CancellationToken cancellationToken = default)
    {
        await SunderArchive.ExtractAtomicAsync(packagePath, stagingPath,
            SunderArchiveExtractionOptions.Default with { CancellationToken = cancellationToken });
        return await ValidateExtractedProjectionSetAsync(stagingPath, acquiredTargets, cancellationToken);
    }

    private static async Task<SunderPackageArchiveValidationResult> ValidateExtractedPackageCoreAsync(
        string stagingPath,
        int maxMetadataJsonBytes,
        CancellationToken cancellationToken,
        ISunderPackageValidationIoObserver? ioObserver,
        IReadOnlyList<SunderPackageTargetKey>? acquiredTargets = null,
        bool inspect = false,
        string? installedContentIdentity = null,
        bool development = false,
        IEnumerable<(string Sha256, long Size, Func<Stream> Open)>? installedUiObjects = null)
    {
        var warnings = new List<string>();
        var errors = new List<string>();
        var manifestFilePath = SunderArchive.ResolveFile(stagingPath, ManifestPath);
        var contentIndexFilePath = SunderArchive.ResolveFile(stagingPath, ContentIndexPath);

        if (!File.Exists(manifestFilePath))
        {
            errors.Add($"Package archive is missing {SunderPackageFormat.ManifestPath}.");
        }

        if (!File.Exists(contentIndexFilePath))
        {
            errors.Add($"Package archive is missing {SunderPackageFormat.ContentIndexPath}.");
        }

        if (errors.Count > 0)
        {
            return new SunderPackageArchiveValidationResult(null, warnings, errors);
        }

        SunderPackageManifest? manifest;
        SunderPackageContentIndex? contentIndex;
        string manifestJson, indexJson;
        try
        {
            manifestJson = await SunderArchiveMetadataReader.ReadJsonAsync(
                stagingPath, ManifestPath, maxMetadataJsonBytes, cancellationToken, ioObserver);
            if ((development || installedContentIdentity is not null)
                && SunderPortableManifest.IsPortable(Encoding.UTF8.GetBytes(manifestJson)))
            {
                SunderPortableProjection? selection = null;
                if (installedContentIdentity is not null)
                {
                    var declared = SunderPortableManifest.Parse(Encoding.UTF8.GetBytes(manifestJson));
                    if (acquiredTargets is null || acquiredTargets.Count != (declared.Package.Targets!.Count == 0 ? 0 : 1)
                        || acquiredTargets.Any(key => key.Role != SunderPackageFormat.RuntimeHostRole))
                        throw new InvalidDataException("A portable installation requires exactly its selected Worker and UI.");
                    selection = new(installedContentIdentity, declared.Ui is not null,
                        acquiredTargets.Count == 0 ? null : acquiredTargets[0].Rid);
                }
                var verified = await SunderPortableArchive.InspectDirectoryAsync(stagingPath, cancellationToken, selection, installedUiObjects);
                if (development && verified.ContentIdentity != await CurrentIdentityAsync())
                    throw new IOException("Development metadata changed during output validation.");
                return PortableResult(verified);
            }
            manifest = StrictJsonSerializer.Deserialize(manifestJson, JsonContext.SunderPackageManifest);
            indexJson = await SunderArchiveMetadataReader.ReadJsonAsync(
                stagingPath, ContentIndexPath, maxMetadataJsonBytes, cancellationToken, ioObserver);
            contentIndex = StrictJsonSerializer.Deserialize(indexJson, JsonContext.SunderPackageContentIndex);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            errors.Add($"Failed to parse package metadata: {ex.Message}");
            return new SunderPackageArchiveValidationResult(null, warnings, errors);
        }

        // Installed sets describe the native Host. Browser publications use
        // standalone projections and never add an acquired native role.
        if (acquiredTargets is not null && (acquiredTargets.Count > SunderPackageFormat.MaxTargets
            || acquiredTargets.Distinct().Count() != acquiredTargets.Count
            || acquiredTargets.Any(key => !SunderPackageFormat.IsHostRole(key.Role) || !SunderPackageFormat.IsRuntimeIdentifier(key.Rid))))
        {
            errors.Add("Installed projection acquisition targets are invalid or duplicated.");
        }
        SunderPackageManifestValidator.ValidateCore(manifest, stagingPath, errors, acquiredTargets?.ToHashSet());
        await PackageContentIndexValidator.ValidateAsync(
            contentIndex,
            stagingPath,
            errors,
            cancellationToken,
            acquiredTargets is null && manifest?.ManifestVersion == SunderPackageFormat.BrowserManifestVersion,
            ioObserver);
        string? identity = null;
        if (inspect && errors.Count == 0)
        {
            // Strict UTF-8 preserves the exact bytes, including line endings.
            // Recheck after the digest pass over the payload, before handing
            // a reload identity to a caller observing a live build directory.
            identity = await CurrentIdentityAsync(manifestJson, indexJson);
        }
        return new SunderPackageArchiveValidationResult(errors.Count == 0 ? manifest : null, warnings, errors)
        {
            ContentIndex = errors.Count == 0 ? contentIndex : null,
            SourceContentIdentity = identity,
        };

        async Task<string> CurrentIdentityAsync(string? originalManifest = null, string? originalIndex = null)
        {
            async Task<byte[]> VerifiedHash(ArchiveRelativePath path, string? original)
            {
                var current = await SunderArchiveMetadataReader.ReadJsonAsync(
                    stagingPath, path, maxMetadataJsonBytes, cancellationToken);
                if (original is not null && current != original) throw new IOException("Development metadata changed during output validation.");
                return SHA256.HashData(Encoding.UTF8.GetBytes(current));
            }
            return SunderPackageInspectionFiles.ContentIdentity(
                await VerifiedHash(ManifestPath, originalManifest), await VerifiedHash(ContentIndexPath, originalIndex));
        }
    }
}
