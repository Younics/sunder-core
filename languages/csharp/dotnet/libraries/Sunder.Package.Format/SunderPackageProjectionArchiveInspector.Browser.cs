using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Sunder.Package.Format;

internal sealed record SunderBrowserProjectionFile(string Name, string Sha256, ReadOnlyMemory<byte> Bytes);

internal sealed record SunderBrowserProjection(
    SunderPackageProjectionDescriptor Descriptor,
    SunderPackageTargetManifest Target,
    IReadOnlyList<SunderBrowserProjectionFile> Files);

public static partial class SunderPackageProjectionArchiveInspector
{
    // The Host needs the whole bounded presentation in memory for range reads.
    // Verify the exact buffers it will serve, without publishing an extracted tree.
    internal static async Task<SunderBrowserProjection> ReadBrowserAsync(Stream input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!input.CanSeek) throw new InvalidDataException("A seekable Browser archive is required.");
        var options = SunderArchiveExtractionOptions.Default with
        {
            MaxEntryUncompressedBytes = SunderPackageFormat.MaxBrowserFileBytes,
            MaxTotalUncompressedBytes = SunderPackageFormat.MaxBrowserPayloadBytes
                + 3L * SunderArchiveExtractionOptions.Default.MaxMetadataJsonBytes,
            CancellationToken = token,
        };
        using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: Encoding.UTF8);
        var entries = new Dictionary<ArchiveRelativePath, ZipArchiveEntry>();
        var directories = new List<ArchiveRelativePath>();
        var key = SunderPackageProjectionKey.App(SunderPackageFormat.BrowserRid);
        foreach (var (entry, path, directory) in SunderArchiveExtractor.CheckedEntries(archive, options))
        {
            if (directory)
            {
                directories.Add(path);
                continue;
            }
            if (MetadataPaths.Contains(path.ToString()))
            {
                if (entry.Length > options.MaxMetadataJsonBytes)
                    throw new InvalidDataException($"Metadata file '{path}' exceeds the {options.MaxMetadataJsonBytes}-byte limit.");
            }
            else if (!SunderPackageProjectionFormat.TryMapPayloadPath(key, path, out _, out _))
                throw new InvalidDataException($"File '{path}' is outside the Browser projection.");
            entries.Add(path, entry);
        }

        var errors = new List<string>();
        if (!PackageContentIndexValidator.ValidateBrowserPayload(
                entries.Select(row => (row.Key, row.Value)), static entry => entry.Length, errors))
            throw new InvalidDataException(errors[0]);

        var files = new Dictionary<ArchiveRelativePath, ProjectionFile>();
        var extra = new byte[1];
        foreach (var (path, entry) in entries)
        {
            token.ThrowIfCancellationRequested();
            var bytes = new byte[checked((int)entry.Length)];
            await using var stream = entry.Open();
            // Header bounds apply to actual bytes only if we reject both short
            // and overlong streams, including entries declared empty.
            if (await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, token) != bytes.Length
                || await stream.ReadAsync(extra, token) != 0)
                throw new InvalidDataException($"Archive entry '{path}' length metadata does not match its content.");
            files.Add(path, new(null, bytes));
        }

        var metadata = new Dictionary<string, MetadataFile>(StringComparer.Ordinal);
        SunderPackageProjectionDescriptor? descriptor;
        SunderPackageManifest? manifest;
        SunderPackageContentIndex? index;
        try
        {
            foreach (var path in MetadataPaths)
            {
                if (!files.TryGetValue(ArchiveRelativePath.Parse(path), out var file))
                    throw new InvalidDataException($"Projection archive is missing {path}.");
                metadata.Add(path, new(file.Bytes!, StrictUtf8.GetString(file.Bytes!)));
            }
            (descriptor, manifest, index) = ParseMetadata(metadata);
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException)
        {
            throw new InvalidDataException("Failed to parse Browser projection metadata.", error);
        }
        ValidateMetadata(metadata, descriptor, manifest, stagingPath: null, errors);
        var payload = await ValidatePayloadAsync(index, key, manifest, files, directories, true, errors, token);
        token.ThrowIfCancellationRequested();
        if (errors.Count != 0) throw new InvalidDataException(string.Join(" | ", errors));

        var target = new SunderPackageTargetKey(SunderPackageFormat.AppHostRole, SunderPackageFormat.BrowserRid);
        if (!SunderPackageTargetResolver.TryResolveTarget(manifest!, target, out var browser)
            || browser?.Kind != SunderPackageFormat.BrowserTargetKind)
            throw new InvalidDataException("The projection is missing its Browser target.");
        var plan = SunderPackageTargetResolver.CreateProjectionPlan(target, payload);
        var hashes = index!.Files!.ToDictionary(entry => entry!.Path!, entry => entry!.Sha256!, StringComparer.Ordinal);
        var assets = plan.Files.Select(file => new SunderBrowserProjectionFile(
            file.LogicalPath.ToString(), hashes[file.PhysicalPath.ToString()], files[file.PhysicalPath].Bytes!)).ToArray();
        return new(descriptor!, browser, Array.AsReadOnly(assets));
    }
}
