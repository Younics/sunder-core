using System.IO.Compression;
using Sunder.Core.TestSupport;
using Sunder.Package.Format;
using Xunit;

namespace Sunder.Package.Format.Tests;

public sealed class SunderArchiveTests
{
    [Theory]
    [InlineData("../outside")]
    [InlineData("a/../outside")]
    [InlineData("/absolute")]
    [InlineData("//server/share")]
    [InlineData("C:/windows/path")]
    [InlineData("C:\\windows\\path")]
    [InlineData("\\\\server\\share")]
    [InlineData("a//b")]
    [InlineData("a/./b")]
    [InlineData("a/")]
    [InlineData("a\\b")]
    [InlineData("a\0b")]
    [InlineData("a\u001fb")]
    [InlineData("a/b.")]
    [InlineData("a/b ")]
    [InlineData("a/file:stream")]
    [InlineData("payload/CON.txt")]
    [InlineData("payload/naïve.txt")]
    public void ArchiveRelativePath_RejectsNonPortablePaths(string value)
        => Assert.False(ArchiveRelativePath.TryParse(value, 240, 32, out _, out _));

    [Fact]
    public void ArchiveRelativePath_GeneratedMalformedPathsNeverParse()
    {
        var random = new Random(7419);
        var unsafeFragments = new[] { "..", ".", "CON", "name.", "name ", "a\\b", "a:b", "naïve" };
        for (var index = 0; index < 250; index++)
        {
            var prefix = new string(Enumerable.Range(0, random.Next(1, 12)).Select(_ => (char)random.Next('a', 'z' + 1)).ToArray());
            var fragment = unsafeFragments[random.Next(unsafeFragments.Length)];
            var value = $"{prefix}/{fragment}/file-{index}";

            Assert.False(
                ArchiveRelativePath.TryParse(value, 240, 32, out _, out _),
                $"Generated unsafe path was accepted: {value}");
        }
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("/absolute")]
    [InlineData("C:/windows/path")]
    [InlineData("C:\\windows\\path")]
    public async Task ExtractAtomicAsync_RejectsTraversalAndCrossPlatformAbsoluteEntries(string entryPath)
    {
        var root = CreateTempDirectory();
        var archivePath = CreateArchive(root, (entryPath, "content", 0));
        var destination = Path.Combine(root, "extracted");

        await Assert.ThrowsAsync<InvalidDataException>(() => SunderArchive.ExtractAtomicAsync(archivePath, destination));

        Assert.False(Directory.Exists(destination));
    }

    [Theory]
    [InlineData("a.txt", "a.txt")]
    [InlineData("A.txt", "a.txt")]
    [InlineData("a", "a/b.txt")]
    [InlineData("a/b.txt", "a")]
    public async Task ExtractAtomicAsync_RejectsDuplicateCaseAndDirectoryFileCollisions(string first, string second)
    {
        var root = CreateTempDirectory();
        var archivePath = CreateArchive(root, (first, "first", 0), (second, "second", 0));
        var destination = Path.Combine(root, "extracted");

        await Assert.ThrowsAsync<InvalidDataException>(() => SunderArchive.ExtractAtomicAsync(archivePath, destination));

        Assert.False(Directory.Exists(destination));
    }

    [Theory]
    [InlineData("payload/A.dll", "payload/a.dll")]
    [InlineData("payload/A/one.dll", "payload/a/two.dll")]
    [InlineData("payload/a", "payload/a/file.dll")]
    [InlineData("payload/a/file.dll", "payload/a")]
    public void DeterministicWriter_RejectsPortablePathCollisions(string first, string second)
    {
        var paths = new[]
        {
            ArchiveRelativePath.Parse(first),
            ArchiveRelativePath.Parse(second),
        };

        Assert.Throws<InvalidDataException>(() => SunderArchiveDeterministicWriter.ValidatePortablePaths(paths));
    }

    [Fact]
    public async Task ExtractAtomicAsync_GeneratedCaseCollisionsNeverPublishDestination()
    {
        var root = CreateTempDirectory();
        for (var index = 0; index < 40; index++)
        {
            var stem = $"payload/group-{index}/item";
            var first = index % 2 == 0 ? stem + ".json" : stem.ToUpperInvariant() + ".json";
            var second = index % 2 == 0 ? stem.ToUpperInvariant() + ".json" : stem + ".json";
            var archivePath = CreateArchive(root, (first, "first", 0), (second, "second", 0));
            var destination = Path.Combine(root, "collision-" + index);

            await Assert.ThrowsAsync<InvalidDataException>(() => SunderArchive.ExtractAtomicAsync(archivePath, destination));
            Assert.False(Directory.Exists(destination));
        }
    }

    [Fact]
    public async Task ExtractAtomicAsync_RejectsUnixSymlinkAttributes()
    {
        var root = CreateTempDirectory();
        var archivePath = CreateArchive(root, ("payload/link", "target", (0xa000 | 0x1ff) << 16));

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => SunderArchive.ExtractAtomicAsync(archivePath, Path.Combine(root, "extracted")));

        Assert.Contains("link", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExtractAtomicAsync_RejectsWindowsReparseAttributes()
    {
        var root = CreateTempDirectory();
        var archivePath = CreateArchive(root, ("payload/link", "target", (int)FileAttributes.ReparsePoint));

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => SunderArchive.ExtractAtomicAsync(archivePath, Path.Combine(root, "extracted")));

        Assert.Contains("link", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExtractAtomicAsync_RejectsCompressionBombRatio()
    {
        var root = CreateTempDirectory();
        var archivePath = CreateArchive(root, ("payload/zeros.bin", new string('0', 100_000), 0));
        var options = SunderArchiveExtractionOptions.Default with { MaxCompressionRatio = 2 };

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => SunderArchive.ExtractAtomicAsync(archivePath, Path.Combine(root, "extracted"), options));

        Assert.Contains("compression-ratio", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExtractAtomicAsync_EnforcesEntryCountAndCleansPartialOutput()
    {
        var root = CreateTempDirectory();
        var archivePath = CreateArchive(root, ("one", "1", 0), ("two", "2", 0));
        var destination = Path.Combine(root, "extracted");
        var options = SunderArchiveExtractionOptions.Default with { MaxEntries = 1 };

        await Assert.ThrowsAsync<InvalidDataException>(() => SunderArchive.ExtractAtomicAsync(archivePath, destination, options));

        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task ExtractAtomicAsync_EnforcesPerEntryAndTotalByteLimits()
    {
        var root = CreateTempDirectory();
        var perEntryArchive = CreateArchive(root, ("large", "123456", 0));
        var totalArchive = CreateArchive(root, ("one", "1234", 0), ("two", "5678", 0));

        await Assert.ThrowsAsync<InvalidDataException>(() => SunderArchive.ExtractAtomicAsync(
            perEntryArchive,
            Path.Combine(root, "per-entry"),
            SunderArchiveExtractionOptions.Default with { MaxEntryUncompressedBytes = 5 }));
        await Assert.ThrowsAsync<InvalidDataException>(() => SunderArchive.ExtractAtomicAsync(
            totalArchive,
            Path.Combine(root, "total"),
            SunderArchiveExtractionOptions.Default with { MaxTotalUncompressedBytes = 7 }));
    }

    [Fact]
    public async Task ExtractAtomicAsync_EnforcesPathLengthAndDepthLimits()
    {
        var root = CreateTempDirectory();
        var longPathArchive = CreateArchive(root, ("payload/long-name.txt", "x", 0));
        var deepPathArchive = CreateArchive(root, ("a/b/c/file", "x", 0));

        await Assert.ThrowsAsync<InvalidDataException>(() => SunderArchive.ExtractAtomicAsync(
            longPathArchive,
            Path.Combine(root, "long"),
            SunderArchiveExtractionOptions.Default with { MaxPathLength = 10 }));
        await Assert.ThrowsAsync<InvalidDataException>(() => SunderArchive.ExtractAtomicAsync(
            deepPathArchive,
            Path.Combine(root, "deep"),
            SunderArchiveExtractionOptions.Default with { MaxPathDepth = 3 }));
    }

    [Fact]
    public async Task ExtractAtomicAsync_KeepsPartialWritesAndEmptyEntriesIndependent()
    {
        using var root = TemporaryDirectoryScope.Create("sunder-archive-mixed");
        var archivePath = root.GetPath("mixed.zip");
        var destination = root.GetPath("extracted");
        var data = new byte[256 * 1024 + 17];
        new Random(42).NextBytes(data);
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            using (var stream = archive.CreateEntry("large.bin").Open())
                stream.Write(data);
            archive.CreateEntry("empty.bin");
            using (var stream = archive.CreateEntry("small.bin").Open())
                stream.Write(data.AsSpan(0, 7));
        }

        await SunderArchive.ExtractAtomicAsync(archivePath, destination);

        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(destination, "large.bin")));
        Assert.Empty(await File.ReadAllBytesAsync(Path.Combine(destination, "empty.bin")));
        Assert.Equal(data[..7], await File.ReadAllBytesAsync(Path.Combine(destination, "small.bin")));
    }

    [Fact]
    public async Task PublishAsync_MovesTheCompleteDirectoryAfterAReaderReleasesAnEntry()
    {
        using var root = TemporaryDirectoryScope.Create("sunder-archive-reader");
        var staging = Directory.CreateDirectory(root.GetPath("staging")).FullName;
        var destination = root.GetPath("published");
        var file = Path.Combine(staging, "file");
        await File.WriteAllTextAsync(file, "content");

        Task publish;
        using (File.OpenRead(file))
        {
            if (OperatingSystem.IsWindows())
            {
                using var stop = new CancellationTokenSource();
                var blocked = SunderArchiveExtractor.PublishAsync(staging, destination, stop.Token);
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);
                Assert.False(Directory.Exists(destination));
            }

            publish = SunderArchiveExtractor.PublishAsync(staging, destination, default);
            if (OperatingSystem.IsWindows())
            {
                Assert.False(publish.IsCompleted);
                Assert.False(Directory.Exists(destination));
            }
        }

        await publish;
        Assert.False(Directory.Exists(staging));
        Assert.Equal("content", await File.ReadAllTextAsync(Path.Combine(destination, "file")));
    }

    [Fact]
    public async Task ExtractAtomicAsync_ObservesCancellationAndDoesNotPublishDestination()
    {
        var root = CreateTempDirectory();
        var archivePath = CreateArchive(root, ("payload/file", "content", 0));
        var destination = Path.Combine(root, "extracted");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SunderArchive.ExtractAtomicAsync(
            archivePath,
            destination,
            SunderArchiveExtractionOptions.Default with { CancellationToken = cancellation.Token }));

        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task PackageInspector_RejectsOversizedMetadata()
    {
        var root = CreateTempDirectory();
        var archivePath = CreateArchive(
            root,
            (SunderPackageFormat.ManifestPath, new string(' ', 200), 0),
            (SunderPackageFormat.ContentIndexPath, "{\"schemaVersion\":1,\"files\":[]}", 0));

        var result = await SunderPackageArchiveInspector.ExtractAndValidateAsync(
            archivePath,
            Path.Combine(root, "extracted"),
            SunderArchiveExtractionOptions.Default with { MaxMetadataJsonBytes = 100 });

        Assert.False(result.Success);
        Assert.Contains(result.Errors, error => error.Contains("100-byte limit", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WriteDeterministicAsync_ProducesByteIdenticalSortedArchives()
    {
        var root = CreateTempDirectory();
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(Path.Combine(source, "payload"));
        await File.WriteAllTextAsync(Path.Combine(source, "z.txt"), "last");
        await File.WriteAllTextAsync(Path.Combine(source, "payload", "a.txt"), "first");
        var first = Path.Combine(root, "first.zip");
        var second = Path.Combine(root, "second.zip");

        await SunderArchive.WriteDeterministicAsync(source, first);
        File.SetLastWriteTimeUtc(Path.Combine(source, "z.txt"), DateTime.UtcNow.AddDays(1));
        await SunderArchive.WriteDeterministicAsync(source, second);

        Assert.Equal(await File.ReadAllBytesAsync(first), await File.ReadAllBytesAsync(second));
        using var archive = ZipFile.OpenRead(first);
        Assert.Equal(["payload/a.txt", "z.txt"], archive.Entries.Select(entry => entry.FullName).ToArray());
        Assert.All(archive.Entries, entry => Assert.Equal(1980, entry.LastWriteTime.Year));
    }

    [Fact]
    public async Task WriteDeterministicAsync_SourceGrowthIsBlockedOrFailsWithoutPublishingArchive()
    {
        var root = CreateTempDirectory();
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);
        var sourcePath = Path.Combine(source, "payload.bin");
        await using (var sourceStream = File.Create(sourcePath))
        {
            var buffer = new byte[1024 * 1024];
            for (var index = 0; index < 64; index++)
            {
                Random.Shared.NextBytes(buffer);
                await sourceStream.WriteAsync(buffer);
            }
        }

        var archivePath = Path.Combine(root, "result.zip");
        var write = SunderArchive.WriteDeterministicAsync(source, archivePath);
        while (!write.IsCompleted
               && !Directory.EnumerateFiles(root, ".result.zip.write-*").Any())
        {
            await Task.Delay(1);
        }

        Assert.False(write.IsCompleted, "Archive writing completed before the mutation race could be exercised.");
        try
        {
            await using var append = new FileStream(sourcePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            await append.WriteAsync(new byte[] { 0x42 });
        }
        catch (IOException)
        {
            await write;
            Assert.True(File.Exists(archivePath));
            return;
        }

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => write);
        Assert.Contains("changed after it was inspected", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(archivePath));
    }

    private static string CreateArchive(string root, params (string Path, string Content, int ExternalAttributes)[] entries)
    {
        var archivePath = Path.Combine(root, $"archive-{Guid.NewGuid():N}.zip");
        using var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create);
        foreach (var item in entries)
        {
            var entry = archive.CreateEntry(item.Path, CompressionLevel.Optimal);
            entry.ExternalAttributes = item.ExternalAttributes;
            using var writer = new StreamWriter(entry.Open());
            writer.Write(item.Content);
        }

        return archivePath;
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "sunder-archive-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
