using System.Security.Cryptography;
using System.Threading.Channels;
using Sunder.App.Tests.TestSupport;
using Sunder.App.ViewModels;
using Sunder.Companions;
using Sunder.Runtime.Contracts;
using Xunit;

namespace Sunder.App.Tests;

public sealed partial class RemoteHostsViewModelTests
{
    private sealed class Assets : ICompanionAssetStore
    {
        internal readonly Dictionary<(RememberedHost, string), byte[]> Files = [];
        internal int Reads;
        internal int Saves;
        internal bool Offline;
        internal Task Commit = Task.CompletedTask;

        public Task<byte[]?> ReadAsync(RememberedHost host, string digest, int size, CancellationToken token)
        {
            ++Reads;
            if (Offline) throw new IOException();
            return Task.FromResult(Files.GetValueOrDefault((host, digest))?.ToArray());
        }

        public async Task SaveAsync(RememberedHost host, string digest, byte[] data, CancellationToken token)
        {
            ++Saves;
            if (Offline) throw new IOException();
            await Commit;
            Files[(host, digest)] = data.ToArray();
        }
    }

    [Fact]
    public async Task InventoryBatchesOnlyAfterTheLastViewAndPinsTheOriginalProjection()
    {
        var session = new Session(new Directory().First);
        var key = new RuntimeBrowserPresentationKey(Guid.NewGuid(), 7, "studio", "1.0.0", new('a', 64));
        var identity = new string('b', 64);
        var views = Enumerable.Range(0, 11).Select(i => new RuntimeBrowserView($"studio.v{i:D2}", "View")).ToArray();
        var files = Enumerable.Range(0, 183).Select(i => Entry with { Name = $"data-{i:D3}" }).Append(Entry).ToArray();
        var reads = new List<(int Page, bool Batch)>();
        RuntimeBrowserPage Read(RuntimeBrowserPageRequest request)
        {
            reads.Add((request.Page, request.BatchFiles));
            Assert.Equal(key, request.Key);
            Assert.Equal(reads.Count == 1 ? null : identity, request.ProjectionIdentity);
            var offset = request.Page * RuntimeBrowserPage.PageSize;
            return new(key, identity, request.Page, views.Length, files.Length,
                views.Skip(offset).Take(RuntimeBrowserPage.PageSize).ToArray(),
                files.Skip(offset).Take(request.BatchFiles ? RuntimeBrowserPage.FileBatchSize : RuntimeBrowserPage.PageSize).ToArray());
        }

        session.Metadata = Read;
        var inventory = await CompanionPresentation.InspectAsync(session, key, default);
        Assert.Equal(views, inventory.Views);
        Assert.Equal(files, inventory.Files);
        await CompanionPresentation.RevalidateAsync(session, inventory, default);
        Assert.Equal([(0, false), (1, false), (2, true), (12, true), (22, false), (0, false)], reads);

        // An accepted batch fixes the format. A subsequent error, short reply
        // or duplicate spanning two batches must fail this entire inspection.
        reads.Clear();
        session.Metadata = request => request.Page == 12 && request.BatchFiles
            ? throw new CompanionRequestException(CompanionMessage.Unsupported) : Read(request);
        await Assert.ThrowsAsync<CompanionRequestException>(() => CompanionPresentation.InspectAsync(session, key, default));
        reads.Clear();
        session.Metadata = request => Read(request.Page == 12 ? request with { BatchFiles = false } : request);
        await Assert.ThrowsAsync<InvalidDataException>(() => CompanionPresentation.InspectAsync(session, key, default));
        reads.Clear();
        session.Metadata = Read;
        files[96] = files[95];
        await Assert.ThrowsAsync<InvalidDataException>(() => CompanionPresentation.InspectAsync(session, key, default));
    }

    [Theory]
    [InlineData(CompanionMessage.Invalid)]
    [InlineData(CompanionMessage.Unsupported)]
    [InlineData(CompanionMessage.Stale)]
    public async Task InventoryRetriesOnlyAnUnsupportedFirstBatchAtTheSameOffset(byte code)
    {
        var key = new RuntimeBrowserPresentationKey(Guid.NewGuid(), 2, "studio", "1.0.0", new('a', 64));
        var identity = new string('b', 64);
        var files = Enumerable.Range(0, 25).Select(i => Entry with { Name = $"data-{i:D2}" }).Append(Entry).ToArray();
        var reads = new List<(int Page, bool Batch)>();
        var session = new Session(new Directory().First)
        {
            Metadata = request =>
            {
                reads.Add((request.Page, request.BatchFiles));
                Assert.Equal(request.Page == 0 ? null : identity, request.ProjectionIdentity);
                if (request.BatchFiles) throw new CompanionRequestException(code);
                return new(key, identity, request.Page, 1, files.Length, request.Page == 0 ? [Home] : [],
                    files.Skip(request.Page * RuntimeBrowserPage.PageSize).Take(RuntimeBrowserPage.PageSize).ToArray());
            },
        };
        if (code == CompanionMessage.Stale)
        {
            var error = await Assert.ThrowsAsync<CompanionRequestException>(() => CompanionPresentation.InspectAsync(session, key, default));
            Assert.Equal(code, error.Code);
            Assert.Equal([(0, false), (1, true)], reads);
            return;
        }
        Assert.Equal(files, (await CompanionPresentation.InspectAsync(session, key, default)).Files);
        Assert.Equal([(0, false), (1, true), (1, false), (2, false), (3, false)], reads);
    }

    [Fact]
    public async Task NewSessionReusesOnlyFilesInTheAuthenticatedInventoryAndRepairsOnlyDamagedBytes()
    {
        var assets = new Assets();
        var host = new Directory().First;
        var calls = new List<string>();
        var script = "application"u8.ToArray();
        var js = new RuntimeBrowserFile("view.js", script.Length, Convert.ToHexStringLower(SHA256.HashData(script)));
        async Task Open(RememberedHost enrollment, string package, char identity, bool deny = false)
        {
            var session = new Session(enrollment)
            {
                Metadata = request => request.ProjectionIdentity is not null && deny ? throw new UnauthorizedAccessException()
                    : new(request.Key, new(identity, 64), 0, 1, 2, [new(package + ".main", "Main")], [Entry, js]),
                Range = request =>
                {
                    calls.Add(request.FileSha256);
                    return request.FileSha256 == js.Sha256 ? new(request, script.Length, script) : Range(request);
                },
            };
            var key = new RuntimeBrowserPresentationKey(Guid.NewGuid(), 2, package, "1.0.0", new(identity, 64));
            var inventory = await CompanionPresentation.InspectAsync(session, key, default);
            var files = await new CompanionPresentation(assets).DownloadAsync(session, inventory, _ => { }, default);
            Assert.Equal(Index, files[Entry.Name]);
            Assert.Equal(script, files[js.Name]);
        }

        await Open(host, "one", 'a');
        Assert.Equal([Entry.Sha256, Entry.Sha256, js.Sha256], calls);
        calls.Clear();
        var reads = assets.Reads;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Open(host, "two", 'b', deny: true));
        Assert.Equal(reads, assets.Reads);
        await Open(host, "two", 'b');
        Assert.Empty(calls);
        assets.Files[(host, js.Sha256)][0] ^= 1;
        await Open(host, "one", 'a');
        Assert.Equal([js.Sha256], calls);
        Assert.Equal(script, assets.Files[(host, js.Sha256)]);
        calls.Clear();
        await Open(host with { Profile = host.Profile with { DeviceId = Guid.NewGuid() } }, "one", 'a');
        Assert.Equal(3, calls.Count);
        calls.Clear();
        assets.Offline = true;
        await Open(host, "one", 'a');
        Assert.Equal(3, calls.Count);
    }

    [Fact]
    public async Task ASlowAssetCommitAllowsOneMoreWindowAndDrainsBeforeCancellationReleasesTheCache()
    {
        var commit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var assets = new Assets { Commit = commit.Task };
        var cache = new CompanionPresentation(assets);
        var key = new RuntimeBrowserPresentationKey(Guid.NewGuid(), 1, "studio", "1.0.0", new('a', 64));
        var files = new[] { "a.js", "b.js", "index.html" }.Select((name, i) =>
            new RuntimeBrowserFile(name, 1, Convert.ToHexStringLower(SHA256.HashData([(byte)i])))).ToArray();
        var reads = new List<string>();
        var session = new Session(new Directory().First)
        {
            Metadata = request => new(request.Key, new('b', 64), 0, 1, files.Length, [Home], files),
            Range = request =>
            {
                var index = Array.FindIndex(files, file => file.Sha256 == request.FileSha256);
                reads.Add(files[index].Name);
                return new(request, 1, new byte[] { (byte)index });
            },
        };
        var inventory = await cache.DiscoverAsync(session, key, default);
        using var stop = new CancellationTokenSource();
        var transfer = cache.DownloadAsync(session, inventory, _ => { }, stop.Token);
        Task<IReadOnlyDictionary<string, byte[]>> retry;
        try
        {
            Assert.Equal(["a.js", "b.js"], reads);
            Assert.Equal(1, assets.Saves);
            stop.Cancel();
            retry = cache.DownloadAsync(session, inventory, _ => { }, default);
            Assert.False(transfer.IsCompleted);
            Assert.False(retry.IsCompleted);
            Assert.Equal(1, assets.Saves);
        }
        finally { commit.SetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transfer);
        Assert.Equal(3, (await retry.WaitAsync(TimeSpan.FromSeconds(5))).Count);
        Assert.Equal(["a.js", "b.js", "index.html"], reads);
        Assert.Equal(3, assets.Saves);
        Assert.Equal(3, assets.Files.Count);
    }

    [Fact]
    public Task MenuArtworkUsesOnlyTheDeclaredFileAndFallsBackToTheHostOnCorruption()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var assets = new Assets();
            var store = new Directory { Assets = assets };
            store.Saved.Add(store.First);
            var session = store.Next = MenuSession(store.First);
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
            var hash = Convert.ToHexStringLower(SHA256.HashData(png));
            var package = new RuntimeCompanionPackage("studio", "Studio", "1.0.0", new('a', 64),
                PackageReadinessState.Ready, true, true);
            var item = new RuntimeCompanionMenuItem(package, Home, false, hash, png.Length);
            var reads = new List<string>();
            session.Menu = request =>
            {
                if (request.IconSha256 is not { } digest)
                    return Task.FromResult(new RuntimeCompanionMenuPage(request, 1, [item], default));
                reads.Add(digest);
                return Task.FromResult(new RuntimeCompanionMenuPage(request, 0, [], png));
            };
            assets.Files[(store.First, hash)] = png.ToArray();
            var layout = new Layout();
            await using var model = new RemoteHostsViewModel(store, layout: layout);
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            Assert.Equal(1, assets.Reads);
            Assert.Empty(reads);
            assets.Files[(store.First, hash)][0] ^= 1;
            model.ReloadMenuCommand.Execute(null);
            Assert.Equal([hash], reads);
            Assert.Equal(0, layout.IconFailures);
            Assert.Equal(png, assets.Files[(store.First, hash)]);
            model.ReloadMenuCommand.Execute(null);
            Assert.Equal([hash], reads);
            item = item with { IconSha256 = new('b', 64) };
            model.ReloadMenuCommand.Execute(null);
            Assert.Equal([hash, item.IconSha256], reads);
            Assert.Null(Assert.Single(model.MenuViews).Icon);
            Assert.Equal(1, layout.IconFailures);
            Assert.Empty(model.MenuNotice);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task WarmMenuUsesTheMatchingPresentationBytesWithoutReadingOrRefetchingUnsupportedArtwork(bool raster)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var assets = new Assets();
            var store = new Directory { Assets = assets };
            store.Saved.Add(store.First);
            var session = store.Next = MenuSession(store.First);
            var image = raster
                ? Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=")
                : "<svg/>"u8.ToArray();
            var file = new RuntimeBrowserFile(raster ? "assets/home.png" : "assets/home.svg",
                image.Length, Convert.ToHexStringLower(SHA256.HashData(image)));
            var package = new RuntimeCompanionPackage("studio", "Studio", "1.0.0", new('a', 64),
                PackageReadinessState.Ready, true, true);
            var item = new RuntimeCompanionMenuItem(package, Home, false);
            var iconRequests = 0;
            session.Menu = request =>
            {
                if (request.IconSha256 is null)
                    return Task.FromResult(new RuntimeCompanionMenuPage(request, 1, [item], default));
                ++iconRequests;
                return Task.FromResult(new RuntimeCompanionMenuPage(request, 0, [], image));
            };
            session.Metadata = request => new(request.Key, new('c', 64), 0, 1, 2, [Home], [file, Entry]);
            session.Range = request => request.FileSha256 == file.Sha256 ? new(request, image.Length, image) : Range(request);
            var layout = new Layout();
            await using var model = new RemoteHostsViewModel(store, () => new Surface(), layout) { Compact = true };
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            await model.Preparation;
            Assert.Equal(image, assets.Files[(store.First, file.Sha256)]);
            var reads = assets.Reads;
            item = item with { IconSha256 = file.Sha256, IconBytes = file.Size };
            model.ReloadMenuCommand.Execute(null);
            await model.Preparation;
            Assert.Equal(reads, assets.Reads);
            Assert.Equal(0, iconRequests);
            Assert.Equal(raster ? 0 : 1, layout.IconFailures);
            Assert.Empty(model.MenuNotice);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SmallFilesShareOneRangeWindowAndDuplicateDigestsUseTheVerifiedCopy(bool compress)
    {
        var block = compress ? RuntimeBrowserChunk.CompressedBlockBytes : RuntimeBrowserChunk.MaxBytes;
        var data = new Dictionary<string, byte[]>();
        RuntimeBrowserFile File(string name, int size)
        {
            var bytes = new byte[size];
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            data.Add(hash, bytes);
            return new(name, size, hash);
        }
        var first = File("a.wasm", block + 1234);
        var second = File("b.wasm", 2048);
        var third = File("c.wasm", 4096);
        RuntimeBrowserFile[] files = [first, second, third, second with { Name = "d.wasm" }, File("index.html", 8192)];
        var key = new RuntimeBrowserPresentationKey(Guid.NewGuid(), 1, "studio", "1.0.0", new('a', 64));
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new List<(string, int)>();
        var session = new Session(new Directory().First)
        {
            DownloadWindow = 4,
            ZlibRanges = compress,
            Metadata = _ => new(key, new('b', 64), 0, 1, files.Length, [Home], files),
            ReadRange = async (request, token) =>
            {
                var bytes = data[request.FileSha256];
                requested.Add((request.FileSha256, request.Offset));
                Assert.Equal(compress, request.AcceptZlib);
                if (request.FileSha256 == first.Sha256 && request.Offset == 0)
                    await pending.Task.WaitAsync(token);
                return compress ? Compressed(request, bytes)
                    : new(request, bytes.Length, bytes.AsMemory(request.Offset, Math.Min(block, bytes.Length - request.Offset)));
            },
        };
        var inventory = await CompanionPresentation.InspectAsync(session, key, default);
        var assets = new Assets();
        var progress = new List<int>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var download = new CompanionPresentation(assets).DownloadAsync(session, inventory, progress.Add, stop.Token);
        try
        {
            Assert.Equal([(first.Sha256, 0), (first.Sha256, block), (second.Sha256, 0), (third.Sha256, 0)], requested);
        }
        finally { pending.SetResult(); }
        var result = await download;
        Assert.Equal(5, requested.Count);
        Assert.Equal((files[^1].Sha256, 0), requested[^1]);
        Assert.Equal(4, assets.Files.Count);
        Assert.Equal(100, progress[^1]);
        Assert.Equal(progress.Distinct().Order(), progress);
        foreach (var file in files) Assert.Equal(data[file.Sha256], result[file.Name]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedFileDrainsOtherRangesAndRetainsVerifiedSiblingsForTheNextDownload(bool compress)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var key = new RuntimeBrowserPresentationKey(Guid.NewGuid(), 1, "studio", "1.0.0", new('a', 64));
        var first = new byte[2048];
        var next = new byte[4096];
        var a = new RuntimeBrowserFile("a.wasm", first.Length, Convert.ToHexStringLower(SHA256.HashData(first)));
        var b = new RuntimeBrowserFile("b.wasm", next.Length, Convert.ToHexStringLower(SHA256.HashData(next)));
        var wrong = next.ToArray();
        wrong[0] = 1;
        var fail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = 0;
        var session = new Session(new Directory().First)
        {
            DownloadWindow = 4,
            ZlibRanges = compress,
            Metadata = _ => new(key, new('b', 64), 0, 1, 3, [Home], [a, b, Entry]),
            ReadRange = async (request, token) =>
            {
                if (request.FileSha256 == a.Sha256)
                    return compress ? Compressed(request, first) : new(request, first.Length, first);
                if (request.FileSha256 == b.Sha256)
                {
                    await fail.Task.WaitAsync(token);
                    return compress ? Compressed(request, wrong) : new(request, wrong.Length, wrong);
                }
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { Interlocked.Increment(ref drained); }
                throw new InvalidOperationException();
            },
        };
        var inventory = await CompanionPresentation.InspectAsync(session, key, timeout.Token);
        var assets = new Assets();
        var cache = new CompanionPresentation(assets);
        var attempt = cache.DownloadAsync(session, inventory, _ => { }, timeout.Token);
        fail.SetResult();
        await Assert.ThrowsAsync<InvalidDataException>(() => attempt);
        Assert.Equal(compress ? 1 : 2, drained);
        Assert.Empty(assets.Files);

        session.ReadRange = null;
        session.Range = request =>
        {
            Assert.NotEqual(a.Sha256, request.FileSha256);
            if (request.FileSha256 == b.Sha256)
                return compress ? Compressed(request, next) : new(request, next.Length, next);
            return compress ? Compressed(request, Index) : Range(request);
        };
        var result = await cache.DownloadAsync(session, inventory, _ => { }, timeout.Token);
        Assert.Equal(first, result[a.Name]);
        Assert.Equal(next, result[b.Name]);
        Assert.Equal(Index, result[Entry.Name]);
        Assert.Equal(3, assets.Files.Count);
        Assert.Equal(next, assets.Files[(session.Host, b.Sha256)]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectingAQueuedTransferDrainsOnlyTheCurrentWindowBeforeGivingItPriority(bool compress)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = stop.Token;
        var cache = new CompanionPresentation();
        var session = new Session(new Directory().First) { DownloadWindow = 2, ZlibRanges = compress };
        var block = compress ? RuntimeBrowserChunk.CompressedBlockBytes : RuntimeBrowserChunk.MaxBytes;
        var bytes = compress ? new byte[4 * block] : RandomNumberGenerator.GetBytes(4 * block);
        var large = new RuntimeBrowserFile("index.html", bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        session.Metadata = request => new(request.Key, new('a', 64), 0, 1, 1,
            [new(request.Key.PackageId + ".main", "Main")], [request.Key.PackageId == "one" ? large : Entry]);
        Task<CompanionPresentation.Inventory> Inspect(string id) => CompanionPresentation.InspectAsync(session,
            new(session.Snapshot.RuntimeInstanceId, 1, id, "1.0.0", new('a', 64)), token);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new List<(string, int)>();
        session.ReadRange = async (request, ct) =>
        {
            var id = request.Key.PackageId;
            requested.Add((id, request.Offset));
            Assert.Equal(compress, request.AcceptZlib);
            if (id != "one") return compress ? Compressed(request, Index) : Range(request);
            if (request.Offset == 0) await paused.Task.WaitAsync(ct);
            return compress ? Compressed(request, bytes) : new(request, bytes.Length, bytes.AsMemory(request.Offset, block));
        };
        var background = cache.DownloadAsync(session, await Inspect("one"), _ => { }, token, () => false);
        var selected = false;
        var foreground = cache.DownloadAsync(session, await Inspect("two"), _ => { }, token, () => selected);
        Assert.Equal(2, requested.Count);
        selected = true;
        paused.SetResult();
        Assert.Equal(Index, (await foreground)[Entry.Name]);
        Assert.Equal(bytes, (await background)[large.Name]);
        var expected = new List<(string, int)> { ("one", 0), ("one", block), ("two", 0) };
        if (!compress) expected.Add(("two", block));
        expected.AddRange([("one", 2 * block), ("one", 3 * block)]);
        Assert.Equal(expected, requested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SimilarModulesReuseOnlyBytesThatReproduceTheEntireAuthenticatedFile(bool compress)
    {
        var block = compress ? RuntimeBrowserChunk.CompressedBlockBytes : RuntimeBrowserChunk.MaxBytes;
        const int size = 50 * RuntimeBrowserChunk.MaxBytes + 1;
        const int header = CompanionMessage.MaxChunks * RuntimeBrowserChunk.MaxBytes;
        var assets = new Assets();
        var cache = new CompanionPresentation(assets);
        var store = new Directory();
        var offsets = new List<int>();
        async Task Fetch(RememberedHost host, string id, byte[] bytes, int expectedBytes)
        {
            offsets.Clear();
            var file = new RuntimeBrowserFile("_framework/" + id + ".wasm", size, Convert.ToHexStringLower(SHA256.HashData(bytes)));
            var session = new Session(host)
            {
                DownloadWindow = CompanionMessage.MaxChunks,
                ZlibRanges = compress,
                Metadata = request => new(request.Key, new('b', 64), 0, 1, 2, [new(id + ".main", "Main")], [file, Entry]),
                Range = request =>
                {
                    if (request.FileSha256 == Entry.Sha256) return compress ? Compressed(request, Index) : Range(request);
                    Assert.Equal(file.Sha256, request.FileSha256);
                    Assert.Equal(id, request.Key.PackageId);
                    offsets.Add(request.Offset);
                    if (request.AcceptZlib) return Compressed(request, bytes);
                    return new(request, size, bytes.AsMemory(request.Offset, Math.Min(RuntimeBrowserChunk.MaxBytes, size - request.Offset)));
                },
            };
            var key = new RuntimeBrowserPresentationKey(Guid.NewGuid(), 1, id, "1.0.0", new('a', 64));
            var inventory = await CompanionPresentation.InspectAsync(session, key, default);
            var output = await cache.DownloadAsync(session, inventory, _ => { }, default);
            Assert.Equal(bytes, output[file.Name]);
            Assert.Equal(bytes, assets.Files[(host, file.Sha256)]);
            Assert.Equal(Enumerable.Range(0, (expectedBytes + block - 1) / block).Select(i => i * block), offsets);
        }
        var module = compress ? new byte[size] : RandomNumberGenerator.GetBytes(size);
        await Fetch(store.First, "initial", module, size);
        module[header - 1] ^= 1;
        await Fetch(store.First, "similar", module, header);
        module[header] ^= 1;
        await Fetch(store.First, "different", module, size);
        module[0] ^= 1;
        await Fetch(new Directory().First, "other", module, size);
    }

    [Fact]
    public async Task ConcurrentRangesResumeAtTheFirstMissingByteAndDrainCancelledReadsBeforeReuse()
    {
        var session = new Session(new Directory().First) { DownloadWindow = int.MaxValue };
        var key = new RuntimeBrowserPresentationKey(Guid.NewGuid(), 2, "one", "1.0.0", new('a', 64));
        const int block = RuntimeBrowserChunk.MaxBytes;
        var bytes = RandomNumberGenerator.GetBytes((CompanionMessage.MaxChunks + 2) * block + 3);
        var file = new RuntimeBrowserFile("index.html", bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        session.Metadata = request => new(key, new('a', 64), 0, 1, 1, [new("one.main", "Main")], [file]);
        var inventory = await CompanionPresentation.InspectAsync(session, key, default);
        var cache = new CompanionPresentation();
        var requests = new List<int>();
        var stopped = 0;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RuntimeBrowserChunk Reply(RuntimeBrowserChunkRequest r) => new(r, bytes.Length,
            bytes.AsMemory(r.Offset, Math.Min(block, bytes.Length - r.Offset)));
        session.ReadRange = async (r, token) =>
        {
            requests.Add(r.Offset);
            if (r.Offset == 0) await first.Task.WaitAsync(token);
            else if (r.Offset == block) return Reply(r with { Offset = 0 });
            else if (r.Offset > 2 * block)
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { Interlocked.Increment(ref stopped); }
            }
            return Reply(r);
        };
        var download = cache.DownloadAsync(session, inventory, _ => { }, default);
        Assert.Equal(CompanionMessage.MaxChunks, requests.Count);
        first.SetResult();
        await Assert.ThrowsAsync<InvalidDataException>(() => download.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(CompanionMessage.MaxChunks - 2, stopped);
        requests.Clear();
        session.ReadRange = (r, _) =>
        {
            requests.Add(r.Offset);
            return Task.FromResult(Reply(r));
        };
        var files = await cache.DownloadAsync(session, inventory, _ => { }, default);
        Assert.Equal(block, requests[0]);
        Assert.Equal(bytes, files[file.Name]);
    }

    [Fact]
    public Task OlderHostReservesItsCallersForVisibleViews()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = WorkspaceSession(store);
            session.CanPrepare = false;
            var surfaces = new List<Surface>();
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                surfaces.Add(new());
                return surfaces[^1];
            });
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            await model.Preparation;
            Assert.Equal(5, surfaces.Count);
            Assert.All(surfaces, pane => Assert.True(pane.Revealed));
            await model.NavigateAsync("settings");
            for (var i = 0; i < 2; i++)
            {
                await model.SelectViewAsync(Assert.Single(model.PackageSettings));
                Assert.Equal(6 + i, surfaces.Count);
                Assert.Same(surfaces[^1].Content, model.PresentationContent);
                await model.CloseViewAsync();
                Assert.Equal(1, surfaces[^1].Disposals);
            }
            Assert.All(surfaces.Take(5), pane => Assert.Equal(0, pane.Disposals));
        });

    [Fact]
    public Task RestoringWorkspacePrefetchesWithoutStartingHiddenViewsDuringFirstReveal()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = WorkspaceSession(store);
            var inspected = new HashSet<string>();
            var metadata = session.Metadata!;
            session.Metadata = request =>
            {
                inspected.Add(request.Key.PackageId);
                return metadata(request);
            };
            var reveal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var surfaces = new List<Surface>();
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                surfaces.Add(new() { Reveal = surfaces.Count == 0 ? reveal : null });
                return surfaces[^1];
            });
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            Assert.Null(model.Middle.Content);
            Assert.NotNull(model.Left.Content);
            Assert.Equal(5, surfaces.Count);
            Assert.Contains("pkg.5", inspected);
            Assert.DoesNotContain("pkg.6", inspected);
            reveal.SetResult();
            await model.Preparation.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(surfaces[0].Content, model.Middle.Content);
            Assert.Equal(10, surfaces.Count);
            Assert.All(surfaces.Skip(5), surface => Assert.True(surface.Covered && !surface.Revealed));
        });

    [Fact]
    public Task StalledRevealEventuallyAllowsPreparationAndRechecksPrefetchedAccess()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = WorkspaceSession(store);
            var reveal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var surfaces = new List<Surface>();
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                surfaces.Add(new() { Reveal = surfaces.Count == 0 ? reveal : null });
                return surfaces[^1];
            });
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            Assert.Equal(5, surfaces.Count);
            var metadata = session.Metadata!;
            var denied = false;
            session.Metadata = request =>
            {
                if (request.Key.PackageId != "pkg.5") return metadata(request);
                denied = true;
                throw new UnauthorizedAccessException();
            };
            await model.Preparation.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(denied);
            Assert.Equal(9, surfaces.Count);
            Assert.DoesNotContain(surfaces, s => s.View?.ViewId == "pkg.5.main");
            Assert.Contains(surfaces, s => s.View == Settings && s.Covered);
            Assert.Null(model.Middle.Content);
            Assert.Empty(model.PreparationStatus);
        });

    [Fact]
    public Task LeavingDuringFirstRevealRetiresThePrefetchWithoutStartingAnotherSurface()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = WorkspaceSession(store);
            var reveal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var surfaces = new List<Surface>();
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                surfaces.Add(new() { Reveal = reveal });
                return surfaces[^1];
            }) { Compact = true };
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            var primary = Assert.Single(surfaces);
            await primary.Revealing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var preparing = model.Preparation;
            Assert.False(preparing.IsCompleted);
            await model.BackAsync();
            await preparing.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Single(surfaces);
            Assert.Equal(1, primary.Disposals);
            Assert.Null(model.PresentationContent);
            Assert.Empty(model.PreparationStatus);
            Assert.Empty(session.Updates);
        });

    [Fact]
    public Task CompactSelectionPromotesPrefetchedViewWhilePrimaryIsStillStarting()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = WorkspaceSession(store);
            var startup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var surfaces = new List<Surface>();
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                surfaces.Add(new() { Startup = surfaces.Count == 0 ? startup : null });
                return surfaces[^1];
            }) { Compact = true };
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            var primary = Assert.Single(surfaces);
            Assert.Equal("pkg.1.main", primary.View?.ViewId);
            var selection = model.SelectViewAsync(model.Pins[0]);
            await session.FirstUpdate.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var update = Assert.Single(session.Updates);
            session.Receipt.SetResult(new(update.MutationId, 2, session.Snapshot with
                { Revision = 2, Navigation = update.Navigation, LastMutationId = update.MutationId }));
            await selection.WaitAsync(TimeSpan.FromSeconds(5));
            var promoted = Assert.Single(surfaces, s => s.View?.ViewId == "pkg.0.main");
            Assert.Same(promoted.Content, model.PresentationContent);
            startup.SetResult();
            await model.Preparation.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(primary.Revealed);
            Assert.Same(promoted.Content, model.PresentationContent);
            Assert.Equal(10, surfaces.Count);
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task BackgroundDiscoveryFollowsTheTransferAndGivesASelectedFramePriority(bool selectDuringTransfer, bool close)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = WorkspaceSession(store);
            session.Snapshot = session.Snapshot with { Navigation = new() };
            var metadata = session.Metadata!;
            var discovered = new List<string>();
            var prefetched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var third = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Metadata = request =>
            {
                if (request.ProjectionIdentity is null)
                {
                    discovered.Add(request.Key.PackageId);
                    if (discovered.Count == 2) prefetched.TrySetResult();
                    if (discovered.Count == 3) third.TrySetResult();
                }
                return metadata(request);
            };
            var transfer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.ReadRange = async (request, token) =>
            {
                await transfer.Task.WaitAsync(token);
                return Range(request);
            };
            var startup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var surfaces = new List<Surface>();
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                surfaces.Add(new() { Startup = startup });
                if (surfaces.Count == 2) secondStarted.SetResult();
                return surfaces[^1];
            }) { Compact = true };
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            Assert.Equal(["pkg.0"], discovered);
            Assert.Empty(surfaces);
            var selection = selectDuringTransfer ? model.SelectViewAsync(model.Pins[0]) : Task.CompletedTask;
            transfer.SetResult();
            await prefetched.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (selectDuringTransfer)
            {
                Assert.Equal(["pkg.0", "pkg.1"], discovered);
                Assert.Equal("pkg.0.main", Assert.Single(surfaces).View?.ViewId);
                if (close)
                {
                    await model.CloseViewAsync();
                    await selection.WaitAsync(TimeSpan.FromSeconds(2));
                    Assert.Empty(session.Updates);
                }
            }
            if (!selectDuringTransfer || close)
            {
                // Closing the selection releases priority before the fallback
                // timeout. The parked startup still occupies one of two slots.
                await Task.WhenAll(secondStarted.Task, third.Task).WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Equal(["pkg.0", "pkg.1", "pkg.2"], discovered);
                Assert.Equal(2, surfaces.Count);
            }
            startup.SetResult();
            if (selectDuringTransfer && !close)
            {
                await session.FirstUpdate.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var update = Assert.Single(session.Updates);
                session.Receipt.SetResult(new(update.MutationId, 2, session.Snapshot with
                    { Revision = 2, Navigation = update.Navigation, LastMutationId = update.MutationId }));
                await selection.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Same(surfaces[0].Content, model.PresentationContent);
            }
            await model.Preparation.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(10, surfaces.Count);
            Assert.Equal(9, discovered.Count);
            if (close)
            {
                Assert.Null(model.PresentationContent);
                Assert.All(surfaces, surface => Assert.False(surface.Revealed));
            }
        });

    [Fact]
    public Task OneSlowBackgroundViewDoesNotDelayTheRemainingViewsOrSettings()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = WorkspaceSession(store);
            var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var last = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var all = new List<Surface>();
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                all.Add(new() { Startup = all.Count switch { 5 => slow, 6 => second, _ => null } });
                if (all.Count == 10) last.TrySetResult();
                return all[^1];
            });
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            Assert.Equal(7, all.Count);
            second.SetResult();
            await last.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(model.Preparation.IsCompleted);
            Assert.Equal(Settings, all[^1].View);
            Assert.All(all.Skip(5), surface => Assert.True(surface.Covered && !surface.Revealed));
            await model.NavigateAsync("settings");
            await model.SelectViewAsync(Assert.Single(model.PackageSettings)).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(all[^1].Content, model.PresentationContent);
            slow.SetResult();
            await model.Preparation.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(all[^1].Content, model.PresentationContent);
            Assert.Equal(10, all.Count);
            Assert.Empty(session.Updates);
        });

    [Fact]
    public Task SelectingTheNextPreparedViewSkipsBothBlockedBackgroundStartups()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = WorkspaceSession(store);
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var all = new List<Surface>();
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                all.Add(new() { Startup = all.Count is 7 or 8 ? pending : null });
                return all[^1];
            });
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            Assert.Equal(9, all.Count);
            Assert.Equal(Home, all[^1].View);
            await model.NavigateAsync("settings");
            await model.SelectViewAsync(Assert.Single(model.PackageSettings)).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(model.Preparation.IsCompleted);
            Assert.Equal(Settings, all[^1].View);
            Assert.Same(all[^1].Content, model.PresentationContent);
            pending.SetResult();
            await model.Preparation.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(10, all.Count);
            Assert.All(all.Skip(7).Take(2), view => Assert.True(view.Covered && !view.Revealed));
            Assert.Same(all[^1].Content, model.PresentationContent);
            Assert.Empty(session.Updates);
        });

    [Fact]
    public Task OverflowEvictsOnlyAnUnusedDocumentAndWaitsForItsServiceSlot()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = WorkspaceSession(store);
            const int limit = CompanionBrowserRules.MaxSurfaces;
            var items = Enumerable.Range(0, limit + 1).Select(i =>
            {
                var id = $"pkg.{i:D2}";
                return new RuntimeCompanionMenuItem(new(id, id, "1.0.0", new('a', 64),
                    PackageReadinessState.Ready, true, true), new(id + ".settings", "Settings", ShowInHotbar: false), false);
            }).ToArray();
            session.ReadPage = page => Task.FromResult(new RuntimeCompanionPackagePage(session.Snapshot.RuntimeInstanceId,
                1, 1, RuntimeBootstrapState.Ready, false, page, items.Length,
                items.Select(i => i.Package).Skip(page * 8).Take(8).ToArray()));
            session.Menu = request => Task.FromResult(new RuntimeCompanionMenuPage(request, items.Length,
                items.Skip(request.Page * 8).Take(8).ToArray(), default));
            session.Metadata = request => new(request.Key, new('c', 64), 0, 1, 1,
                [items.Single(i => i.Package.PackageId == request.Key.PackageId).View!], [Entry]);
            var opening = 0;
            var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var replaced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Service = async (frame, token) =>
            {
                if (frame.Kind == "open" && ++opening == limit + 1) replaced.TrySetResult();
                if (frame.Kind == "take") await Task.Delay(Timeout.Infinite, token);
                if (frame.Kind == "close")
                {
                    closing.TrySetResult();
                    await release.Task.WaitAsync(token);
                }
                return new(frame.SurfaceId, "ack", frame.Call, default);
            };
            var all = new List<Surface>();
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                var input = Channel.CreateUnbounded<string>();
                input.Writer.TryWrite("1:submit:{}");
                all.Add(new() { Input = input.Reader });
                return all[^1];
            });
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            await model.Preparation;
            Assert.Equal(limit, opening);
            await model.NavigateAsync("settings");
            await model.SelectViewAsync(model.PackageSettings[0]);
            await model.CloseViewAsync();
            await model.SelectViewAsync(model.PackageSettings[^1]);
            await closing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, all[0].Disposals);
            Assert.Equal(1, all[1].Disposals);
            Assert.Equal(limit, opening);
            release.SetResult();
            await replaced.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(limit, all.Count(p => p.Disposals == 0));
            Assert.Same(all[^1].Content, model.PresentationContent);
            Assert.Empty(session.Updates);
        });

    [Fact]
    public Task FirstSettingsSelectionJoinsPreparationAndLateStartupCannotTakeFocus()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = WorkspaceSession(store);
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var surfaces = new List<Surface>();
            var ranges = 0;
            session.Range = request => { ranges++; return Range(request); };
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                surfaces.Add(new() { Startup = surfaces.Count == 9 ? pending : null });
                return surfaces[^1];
            }) { Compact = true };
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            var settings = Assert.Single(model.PackageSettings);
            var editor = surfaces.Single(s => s.View == Settings);
            Assert.True(editor.Covered);
            Assert.False(model.Preparation.IsCompleted);
            await model.NavigateAsync("settings");
            var selection = model.SelectViewAsync(settings);
            Assert.False(selection.IsCompleted);
            await model.CloseViewAsync();
            await selection;
            pending.SetResult();
            await model.Preparation.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(model.ShowHome && model.OnSettings && editor.Covered && !editor.Revealed);
            Assert.Empty(session.Updates);
            for (var i = 0; i < 2; i++)
            {
                await model.SelectViewAsync(settings);
                Assert.Same(editor.Content, model.PresentationContent);
                Assert.False(editor.Covered);
                await model.CloseViewAsync();
                Assert.True(editor.Covered);
            }
            Assert.Equal(2, ranges);
            Assert.Equal(10, surfaces.Count);
            session.Metadata = _ => throw new UnauthorizedAccessException("private");
            await model.SelectViewAsync(settings);
            Assert.Null(model.PresentationContent);
            Assert.DoesNotContain("private", model.PresentationStatus);
            Assert.Equal(1, editor.Disposals);
            Assert.All(surfaces.Where(s => s != editor), s => Assert.Equal(0, s.Disposals));
            await model.BackAsync();
            Assert.All(surfaces, s => Assert.Equal(1, s.Disposals));
        });

    [Fact]
    public Task NewCatalogRetiresRunningAndPendingDocumentsBeforePreparingNewlyInstalledViews()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = WorkspaceSession(store);
            var changed = new TaskCompletionSource<RuntimeCompanionPackagePage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.WaitPage = (page, token) =>
            {
                if (page.SessionGeneration == 1) return changed.Task.WaitAsync(token);
                applied.TrySetResult();
                return new TaskCompletionSource<RuntimeCompanionPackagePage>().Task.WaitAsync(token);
            };
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var all = new List<Surface>();
            var chunks = 0;
            session.Range = request => { chunks++; return Range(request); };
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                all.Add(new() { Startup = all.Count is 5 or 6 ? pending : null });
                return all[^1];
            });
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            var previous = all.ToArray();
            var generation = model.Preparation;
            Assert.Equal(7, previous.Length);
            Assert.False(generation.IsCompleted);
            var package = new RuntimeCompanionPackage("new", "New", "2.0.0", new('e', 64),
                PackageReadinessState.Ready, true, true);
            RuntimeBrowserView[] views = [new("new.main", "New"), new("new.settings", "Settings", ShowInHotbar: false)];
            session.Menu = request => Task.FromResult(new RuntimeCompanionMenuPage(request, 2,
                views.Select(view => new RuntimeCompanionMenuItem(package, view, false)).ToArray(), default));
            session.Metadata = request => new(request.Key, new('e', 64), 0, 2, 1, views, [Entry]);
            changed.SetResult(new(session.Snapshot.RuntimeInstanceId, 2, 2, RuntimeBootstrapState.Ready, false, 0, 1, [package]));
            await applied.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.All(previous, p => Assert.Equal(1, p.Disposals));
            pending.SetResult();
            await Task.WhenAll(generation, model.Preparation).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.All(previous.Skip(5), p => Assert.False(p.Revealed));
            Assert.Equal(views, all.Skip(previous.Length).Select(p => p.View));
            Assert.All(all.Skip(previous.Length), p => Assert.True(p.Covered && !p.Revealed));
            Assert.Null(model.Middle.Content);
            Assert.Equal(2, chunks);
            await model.NavigateAsync("settings");
            await model.SelectViewAsync(Assert.Single(model.PackageSettings));
            Assert.Same(all[^1].Content, model.PresentationContent);
            Assert.Empty(session.Updates);
        });
}
