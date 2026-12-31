using System.Security.Cryptography;
using Sunder.App.Tests.TestSupport;
using Sunder.App.ViewModels;
using Sunder.Companions;
using Sunder.Runtime.Contracts;
using Xunit;

namespace Sunder.App.Tests;

public sealed partial class RemoteHostsViewModelTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SwitchingHostsRechecksTheExactInstallationAndReusesOnlyThatEnrollmentsFiles(bool compact)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var assets = new Assets();
            var store = new Directory { Assets = assets };
            var office = store.First;
            var other = new Directory().First; // Same display name.
            store.Saved.AddRange([office, other]);
            var surfaces = new List<Surface>();
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                surfaces.Add(new());
                return surfaces[^1];
            }) { Compact = compact };
            await model.RefreshAsync();
            var runtime = Guid.NewGuid();
            var previous = (Session?)null;

            async Task Visit(RememberedHost host, string version, char source, char projection, int generation,
                int expectedPages, int expectedRanges, bool denied = false)
            {
                var package = new RuntimeCompanionPackage("studio", "Studio", version, new(source, 64),
                    PackageReadinessState.Ready, true, true);
                var session = store.Next = new Session(host);
                session.Snapshot = session.Snapshot with { RuntimeInstanceId = runtime, Navigation = new() };
                session.ReadPage = page => Task.FromResult(new RuntimeCompanionPackagePage(runtime, generation, 1,
                    RuntimeBootstrapState.Ready, false, page, 1, [package]));
                session.Menu = request => Task.FromResult(new RuntimeCompanionMenuPage(request, 1,
                    [new(package, Settings, false)], default));
                var key = new RuntimeBrowserPresentationKey(runtime, generation, "studio", version, new(source, 64));
                var bytes = new[] { (byte)projection };
                var files = Enumerable.Range(0, 8).Select(i => Entry with { Name = $"file-{i}" })
                    .Append(new("index.html", bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)))).ToArray();
                var pages = 0;
                var ranges = 0;
                var checks = 0;
                var requests = new List<RuntimeBrowserPageRequest>();
                session.Metadata = request =>
                {
                    requests.Add(request);
                    if (request.Page > 0) ++pages;
                    else if (request.ProjectionIdentity is not null)
                    {
                        ++checks;
                        if (denied) throw new UnauthorizedAccessException();
                    }
                    return new(key, new(projection, 64), request.Page, 1, files.Length,
                        request.Page == 0 ? [Settings] : [], files.Skip(request.Page * 8).Take(8).ToArray());
                };
                session.Range = request =>
                {
                    Assert.Equal(key, request.Key);
                    ++ranges;
                    return request.FileSha256 == Entry.Sha256 ? Range(request) : new(request, bytes.Length, bytes);
                };
                var before = surfaces.Count;
                if (previous is null) await model.ConnectAsync(model.Profiles.Single(p => p.Host == host));
                else
                {
                    await model.ShowDevicesAsync();
                    Assert.Equal(compact, model.DrawerOpen);
                    var picker = model.Picker!;
                    await picker.SelectCommand.ExecuteAsync(picker.Rows.Single(d => d.Host == host));
                }

                await model.Preparation.WaitAsync(TimeSpan.FromSeconds(5));
                if (previous is not null) Assert.True(previous.Disposed);
                previous = session;
                Assert.Equal(host, model.Selected?.Host);
                Assert.Equal(version, Assert.Single(model.PackageSettings).Item.Package.Version);
                Assert.Equal(new RuntimeBrowserPageRequest(key, null, 0), requests[0]);
                Assert.All(requests.Skip(1), request =>
                {
                    Assert.Equal(key, request.Key);
                    Assert.Equal(new string(projection, 64), request.ProjectionIdentity);
                });
                Assert.Equal(expectedPages, pages);
                Assert.Equal(expectedRanges, ranges);
                Assert.True(checks > 0);
                Assert.All(surfaces.Take(before), surface => Assert.Equal(1, surface.Disposals));
                Assert.Equal(before, surfaces.Count);
                var preparationChecks = checks;
                await model.NavigateAsync("settings");
                await model.SelectViewAsync(Assert.Single(model.PackageSettings));
                Assert.True(checks > preparationChecks);
                Assert.Equal(expectedRanges, ranges);
                Assert.Equal(before + (denied ? 0 : 1), surfaces.Count);
                if (!denied) Assert.Equal(bytes, surfaces[^1].Files![Entry.Name]);
                await model.CloseViewAsync();
                model.ShowViews();
                Assert.Empty(session.Updates);
            }

            await Visit(office, "1.0.0", 'a', 'b', 1, 1, 3);
            await Visit(other, "2.0.0", 'c', 'd', 1, 1, 3);
            Assert.Equal(4, assets.Files.Count);
            var reads = assets.Reads;
            await Visit(office, "1.0.0", 'a', 'b', 1, 0, 0);
            Assert.Equal(reads, assets.Reads);
            // Reinstall at the same version and then change the generation.
            await Visit(other, "2.0.0", 'e', 'f', 2, 1, 1);
            await Visit(office, "1.0.0", 'a', 'b', 2, 1, 0);
            await Visit(other, "2.0.0", 'e', 'f', 2, 0, 0, denied: true);
            await Visit(office, "1.0.0", 'a', 'c', 2, 1, 1);
            await Visit(other, "1.0.0", 'a', 'c', 2, 1, 1);
            Assert.NotSame(surfaces[^2].Files![Entry.Name], surfaces[^1].Files![Entry.Name]);
            await Visit(office, "1.0.0", 'a', 'c', 2, 0, 0);
        });

    [Fact]
    public async Task AChangedFirstPageCannotBorrowACompletedInventoryOrPoisonItsReplacement()
    {
        var cache = new CompanionPresentation();
        var host = new Directory().First;
        var key = new RuntimeBrowserPresentationKey(Guid.NewGuid(), 1, "studio", "1.0.0", new('a', 64));
        var files = Enumerable.Range(0, 8).Select(i => Entry with { Name = $"file-{i}" }).Append(Entry).ToArray();
        var reads = new List<int>();
        var home = Home;
        var session = new Session(host)
        {
            Metadata = request =>
            {
                reads.Add(request.Page);
                return new(request.Key, new('b', 64), request.Page, 1, files.Length,
                    request.Page == 0 ? [home] : [], files.Skip(request.Page * 8).Take(8).ToArray());
            },
        };
        var initial = await cache.DiscoverAsync(session, key, default);
        home = Home with { DisplayName = "Changed" };
        await Assert.ThrowsAsync<InvalidDataException>(() => cache.DiscoverAsync(session, key, default));
        Assert.Equal([0, 1, 0], reads);
        home = Home;
        var replacement = await cache.DiscoverAsync(session, key, default);
        Assert.NotSame(initial, replacement);
        Assert.Same(replacement, await cache.DiscoverAsync(session, key, default));
        await cache.DiscoverAsync(session, key with { RuntimeInstanceId = Guid.NewGuid() }, default);
        Assert.Equal([0, 1, 0, 0, 1, 0, 0, 1], reads);
    }

    [Fact]
    public async Task InterruptedRangesNeverResumeAcrossRuntimeOrInstallationChanges()
    {
        var session = new Session(new Directory().First) { Metadata = Page };
        var key = new RuntimeBrowserPresentationKey(Guid.NewGuid(), 1, "studio", "1.0.0", new('a', 64));
        var offsets = new List<int>();
        session.Range = request =>
        {
            offsets.Add(request.Offset);
            return Range(request);
        };
        foreach (var changed in new[]
        {
            key with { RuntimeInstanceId = Guid.NewGuid() }, key with { SessionGeneration = 2 },
            key with { Version = "1.0.1" }, key with { SourceContentIdentity = new('b', 64) },
        })
        {
            var cache = new CompanionPresentation();
            using var stop = new CancellationTokenSource();
            var initial = await cache.DiscoverAsync(session, key, default);
            offsets.Clear();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                cache.DownloadAsync(session, initial, _ => stop.Cancel(), stop.Token));
            Assert.Null(cache.CompletedFile(session.Host, Entry.Sha256, Entry.Size));
            var replacement = await cache.DiscoverAsync(session, changed, default);
            await cache.DownloadAsync(session, replacement, _ => { }, default);
            Assert.Equal([0, 0, RuntimeBrowserChunk.MaxBytes], offsets);
        }
    }

    [Fact]
    public async Task MenuCanOnlyReuseCompleteFilesFromItsEnrollmentAndDetectsCorruptMemory()
    {
        var host = new Directory().First;
        var session = new Session(host) { Metadata = Page, Range = Range };
        var cache = new CompanionPresentation();
        var key = new RuntimeBrowserPresentationKey(Guid.NewGuid(), 1, "studio", "1.0.0", new('a', 64));
        var inventory = await cache.DiscoverAsync(session, key, default);
        var files = await cache.DownloadAsync(session, inventory, _ => { }, default);
        var cached = cache.CompletedFile(host, Entry.Sha256, Entry.Size);
        Assert.Same(files[Entry.Name], cached);
        Assert.Null(cache.CompletedFile(host, Entry.Sha256, Entry.Size - 1));
        Assert.Null(cache.CompletedFile(host, new('b', 64), Entry.Size));
        var other = host with { Profile = host.Profile with { DeviceId = Guid.NewGuid() } };
        Assert.Null(cache.CompletedFile(other, Entry.Sha256, Entry.Size));

        cached![0] ^= 1;
        Assert.False(CompanionPackageIcon.TryDecodeCached(cached, Entry.Sha256, out var image));
        Assert.Null(image);
        await cache.DownloadAsync(session, inventory, _ => { }, default);
        Assert.Equal(Index, cache.CompletedFile(host, Entry.Sha256, Entry.Size));
        cache.Forget(host.Profile.DeviceId);
        Assert.Null(cache.CompletedFile(host, Entry.Sha256, Entry.Size));
    }

    [Fact]
    public async Task ReconnectingRetriesFailedStorageAndForgettingOneEnrollmentKeepsItsNeighborWarm()
    {
        var assets = new Assets { Offline = true };
        var cache = new CompanionPresentation(assets);
        var host = new Directory().First;
        var other = host with { Profile = host.Profile with { DeviceId = Guid.NewGuid() } };
        var key = new RuntimeBrowserPresentationKey(Guid.NewGuid(), 1, "studio", "1.0.0", new('a', 64));
        var transfers = new List<RememberedHost>();
        async Task<CompanionPresentation.Inventory> Visit(RememberedHost enrollment)
        {
            var session = new Session(enrollment) { Metadata = Page };
            session.Range = request =>
            {
                if (request.Offset == 0) transfers.Add(enrollment);
                return Range(request);
            };
            var inventory = await cache.DiscoverAsync(session, key, default);
            await cache.DownloadAsync(session, inventory, _ => { }, default);
            await cache.DownloadAsync(session, inventory, _ => { }, default);
            return inventory;
        }
        var first = await Visit(host);
        Assert.Empty(assets.Files);
        Assert.Equal(1, assets.Saves);
        assets.Offline = false;
        var second = await Visit(other);
        Assert.Same(first, await Visit(host));
        Assert.Equal(2, assets.Files.Count);
        Assert.Equal(3, assets.Saves);
        Assert.Equal([host, other], transfers);
        cache.Forget(other.Profile.DeviceId);
        assets.Files.Remove((other, Entry.Sha256));
        var reads = assets.Reads;
        Assert.Same(first, await Visit(host));
        Assert.Equal(reads, assets.Reads);
        Assert.NotSame(second, await Visit(other));
        Assert.Equal([host, other, other], transfers);
    }

    [Fact]
    public async Task RecentInventoryLimitRetainsTheLastUsedInstallation()
    {
        var cache = new CompanionPresentation();
        var session = new Session(new Directory().First)
        {
            Metadata = request => new(request.Key, new('b', 64), 0, 1, 1,
                [new(request.Key.PackageId + ".home", "Home")], [Entry]),
        };
        Task<CompanionPresentation.Inventory> Visit(int index) => cache.DiscoverAsync(session,
            new(session.Snapshot.RuntimeInstanceId, 1, $"studio.{index}", "1.0.0", new('a', 64)), default);
        var first = await Visit(0);
        var second = await Visit(1);
        for (var i = 2; i < 64; i++) await Visit(i);
        Assert.Same(first, await Visit(0));
        await Visit(64);
        Assert.NotSame(second, await Visit(1));
        Assert.Same(first, await Visit(0));
    }

    [Theory]
    [InlineData("finish")]
    [InlineData("select")]
    [InlineData("forget")]
    public Task CacheEveryAuthorizedPackageEvenWhenThereAreMorePackagesThanDocumentSlots(string action)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            const int limit = CompanionBrowserRules.MaxSurfaces;
            var assets = new Assets();
            var store = new Directory { Assets = assets };
            var session = WorkspaceSession(store);
            session.Snapshot = session.Snapshot with { Navigation = new() };
            var packages = Enumerable.Range(0, limit + 3).Select(i => new RuntimeCompanionPackage(
                $"studio.{i:D2}", $"Studio {i:D2}", "1.0.0", new('a', 64), PackageReadinessState.Ready, true, true)).ToArray();
            var items = packages.Select(p => new RuntimeCompanionMenuItem(p,
                new(p.PackageId + ".settings", "Settings", ShowInHotbar: false), false)).ToArray();
            var files = packages.Select((p, i) => (p.PackageId, File: new RuntimeBrowserFile("index.html", 1,
                Convert.ToHexStringLower(SHA256.HashData([(byte)i]))))).ToDictionary(pair => pair.PackageId, pair => pair.File);
            session.ReadPage = page => Task.FromResult(new RuntimeCompanionPackagePage(session.Snapshot.RuntimeInstanceId,
                1, 1, RuntimeBootstrapState.Ready, false, page, packages.Length, packages.Skip(page * 8).Take(8).ToArray()));
            session.Menu = request => Task.FromResult(new RuntimeCompanionMenuPage(request, items.Length,
                items.Skip(request.Page * 8).Take(8).ToArray(), default));
            var denied = packages[limit].PackageId;
            session.Metadata = request =>
            {
                var id = request.Key.PackageId;
                if (id == denied && request.ProjectionIdentity is not null) throw new UnauthorizedAccessException("private");
                return new(request.Key, new('b', 64), 0, 1, 1, [items.Single(i => i.Package.PackageId == id).View!], [files[id]]);
            };
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reads = new List<string>();
            session.ReadRange = async (request, token) =>
            {
                var id = request.Key.PackageId;
                reads.Add(id);
                if (id == packages[^1].PackageId) await pending.Task.WaitAsync(token);
                return new(request, 1, new byte[] { (byte)Array.FindIndex(packages, p => p.PackageId == id) });
            };
            var surfaces = new List<Surface>();
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                surfaces.Add(new());
                return surfaces[^1];
            });
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            Assert.Empty(surfaces);
            Assert.Equal(packages.Where(p => p.PackageId != denied).Select(p => p.PackageId), reads);
            Assert.False(model.Preparation.IsCompleted);
            Assert.Contains("35", model.PreparationStatus);
            var preparation = model.Preparation;
            if (action == "forget")
            {
                store.Saved.Clear();
                await model.ProfileRemovedAsync(session.Host.Profile.DeviceId.ToString("D"));
                await preparation.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(session.Disposed);
                Assert.Empty(surfaces);
                Assert.Empty(model.PreparationStatus);
                Assert.Equal(limit + 1, assets.Saves);
                Assert.Empty(model.Profiles);
                return;
            }
            Task? opening = null;
            if (action == "select")
            {
                await model.NavigateAsync("settings");
                opening = model.SelectViewAsync(model.PackageSettings[^1]);
                Assert.False(opening.IsCompleted);
            }
            pending.SetResult();
            await preparation.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.DoesNotContain("private", model.PreparationStatus);
            Assert.Equal(limit + 2, assets.Files.Count);
            if (opening is null)
            {
                Assert.Empty(surfaces);
                await model.NavigateAsync("settings");
                opening = model.SelectViewAsync(model.PackageSettings[^1]);
            }
            await opening.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(Assert.Single(surfaces).Content, model.PresentationContent);
            Assert.Equal(limit + 2, reads.Count);
            Assert.Equal(limit + 2, assets.Reads);
            Assert.Empty(session.Updates);
            await model.BackAsync();
            Assert.Empty(model.PreparationStatus);
        });
}
