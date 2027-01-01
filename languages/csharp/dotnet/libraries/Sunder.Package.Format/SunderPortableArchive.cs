using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Sunder.Package.Format.SunderPackageFormat;

namespace Sunder.Package.Format;

// Projection selection comes from the caller's verified full release. Missing
// bytes in a ZIP can never turn full inspection into projection inspection.
internal sealed record SunderPortableProjection(string ContentIdentity, bool IncludeUi, string? WorkerRid);

internal sealed record SunderPortableInspection(SunderPackageManifest Package, SunderPackageContentIndex Index,
    string ContentIdentity, SunderUiDeclaration? Ui, SunderUiInventory? Inventory, IReadOnlyList<string> WorkerRids)
{
    internal string Id => Package.Id!;
    internal string Version => Package.Version!;
}

internal static class SunderPortableArchive
{
    private sealed record Entry(long Length, Func<Stream> Open);

    internal static async Task<SunderPortableInspection> InspectAsync(Stream input,
        SunderPortableProjection? projection = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!input.CanSeek || input.Length is <= 0 or > MaxArchiveBytes)
            throw new InvalidDataException("A bounded, seekable portable package is required.");
        var options = SunderArchiveExtractionOptions.Default with { CancellationToken = token };
        using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: Encoding.UTF8);
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var (entry, path, directory) in SunderArchiveExtractor.CheckedEntries(archive, options))
        {
            if (directory) throw new InvalidDataException("Portable package archives contain files only.");
            entries.Add(path.ToString(), new(entry.Length, entry.Open));
        }
        return await InspectEntriesAsync(entries, projection, options);
    }

    // Build owns this tree under its output lock. Use the same entry validation
    // as Pack, without compressing the entire package on each development edit.
    internal static Task<SunderPortableInspection> InspectDirectoryAsync(string root, CancellationToken token = default)
    {
        var options = SunderArchiveExtractionOptions.Default with { CancellationToken = token };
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
        return InspectEntriesAsync(entries, null, options);
    }

    private static async Task<SunderPortableInspection> InspectEntriesAsync(Dictionary<string, Entry> entries,
        SunderPortableProjection? projection, SunderArchiveExtractionOptions options)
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
        var includeUi = projection?.IncludeUi ?? source.Ui is not null;
        var acquired = targets.Where(key => projection is null || key.Rid == projection.WorkerRid).ToHashSet();
        if (includeUi && source.Ui is null || !includeUi && acquired.Count == 0
            || projection?.WorkerRid is not null && acquired.Count != 1)
            throw new InvalidDataException("Portable projection requests an unavailable role.");

        var rows = ValidateIndex(index, entries, manifestBytes.Length, Convert.ToHexStringLower(manifestHash),
            source, includeUi, acquired, options);
        var errors = new List<string>();
        // Check the full declaration, even for RIDs that were not downloaded.
        PackageTargetValidator.Validate(manifest, rows.Keys.Select(name => ArchiveRelativePath.Parse(name)),
            errors, hasPortableUi: source.Ui is not null, index: rows);
        if (errors.Count != 0) throw new InvalidDataException(string.Join(" | ", errors));

        SunderUiInventory? inventory = null;
        if (includeUi)
        {
            inventory = await SunderUiInventory.ReadAsync(source.Ui!.InventorySha256,
                rows.Values.Where(row => IsUi(row.Path!)), entries.Where(pair => IsUi(pair.Key))
                    .Select(pair => (pair.Key, pair.Value.Length, pair.Value.Open)), token);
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
                var path = ArchiveRelativePath.Parse(name).ToPlatformPath(scratch.FullName);
                await VerifyAndStageAsync(entry, path, rows[name], buffer, token);
                files.Add(name, path);
            }
            PackageAssetValidator.ValidateIcon(manifest, files, errors);
            if (source.Ui is not null)
                foreach (var view in source.Ui.Views)
                    PackageAssetValidator.ValidateIconPath(view.Icon, files, errors);
            PackageContractValidator.Validate(manifest, files, errors, ui: source.Ui);
            PackageDotNetWorkerValidator.Validate(manifest, files, errors, acquired);
            token.ThrowIfCancellationRequested();
            if (errors.Count != 0) throw new InvalidDataException(string.Join(" | ", errors));
            return new(manifest, index!, identity, includeUi ? source.Ui : null, inventory,
                Array.AsReadOnly(acquired.Select(key => key.Rid).Order(StringComparer.Ordinal).ToArray()));
        }
        finally { SunderArchiveFileSystem.TryDeleteDirectory(scratch.FullName); }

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
        SunderPortableManifest source, bool includeUi, IReadOnlySet<SunderPackageTargetKey> acquired,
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
                selected = layer == SunderPackagePayloadLayer.Shared ||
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
