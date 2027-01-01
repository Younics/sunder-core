using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Sunder.Package.Format;

// Logical names belong to the UI. Physical objects are addressed only by digest.
// Inventory identity authenticates neither a release nor a view's service grants.
internal sealed class SunderUiInventory
{
    internal const string Protocol = "sunder.ui.v1";
    internal const string InventoryPath = "ui/objects.json";
    internal const string ObjectRoot = "ui/objects/";
    internal const int MaximumInventoryBytes = 256 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly byte[] _canonical;

    internal sealed record Asset(string Path, int Size, string Sha256, string MediaType);

    internal string Entry { get; }
    internal IReadOnlyList<Asset> Files { get; }
    internal string Sha256 { get; }
    internal byte[] ToCanonicalUtf8() => _canonical.ToArray();

    private SunderUiInventory(string entry, List<Asset> files)
    {
        files.Sort(static (a, b) => string.CompareOrdinal(a.Path, b.Path));
        if (!files.Any(file => file.Path == entry && file.MediaType == "text/javascript" && file.Size > 0))
            throw new InvalidDataException("The portable UI entry must name a nonempty JavaScript module.");
        Entry = entry;
        Files = files.AsReadOnly();
        _canonical = Write();
        Sha256 = Digest(_canonical);
    }

    internal static SunderUiInventory Create(string entry,
        IEnumerable<(string Path, ReadOnlyMemory<byte> Bytes)> inputs, CancellationToken token = default,
        Action<string, ReadOnlyMemory<byte>>? stageObject = null)
    {
        token.ThrowIfCancellationRequested();
        var bounds = new Bounds();
        var files = new List<Asset>();
        var staged = stageObject is null ? null : new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, bytes) in inputs)
        {
            token.ThrowIfCancellationRequested();
            var mediaType = bounds.Add(path, bytes.Length);
            ValidateContent(mediaType, bytes.Span);
            var digest = Digest(bytes.Span);
            files.Add(new(path, bytes.Length, digest, mediaType));
            // A build can stage and release one file at a time. Never skip
            // validation of a second logical use of the same bytes.
            if (stageObject is not null && staged!.Add(digest)) stageObject(digest, bytes);
        }
        return new(entry, files);
    }

    // Validate the metadata before acquiring any objects. Comparing the
    // complete encoding rejects aliases, duplicates, extra fields and noncanonical numbers.
    internal static SunderUiInventory Parse(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length is 0 or > MaximumInventoryBytes)
            throw new InvalidDataException("Invalid portable UI inventory size.");
        try
        {
            var root = JsonElement.Parse(utf8, new JsonDocumentOptions { MaxDepth = 3 });
            if (root.GetProperty("schemaVersion").GetInt32() != 1 || root.GetProperty("protocol").GetString() != Protocol)
                throw new InvalidDataException("Unsupported portable UI inventory.");
            var rows = root.GetProperty("files");
            if (rows.GetArrayLength() is 0 or > SunderPackageFormat.MaxBrowserFiles)
                throw new InvalidDataException("Invalid portable UI file count.");
            var files = new List<Asset>(rows.GetArrayLength());
            var sizes = new Dictionary<string, int>(StringComparer.Ordinal);
            var bounds = new Bounds();
            foreach (var row in rows.EnumerateArray())
            {
                var name = row.GetProperty("path").GetString() ?? "";
                var size = row.GetProperty("size").GetInt32();
                var mediaType = bounds.Add(name, size);
                var digest = row.GetProperty("sha256").GetString();
                if (row.GetProperty("source").GetString() != "package"
                    || row.GetProperty("mediaType").GetString() != mediaType
                    || digest is null || !PackageContentSignatureValidator.IsLowercaseSha256(digest)
                    || !sizes.TryAdd(digest, size) && sizes[digest] != size)
                    throw new InvalidDataException("Invalid portable UI object metadata.");
                files.Add(new(name, size, digest, mediaType));
            }
            var inventory = new SunderUiInventory(root.GetProperty("entry").GetString() ?? "", files);
            if (!utf8.SequenceEqual(inventory._canonical))
                throw new InvalidDataException("Expected a canonical portable UI inventory.");
            return inventory;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new InvalidDataException("Malformed portable UI inventory.", ex);
        }
    }

    internal static Dictionary<string, SunderPackageContentIndexEntry> ValidateIndex(string expectedSha256,
        IEnumerable<SunderPackageContentIndexEntry> index, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var rows = new Dictionary<string, SunderPackageContentIndexEntry>(StringComparer.Ordinal);
        foreach (var row in index)
        {
            token.ThrowIfCancellationRequested();
            if (rows.Count > SunderPackageFormat.MaxBrowserFiles || row?.Path is not { } path
                || !PackageContentSignatureValidator.IsLowercaseSha256(row.Sha256)
                || row.Size < 0 || !rows.TryAdd(path, row)
                || (path == InventoryPath
                    ? row.Size is 0 or > MaximumInventoryBytes || row.Sha256 != expectedSha256
                    : row.Size > SunderPackageFormat.MaxBrowserFileBytes || path != ObjectRoot + row.Sha256))
                throw new InvalidDataException("Invalid portable UI content index.");
        }
        if (rows.Count < 2 || !rows.ContainsKey(InventoryPath)
            || rows.Values.Where(row => row.Path != InventoryPath).Sum(row => row.Size) > SunderPackageFormat.MaxBrowserPayloadBytes)
            throw new InvalidDataException("Incomplete or oversized portable UI content index.");
        return rows;
    }

    // The full archive and an isolated UI projection carry the same layer.
    // The caller supplies only the UI entries from the checked container and
    // the corresponding rows from its verified content index.
    internal static async Task<SunderUiInventory> ReadAsync(
        string expectedSha256,
        IEnumerable<SunderPackageContentIndexEntry> index,
        IEnumerable<(string Path, long Size, Func<Stream> Open)> entries,
        CancellationToken token = default,
        Action<string, ReadOnlyMemory<byte>>? verified = null)
    {
        var rows = ValidateIndex(expectedSha256, index, token);
        var sources = new Dictionary<string, Func<Stream>>(StringComparer.Ordinal);
        foreach (var (path, size, open) in entries)
        {
            token.ThrowIfCancellationRequested();
            if (!rows.TryGetValue(path, out var row) || row.Size != size || !sources.TryAdd(path, open))
                throw new InvalidDataException("Unexpected, duplicate or incorrectly sized portable UI entry.");
        }
        if (sources.Count != rows.Count)
            throw new InvalidDataException("Incomplete portable UI payload.");

        var metadata = await ReadEntryAsync(InventoryPath);
        if (Digest(metadata) != expectedSha256)
            throw new InvalidDataException("Portable UI inventory digest mismatch.");
        var inventory = FromIndex(metadata, rows);
        verified?.Invoke(InventoryPath, metadata);
        foreach (var group in inventory.Files.GroupBy(file => file.Sha256, StringComparer.Ordinal))
        {
            var bytes = await ReadEntryAsync(ObjectRoot + group.Key);
            VerifyObject(group.Key, bytes, group);
            verified?.Invoke(ObjectRoot + group.Key, bytes);
        }
        token.ThrowIfCancellationRequested();
        return inventory;

        async Task<byte[]> ReadEntryAsync(string path)
        {
            token.ThrowIfCancellationRequested();
            await using var stream = sources[path]();
            var bytes = new byte[checked((int)rows[path].Size)];
            if (await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, token) != bytes.Length
                || await stream.ReadAsync(new byte[1], token) != 0)
                throw new InvalidDataException("Portable UI entry length differs from the content index.");
            return bytes;
        }
    }

    // The Host may check a retained inventory before deciding which objects
    // need transfer. Only a verified digest may be used for a later read.
    internal static SunderUiInventory FromIndex(ReadOnlySpan<byte> metadata,
        IReadOnlyDictionary<string, SunderPackageContentIndexEntry> rows)
    {
        var inventory = Parse(metadata);
        if (inventory.Files.DistinctBy(file => file.Sha256).Count() + 1 != rows.Count || inventory.Files.Any(file =>
                !rows.TryGetValue(ObjectRoot + file.Sha256, out var row) || row.Size != file.Size))
            throw new InvalidDataException("Portable UI inventory and content index disagree.");
        return inventory;
    }

    internal void VerifyObjects(IEnumerable<(string Sha256, ReadOnlyMemory<byte> Bytes)> objects,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var pending = Files.GroupBy(file => file.Sha256, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        foreach (var (digest, bytes) in objects)
        {
            token.ThrowIfCancellationRequested();
            if (!pending.Remove(digest, out var names) || names[0].Size != bytes.Length)
                throw new InvalidDataException("Unexpected, duplicate or incorrectly sized portable UI object.");
            VerifyObject(digest, bytes.Span, names);
        }
        if (pending.Count != 0) throw new InvalidDataException("Missing portable UI object.");
    }

    // Check all logical uses of shared bytes, even if a data file came first.
    private static void VerifyObject(string digest, ReadOnlySpan<byte> bytes, IEnumerable<Asset> names)
    {
        if (Digest(bytes) != digest) throw new InvalidDataException("Corrupted portable UI object.");
        foreach (var type in names.Select(file => file.MediaType).Distinct(StringComparer.Ordinal))
            ValidateContent(type, bytes);
    }

    private byte[] Write()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteNumber("schemaVersion", 1);
            json.WriteString("protocol", Protocol);
            json.WriteString("entry", Entry);
            json.WriteStartArray("files");
            foreach (var file in Files)
            {
                json.WriteStartObject();
                json.WriteString("path", file.Path);
                json.WriteNumber("size", file.Size);
                json.WriteString("sha256", file.Sha256);
                json.WriteString("mediaType", file.MediaType);
                json.WriteString("source", "package");
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        buffer.Write("\n"u8);
        return buffer.WrittenSpan.ToArray();
    }

    private static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static void ValidateContent(string type, ReadOnlySpan<byte> bytes)
    {
        if (type == "application/wasm" && !bytes.StartsWith("\0asm\u0001\0\0\0"u8))
            throw new InvalidDataException("Invalid portable UI WebAssembly header.");
        if (type is not ("text/javascript" or "text/css" or "application/json")) return;
        try { _ = StrictUtf8.GetCharCount(bytes); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid portable UI UTF-8.", ex); }
    }

    private sealed class Bounds
    {
        private readonly ArchivePathRegistry _paths = new();
        private int _count;
        private long _remaining = SunderPackageFormat.MaxBrowserPayloadBytes;

        internal string Add(string name, int size)
        {
            if (++_count > SunderPackageFormat.MaxBrowserFiles || size < 0
                || size > SunderPackageFormat.MaxBrowserFileBytes || size > _remaining)
                throw new InvalidDataException("Portable UI exceeds the file count or decoded byte limits.");
            _remaining -= size;
            var path = ArchiveRelativePath.Parse(name, SunderPackageFormat.MaxLogicalPathLength, SunderPackageFormat.MaxLogicalPathDepth);
            if (name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '-' or '_' or '.' or '~')))
                throw new InvalidDataException("Invalid portable UI asset name.");
            _paths.Register(path, isDirectory: false);
            return Path.GetExtension(name) switch
            {
                ".js" or ".mjs" => "text/javascript",
                ".wasm" => "application/wasm",
                ".css" => "text/css",
                ".json" => "application/json",
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".webp" => "image/webp",
                ".woff" => "font/woff",
                ".woff2" => "font/woff2",
                _ => "application/octet-stream",
            };
        }
    }
}
