using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Sunder.Package.Format.Tests;

public sealed class SunderUiInventoryTests
{
    private static byte[] Fixture(string name)
        => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "UiV1Conformance", name));

    private static readonly JsonElement Inputs = JsonElement.Parse(Fixture("inputs.json"));
    private static readonly string Entry = Inputs.GetProperty("entry").GetString()!;
    private static readonly (string Path, ReadOnlyMemory<byte> Bytes)[] Files = Inputs.GetProperty("files")
        .EnumerateArray().Select(row => (row[0].GetString()!, (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(row[1].GetString()!)))
        .ToArray();

    [Fact]
    public void NodeAndDotNetProduceTheSameBytesAndRequireExactObjectMembership()
    {
        var fixture = Fixture("objects.json");
        var created = SunderUiInventory.Create(Entry, Files);
        Assert.Equal(fixture, created.ToCanonicalUtf8());
        var parsed = SunderUiInventory.Parse(fixture);
        Array.Clear(fixture);
        Array.Clear(parsed.ToCanonicalUtf8());
        Assert.Equal(Inputs.GetProperty("sha256").GetString(), parsed.Sha256);
        Assert.Equal(parsed.Sha256, SunderUiInventory.Create(Entry, Files.Reverse()).Sha256);
        Assert.NotEqual(parsed.Sha256, SunderUiInventory.Create("ui/Z.js", Files).Sha256);
        Assert.Equal(created.ToCanonicalUtf8(), parsed.ToCanonicalUtf8());
        var objects = Files.Select(file => (Digest: Convert.ToHexStringLower(SHA256.HashData(file.Bytes.Span)), file.Bytes))
            .DistinctBy(file => file.Digest).ToArray();
        Assert.Equal(4, objects.Length);
        parsed.VerifyObjects(objects.Reverse());
        Assert.Throws<InvalidDataException>(() => parsed.VerifyObjects(objects[1..]));
        Assert.Throws<InvalidDataException>(() => parsed.VerifyObjects([.. objects, objects[0]]));
        Assert.Throws<InvalidDataException>(() => parsed.VerifyObjects([.. objects, (new string('a', 64), default)]));
        objects[0].Bytes = new byte[objects[0].Bytes.Length];
        Assert.Throws<InvalidDataException>(() => parsed.VerifyObjects(objects));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompleteAndProjectedArchivesBindTheSameObjectsBeforeOpeningAnyModule(bool complete)
    {
        var inventory = SunderUiInventory.Create(Entry, Files);
        var payload = Files.DistinctBy(file => Convert.ToHexStringLower(SHA256.HashData(file.Bytes.Span)))
            .ToDictionary(file => "ui/objects/" + Convert.ToHexStringLower(SHA256.HashData(file.Bytes.Span)),
                file => file.Bytes.ToArray(), StringComparer.Ordinal);
        payload.Add("ui/objects.json", Fixture("objects.json"));
        var index = payload.Select(item => new SunderPackageContentIndexEntry(
            item.Key, Convert.ToHexStringLower(SHA256.HashData(item.Value)), item.Value.Length)).ToArray();
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (complete) zip.CreateEntry("payload/runtime/linux-x64/main.mjs");
            foreach (var (path, content) in payload)
            {
                using var output = zip.CreateEntry(path).Open();
                output.Write(content);
            }
        }
        buffer.Position = 0;
        using var input = new ZipArchive(buffer, ZipArchiveMode.Read);
        var opened = new List<string>();
        var entries = SunderArchiveExtractor.CheckedEntries(input, SunderArchiveExtractionOptions.Default)
            .Where(item => item.Path.ToString().StartsWith("ui/", StringComparison.Ordinal))
            .Select(item => (Path: item.Path.ToString(), Size: item.Entry.Length, Open: (Func<Stream>)(() =>
            {
                opened.Add(item.Entry.FullName);
                return item.Entry.Open();
            }))).ToArray();
        var verified = await SunderUiInventory.ReadAsync(inventory.Sha256, index.Reverse(), entries);
        Assert.Equal(inventory.ToCanonicalUtf8(), verified.ToCanonicalUtf8());
        Assert.Equal("ui/objects.json", opened[0]);
        Assert.Equal(5, opened.Count);
        Assert.Equal(5, opened.Distinct().Count());
        if (complete) return;

        opened.Clear();
        await Assert.ThrowsAsync<InvalidDataException>(() => SunderUiInventory.ReadAsync(new string('f', 64), index, entries));
        await Assert.ThrowsAsync<InvalidDataException>(() => SunderUiInventory.ReadAsync(inventory.Sha256, index, entries[1..]));
        await Assert.ThrowsAsync<InvalidDataException>(() => SunderUiInventory.ReadAsync(inventory.Sha256, index, entries.Append(entries[0])));
        await Assert.ThrowsAsync<InvalidDataException>(() => SunderUiInventory.ReadAsync(inventory.Sha256, index.Append(index[0]), entries));
        Assert.Empty(opened);
        await Assert.ThrowsAsync<InvalidDataException>(() => SunderUiInventory.ReadAsync(inventory.Sha256, index[1..], entries[1..]));
        Assert.Equal(["ui/objects.json"], opened);
        var empty = Array.FindIndex(entries, e => e.Size == 0);
        entries[empty].Open = () => new MemoryStream([1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => SunderUiInventory.ReadAsync(inventory.Sha256, index, entries));
        using var cancellation = new CancellationTokenSource();
        entries[empty].Open = () =>
        {
            cancellation.Cancel();
            return new MemoryStream();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SunderUiInventory.ReadAsync(inventory.Sha256, index, entries, cancellation.Token));
    }

    [Fact]
    public void RejectsPortableAliasesConflictsAndAmbiguousEntries()
    {
        foreach (var path in Inputs.GetProperty("invalidExtraPaths").EnumerateArray())
            Assert.Throws<InvalidDataException>(() => SunderUiInventory.Create(Entry, [.. Files, (path.GetString()!, default)]));
        foreach (var entry in new[] { "ui/Z.JS", "ui/app.wasm", "ui/data/empty.dat", "missing.js" })
            Assert.Throws<InvalidDataException>(() => SunderUiInventory.Create(entry, Files));
        Assert.Throws<InvalidDataException>(() => SunderUiInventory.Create(Entry, [(Entry, default)]));
        Assert.Throws<InvalidDataException>(() => SunderUiInventory.Create(Entry, [.. Files, ("bad.js", new byte[] { 0xff })]));
        Assert.Throws<InvalidDataException>(() => SunderUiInventory.Create(Entry, [.. Files, ("bad.wasm", new byte[8])]));
    }

    [Theory]
    [InlineData("\"schemaVersion\":1", "\"schemaVersion\":1,\"schemaVersion\":1")]
    [InlineData("\"schemaVersion\":1", "\"schemaVersion\":1,\"extra\":null")]
    [InlineData("sunder.ui.v1", "sunder.ui.v2")]
    [InlineData("ui/Z.js", "ui/z.js")]
    [InlineData("\"size\":8", "\"size\":-1")]
    [InlineData("\"size\":8", "\"size\":8.0")]
    [InlineData("\"size\":8", "\"size\":33554433")]
    [InlineData("db216bc6", "DB216BC6")]
    [InlineData("application/octet-stream", "text/javascript")]
    [InlineData("package", "remote")]
    [InlineData("ui/data/empty.dat\",\"size\":0", "ui/data/empty.dat\",\"size\":1")]
    [InlineData("\"entry\":\"ui/entry.mjs\"", "\"entry\":\"ui/Entry.mjs\"")]
    [InlineData("\"entry\"", "\"\\u0065ntry\"")]
    [InlineData("\n", "\r\n")]
    public void RejectsNonCanonicalOrUnusableMetadata(string before, string after)
    {
        var original = Encoding.UTF8.GetString(Fixture("objects.json"));
        var changed = original.Replace(before, after, StringComparison.Ordinal);
        Assert.NotEqual(original, changed);
        Assert.Throws<InvalidDataException>(() => SunderUiInventory.Parse(Encoding.UTF8.GetBytes(changed)));
    }

    [Fact]
    public void ASharedObjectMustSatisfyEveryDeclaredUse()
    {
        ReadOnlyMemory<byte> invalid = new byte[] { 0xff };
        var hash = Convert.ToHexStringLower(SHA256.HashData(invalid.Span));
        var data = SunderUiInventory.Create(Entry, [Files[0], ("a.dat", invalid), ("b.dat", invalid)]);
        var json = Encoding.UTF8.GetString(data.ToCanonicalUtf8()).Replace(
            $"\"b.dat\",\"size\":1,\"sha256\":\"{hash}\",\"mediaType\":\"application/octet-stream\"",
            $"\"b.mjs\",\"size\":1,\"sha256\":\"{hash}\",\"mediaType\":\"text/javascript\"", StringComparison.Ordinal);
        var metadata = SunderUiInventory.Parse(Encoding.UTF8.GetBytes(json));
        Assert.Equal("b.mjs", metadata.Files[1].Path);
        Assert.Throws<InvalidDataException>(() => metadata.VerifyObjects([(hash, invalid), (metadata.Files[^1].Sha256, Files[0].Bytes)]));
    }

    [Fact]
    public void CountsDecodedLogicalBytesEvenWhenEveryNameReusesOneObject()
    {
        var many = Enumerable.Range(1, 511).Select(i => ($"file{i}", ReadOnlyMemory<byte>.Empty)).Prepend(Files[0]);
        Assert.Equal(512, SunderUiInventory.Create(Entry, many).Files.Count);
        Assert.Throws<InvalidDataException>(() => SunderUiInventory.Create(Entry, many.Append(("more", default))));
        var limit = new byte[32 * 1024 * 1024 + 1];
        var full = limit.AsMemory(0, limit.Length - 1);
        var allowed = SunderUiInventory.Create(Entry, [(Entry, full), ("other.js", full)]);
        Assert.Equal(allowed.Sha256, SunderUiInventory.Parse(allowed.ToCanonicalUtf8()).Sha256);
        Assert.Throws<InvalidDataException>(() => SunderUiInventory.Create(Entry, [(Entry, limit)]));
        Assert.Throws<InvalidDataException>(() => SunderUiInventory.Create(Entry,
            [(Entry, full), ("other.js", full), ("extra", limit.AsMemory(0, 1))]));
    }
}
