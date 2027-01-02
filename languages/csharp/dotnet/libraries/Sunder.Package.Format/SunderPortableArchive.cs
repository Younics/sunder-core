using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Sunder.Package.Format.SunderPackageFormat;

namespace Sunder.Package.Format;

// Projection selection comes from the caller's verified full release. Missing
// bytes in a ZIP can never turn full inspection into projection inspection.
// A null IncludeUi requires every declared UI file, including for a package
// whose declaration will only be read during installation.
internal sealed record SunderPortableProjection(string ContentIdentity, bool? IncludeUi, string? WorkerRid);

internal sealed record SunderPortableInspection(SunderPackageManifest Package, SunderPackageContentIndex Index,
    string ContentIdentity, SunderUiDeclaration? Ui, SunderUiInventory? Inventory, IReadOnlyList<string> WorkerRids)
{
    internal string Id => Package.Id!;
    internal string Version => Package.Version!;
}

internal static class SunderPortableArchive
{
    private sealed record Entry(long Length, Func<Stream> Open);

    // This bounded discriminator only chooses a reader. That reader must
    // still inspect the entire container, including duplicates and links.
    internal static async Task<bool> IsPortableAsync(Stream input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (input.Length is <= 0 or > MaxArchiveBytes) throw new InvalidDataException("Invalid package archive size.");
        using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: Encoding.UTF8);
        var options = SunderArchiveExtractionOptions.Default;
        if (archive.Entries.Count > options.MaxEntries || archive.GetEntry(ManifestPath) is not { } entry
            || entry.Length <= 0 || entry.Length > options.MaxMetadataJsonBytes) return false;
        var bytes = new byte[(int)entry.Length];
        await using var stream = entry.Open();
        await stream.ReadExactlyAsync(bytes, token);
        return SunderPortableManifest.IsPortable(bytes);
    }

    internal static async Task<SunderPortableInspection> InspectAsync(Stream input,
        SunderPortableProjection? projection = null, CancellationToken token = default,
        (string Directory, string? Rid)? extract = null, SunderArchiveExtractionOptions? limits = null,
        Action<string, ReadOnlyMemory<byte>>? stageUiObject = null)
    {
        token.ThrowIfCancellationRequested();
        if (!input.CanSeek || input.Length is <= 0 or > MaxArchiveBytes)
            throw new InvalidDataException("A bounded, seekable portable package is required.");
        var options = (limits ?? SunderArchiveExtractionOptions.Default) with { CancellationToken = token };
        options.Validate();
        using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: Encoding.UTF8);
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var (entry, path, directory) in SunderArchiveExtractor.CheckedEntries(archive, options))
        {
            if (directory) throw new InvalidDataException("Portable package archives contain files only.");
            entries.Add(path.ToString(), new(entry.Length, entry.Open));
        }
        return await InspectEntriesAsync(entries, projection, options, extract, stageUiObject: stageUiObject);
    }

    // The local archive and trusted Registry acquisition both carry the two
    // original metadata files. Never infer a partial acquisition from disk.
    internal static Task<SunderPortableInspection> InspectDirectoryAsync(string root, CancellationToken token = default,
        SunderPortableProjection? projection = null,
        IEnumerable<(string Sha256, long Size, Func<Stream> Open)>? installedUiObjects = null)
    {
        var options = SunderArchiveExtractionOptions.Default with { CancellationToken = token };
        var entries = DirectoryEntries(root, options);
        // Only a Host-selected installation can supply objects separately.
        // The original index and inventory must agree with the entire union,
        // and ReadAsync still verifies the physical length, digest and type.
        if (installedUiObjects is not null)
        {
            foreach (var (digest, size, open) in installedUiObjects)
            {
                token.ThrowIfCancellationRequested();
                if (projection?.IncludeUi != true || entries.Count >= options.MaxEntries
                    || !PackageContentSignatureValidator.IsLowercaseSha256(digest)
                    || !entries.TryAdd(SunderUiInventory.ObjectRoot + digest, new(size, open)))
                    throw new InvalidDataException("Unexpected or duplicate installed UI object.");
            }
        }
        return InspectEntriesAsync(entries, projection, options);
    }

    // A distribution file is only one part of an acquisition. It has a
    // descriptor in addition to the complete, byte-exact release metadata.
    // Only the combined acquisition can be used as an installation.
    internal static Task<SunderPortableInspection> InspectLayerAsync(string root, SunderPackageProjectionKey layer,
        CancellationToken token)
    {
        var options = SunderArchiveExtractionOptions.Default with { CancellationToken = token };
        var entries = DirectoryEntries(root, options);
        if (!entries.Remove(SunderPackageProjectionFormat.DescriptorPath) || !layer.IsValid
            || layer.Kind is not (SunderPackageProjectionFormat.SharedKind or RuntimeHostRole))
            throw new InvalidDataException("A portable projection requires a shared or exact Worker descriptor.");
        return InspectEntriesAsync(entries, null, options, layer: layer);
    }

    private static Dictionary<string, Entry> DirectoryEntries(string root, SunderArchiveExtractionOptions options)
    {
        var token = options.CancellationToken;
        token.ThrowIfCancellationRequested();
        SunderPackageInspectionFiles.EnsureSafePath(root);
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var (path, file) in SunderArchiveFileSystem.EnumerateFiles(root, options.MaxEntries, token))
        {
            entries.Add(path.ToString(), new(new FileInfo(file).Length, () =>
            {
                SunderPackageInspectionFiles.EnsureSafePath(file);
                return File.OpenRead(file);
            }));
        }
        return entries;
    }

    private static async Task<SunderPortableInspection> InspectEntriesAsync(Dictionary<string, Entry> entries,
        SunderPortableProjection? projection, SunderArchiveExtractionOptions options,
        (string Directory, string? Rid)? extract = null, SunderPackageProjectionKey? layer = null,
        Action<string, ReadOnlyMemory<byte>>? stageUiObject = null)
    {
        var token = options.CancellationToken;

        var manifestBytes = await MetadataAsync(ManifestPath);
        var indexBytes = await MetadataAsync(ContentIndexPath);
        var manifestHash = SHA256.HashData(manifestBytes);
        var identity = SunderPackageInspectionFiles.ContentIdentity(manifestHash, SHA256.HashData(indexBytes));
        if (projection is not null && projection.ContentIdentity != identity)
            throw new InvalidDataException("The selected release differs from the portable projection.");

        SunderPortableManifest source;
        SunderPackageContentIndex? index;
        try
        {
            source = SunderPortableManifest.Parse(manifestBytes);
            index = JsonSerializer.Deserialize(indexBytes, SunderPortableManifest.Json.SunderPackageContentIndex);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Invalid portable package metadata.", error);
        }
        var manifest = source.Package;
        var targets = SunderPackageTargetResolver.EnumerateTargets(manifest);
        var includeShared = layer?.Kind != RuntimeHostRole;
        var includeUi = includeShared && (projection?.IncludeUi ?? source.Ui is not null);
        var workerRid = layer?.Rid ?? projection?.WorkerRid;
        var acquired = targets.Where(key => layer is null && projection is null || key.Rid == workerRid).ToHashSet();
        if (includeUi && source.Ui is null || !includeUi && acquired.Count == 0 && layer is null
            || workerRid is not null && acquired.Count != 1)
            throw new InvalidDataException("Portable projection requests an unavailable role.");

        var rows = ValidateIndex(index, entries, manifestBytes.Length, Convert.ToHexStringLower(manifestHash),
            source, includeShared, includeUi, acquired, options);
        var errors = new List<string>();
        // Check the full declaration, even for RIDs that were not downloaded.
        PackageTargetValidator.Validate(manifest, rows.Keys.Select(name => ArchiveRelativePath.Parse(name)),
            errors, hasPortableUi: source.Ui is not null, index: rows);
        if (errors.Count != 0) throw new InvalidDataException(string.Join(" | ", errors));

        if (extract is { } stage)
        {
            // A local inspection takes every file. An installation additionally
            // selects the exact Worker to retain after inspecting the archive.
            if (stage.Rid is null && projection is not null)
                throw new InvalidDataException("A local inspection requires the complete release.");
            if (stage.Rid is not null && (!IsRuntimeIdentifier(stage.Rid)
                || targets.Count != 0 && !acquired.Any(key => key.Rid == stage.Rid)
                || source.Ui is not null && !includeUi))
                throw new InvalidDataException($"The portable acquisition does not include the UI and exact Worker for current RID '{stage.Rid}'.");
            SunderPackageInspectionFiles.EnsureSafePath(stage.Directory);
            if (Path.Exists(stage.Directory)) throw new IOException("Portable installation staging already exists.");
            Stage(ManifestPath, manifestBytes);
            Stage(ContentIndexPath, indexBytes);
        }

        SunderUiInventory? inventory = null;
        if (includeUi)
        {
            inventory = await SunderUiInventory.ReadAsync(source.Ui!.InventorySha256,
                rows.Values.Where(row => IsUi(row.Path!)), entries.Where(pair => IsUi(pair.Key))
                    .Select(pair => (pair.Key, pair.Value.Length, pair.Value.Open)), token, extract is null ? null : Stage);
        }

        // Existing descriptor, icon and .NET module validators operate on
        // private files. UI objects stay out of all native payload unions.
        var scratch = Directory.CreateTempSubdirectory("sunder-portable-");
        try
        {
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            var buffer = new byte[81_920];
            foreach (var (name, entry) in entries)
            {
                token.ThrowIfCancellationRequested();
                if (name is ManifestPath or ContentIndexPath || IsUi(name)) continue;
                // A full local archive must pass inspection for every RID.
                // Retain only the selected union, in the same transaction as
                // its UI files. Other Workers never enter installed storage.
                var destination = scratch.FullName;
                if (extract is { } selected && TryClassifyPayloadPath(name, out var payloadLayer, out _, out var rid, out _)
                    && (selected.Rid is null || payloadLayer != SunderPackagePayloadLayer.Target || rid == selected.Rid))
                    destination = selected.Directory;
                var path = ArchiveRelativePath.Parse(name).ToPlatformPath(destination);
                await VerifyAndStageAsync(entry, path, rows[name], buffer, token);
                files.Add(name, path);
            }
            if (includeShared)
            {
                PackageAssetValidator.ValidateIcon(manifest, files, errors);
                if (source.Ui is not null)
                    foreach (var view in source.Ui.Views)
                        PackageAssetValidator.ValidateIconPath(view.Icon, files, errors);
            }
            PackageContractValidator.Validate(manifest, files, errors, validateDescriptorPayload: includeShared, ui: source.Ui);
            PackageDotNetWorkerValidator.Validate(manifest, files, errors, acquired);
            foreach (var target in manifest.Targets!)
            {
                if (target is not { Kind: NativeWorkerTargetKind, Rid: { } rid }
                    || !acquired.Contains(new(RuntimeHostRole, rid))) continue;
                token.ThrowIfCancellationRequested();
                NativeWorkerProfile.ValidateExecutable(files[NativeWorkerProfile.PayloadPath(rid)], rid);
            }
            token.ThrowIfCancellationRequested();
            if (errors.Count != 0) throw new InvalidDataException(string.Join(" | ", errors));
            return new(manifest, index!, identity, includeUi ? source.Ui : null, inventory,
                Array.AsReadOnly(acquired.Select(key => key.Rid).Order(StringComparer.Ordinal).ToArray()));
        }
        finally { SunderArchiveFileSystem.TryDeleteDirectory(scratch.FullName); }

        void Stage(string name, ReadOnlyMemory<byte> bytes)
        {
            token.ThrowIfCancellationRequested();
            if (extract?.Rid is not null && stageUiObject is not null && name.StartsWith(SunderUiInventory.ObjectRoot, StringComparison.Ordinal))
            {
                stageUiObject(name[SunderUiInventory.ObjectRoot.Length..], bytes);
                return;
            }
            var file = ArchiveRelativePath.Parse(name).ToPlatformPath(extract!.Value.Directory);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using var output = File.Open(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            output.Write(bytes.Span);
        }

        async Task<byte[]> MetadataAsync(string name)
        {
            if (!entries.TryGetValue(name, out var entry) || entry.Length == 0 || entry.Length > options.MaxMetadataJsonBytes)
                throw new InvalidDataException($"Missing or invalid portable package metadata '{name}'.");
            var bytes = new byte[(int)entry.Length];
            await using var stream = entry.Open();
            if (await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, token) != bytes.Length
                || await stream.ReadAsync(new byte[1], token) != 0)
                throw new InvalidDataException("Invalid portable package metadata length.");
            return bytes;
        }
    }

    private static Dictionary<string, SunderPackageContentIndexEntry> ValidateIndex(SunderPackageContentIndex? index,
        IReadOnlyDictionary<string, Entry> entries, int manifestSize, string manifestDigest,
        SunderPortableManifest source, bool includeShared, bool includeUi, IReadOnlySet<SunderPackageTargetKey> acquired,
        SunderArchiveExtractionOptions options)
    {
        if (index is not { SchemaVersion: CurrentContentIndexVersion, Files: { Count: > 0 and <= MaxContentIndexEntries } files }
            || files.Count >= options.MaxEntries) // Reserve the index's own ZIP entry.
            throw new InvalidDataException("Invalid portable package content index.");
        var names = new ArchivePathRegistry();
        var rows = new Dictionary<string, SunderPackageContentIndexEntry>(StringComparer.Ordinal);
        var remaining = options.MaxTotalUncompressedBytes - entries[ContentIndexPath].Length;
        var expectedCount = 1; // The index never lists itself.
        var errors = new List<string>();
        foreach (var row in files)
        {
            options.CancellationToken.ThrowIfCancellationRequested();
            if (row?.Path is not { } name || !PackageContentSignatureValidator.IsLowercaseSha256(row.Sha256)
                || row.Size < 0 || row.Size > options.MaxEntryUncompressedBytes || row.Size > remaining)
                throw new InvalidDataException("Invalid portable package content index entry.");
            remaining -= row.Size;
            names.Register(ArchiveRelativePath.Parse(name, options.MaxPathLength, options.MaxPathDepth), isDirectory: false);
            rows.Add(name, row);
            bool selected;
            if (name == ManifestPath) selected = true;
            else if (IsUi(name))
            {
                if (source.Ui is null) throw new InvalidDataException("Undeclared UI payload.");
                selected = includeUi;
            }
            else
            {
                if (!TryClassifyPayloadPath(name, out var layer, out var role, out var rid, out _)
                    || role is not (null or RuntimeHostRole))
                    throw new InvalidDataException($"File '{name}' is outside the portable package roots.");
                PackageContentIndexValidator.ValidateModelProjectionPath(name, errors);
                selected = layer == SunderPackagePayloadLayer.Shared ? includeShared :
                    acquired.Any(key => layer == SunderPackagePayloadLayer.RoleShared || key.Rid == rid);
            }
            if (!selected) continue;
            if (!entries.TryGetValue(name, out var entry) || row.Size != entry.Length)
                throw new InvalidDataException($"Missing or incorrectly sized portable package entry '{name}'.");
            expectedCount++;
        }
        if (errors.Count != 0) throw new InvalidDataException(errors[0]);
        if (entries.Count != expectedCount || !rows.TryGetValue(ManifestPath, out var manifest)
            || manifest.Size != manifestSize || manifest.Sha256 != manifestDigest)
            throw new InvalidDataException("Unexpected file or incorrect manifest binding in portable package.");
        if (source.Ui is not null && !includeUi)
            SunderUiInventory.ValidateIndex(source.Ui.InventorySha256, rows.Values.Where(row => IsUi(row.Path!)),
                options.CancellationToken);
        return rows;
    }

    private static bool IsUi(string name) => name.StartsWith("ui/", StringComparison.Ordinal);

    private static async Task VerifyAndStageAsync(Entry entry, string path,
        SunderPackageContentIndexEntry row, byte[] buffer, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var input = entry.Open();
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var remaining = row.Size;
        while (remaining > 0)
        {
            var chunk = buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length));
            if (await input.ReadAtLeastAsync(chunk, chunk.Length, throwOnEndOfStream: false, token) != chunk.Length)
                throw new InvalidDataException("Incomplete portable package content.");
            hash.AppendData(chunk.Span);
            await output.WriteAsync(chunk, token);
            remaining -= chunk.Length;
        }
        if (await input.ReadAsync(buffer.AsMemory(0, 1), token) != 0
            || Convert.ToHexStringLower(hash.GetHashAndReset()) != row.Sha256)
            throw new InvalidDataException($"Incorrect portable package content for '{row.Path}'.");
    }
}
