using System.Security.Cryptography;
using Avalonia.Controls;
using Sunder.App.Tests.TestSupport;
using Sunder.App.ViewModels;
using Sunder.App.Views;
using Sunder.Companions;
using Sunder.Runtime.Contracts;
using Xunit;

namespace Sunder.App.Tests;

public sealed partial class RemoteHostsViewModelTests
{
    private static readonly RuntimeBrowserView Home = new("studio.home", "Home", "rightTop");
    private static readonly RuntimeBrowserView Settings = new("studio.settings", "Settings", ShowInHotbar: false);
    private static readonly byte[] Index = new byte[RuntimeBrowserChunk.MaxBytes + 3];
    private static readonly RuntimeBrowserFile Entry = new("index.html", Index.Length, Convert.ToHexStringLower(SHA256.HashData(Index)));

    private static RuntimeBrowserPage Page(RuntimeBrowserPageRequest request)
        => new(request.Key, new('c', 64), 0, 2, 1, [Home, Settings], [Entry]);

    private static RuntimeBrowserChunk Range(RuntimeBrowserChunkRequest request)
        => new(request, Index.Length, Index.AsMemory(request.Offset, Math.Min(Index.Length - request.Offset, RuntimeBrowserChunk.MaxBytes)));

    [Fact]
    public async Task InventoryRejectsChangesAndAmbiguitiesAcrossIndividuallyValidPages()
    {
        var session = new Session(new Directory().First);
        var key = new RuntimeBrowserPresentationKey(session.Snapshot.RuntimeInstanceId, 1, "studio", "1.0.0", new('a', 64));
        var start = Enumerable.Range(0, 7).Select(i => Entry with { Name = $"A{i}" }).Append(Entry).ToArray();
        var last = Entry with { Name = "view.js" };
        var initial = new RuntimeBrowserPage(key, new('b', 64), 0, 1, 9, [Home], start);
        var next = new RuntimeBrowserPage(key, initial.ProjectionIdentity, 1, 1, 9, [], [last]);
        RuntimeBrowserPage following = next;
        session.Metadata = request => request.Page == 0 ? initial : following;
        var valid = await CompanionPresentation.InspectAsync(session, key, default);
        Assert.Equal(9, valid.Files.Length);
        foreach (var invalid in new[]
        {
            next with { ProjectionIdentity = new('c', 64) },
            next with { TotalViews = 2 },
            new(key, initial.ProjectionIdentity, 1, 1, 9, [], [last with { Name = "a0" }]),
            new(key, initial.ProjectionIdentity, 1, 1, 9, [], [last with { Name = "a9" }]),
            new(key, initial.ProjectionIdentity, 1, 1, 9, [], [last with { Size = 2 }]),
        })
        {
            following = invalid;
            await Assert.ThrowsAsync<InvalidDataException>(() => CompanionPresentation.InspectAsync(session, key, default));
        }
        RuntimeBrowserFile huge = new("a.wasm", CompanionBrowserRules.MaxFileBytes, new('e', 64));
        session.Metadata = _ => new(key, initial.ProjectionIdentity, 0, 1, 3, [Home], [huge, huge with { Name = "b.wasm" }, Entry]);
        await Assert.ThrowsAsync<InvalidDataException>(() => CompanionPresentation.InspectAsync(session, key, default));
    }

    [Fact]
    public async Task DownloadsResumeOnlyForTheSameEnrollmentAndRepairCachedBytesWithoutReplayingNewFailures()
    {
        var host = new Directory().First;
        var session = new Session(host) { Metadata = Page };
        var key = new RuntimeBrowserPresentationKey(session.Snapshot.RuntimeInstanceId, 1, "studio", "1.0.0", new('a', 64));
        var inventory = await CompanionPresentation.InspectAsync(session, key, default);
        var offsets = new List<int>();
        RuntimeBrowserChunk Capture(RuntimeBrowserChunkRequest request)
        {
            offsets.Add(request.Offset);
            return Range(request);
        }
        var cache = new CompanionPresentation();
        using var stop = new CancellationTokenSource();
        session.Range = Capture;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.DownloadAsync(session, inventory, _ => stop.Cancel(), stop.Token));
        Assert.Equal([0], offsets);
        var reconnect = new Session(host) { Metadata = Page, Range = Capture };
        var files = await cache.DownloadAsync(reconnect, inventory, _ => { }, default);
        Assert.Equal([0, RuntimeBrowserChunk.MaxBytes], offsets);
        Assert.Equal(Index, files[Entry.Name]);
        offsets.Clear();
        await cache.DownloadAsync(reconnect, inventory, _ => { }, default);
        Assert.Empty(offsets);
        files[Entry.Name][0] ^= 1;
        Assert.Equal(Index, (await cache.DownloadAsync(reconnect, inventory, _ => { }, default))[Entry.Name]);
        Assert.Equal([0, RuntimeBrowserChunk.MaxBytes], offsets);
        reconnect.Metadata = _ => throw new UnauthorizedAccessException();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => cache.DownloadAsync(reconnect, inventory, _ => { }, default));
        var other = new Session(host with { Profile = host.Profile with { DeviceId = Guid.NewGuid() } }) { Metadata = Page };
        offsets.Clear();
        other.Range = r => Capture(r) with { Data = new byte[1] };
        await Assert.ThrowsAsync<InvalidDataException>(() => cache.DownloadAsync(other, inventory, _ => { }, default));
        Assert.Equal([0], offsets);
        offsets.Clear();
        other.Range = r => Capture(r) with { Data = Enumerable.Repeat((byte)1, Range(r).Data.Length).ToArray() };
        await Assert.ThrowsAsync<InvalidDataException>(() => cache.DownloadAsync(other, inventory, _ => { }, default));
        Assert.Equal([0, RuntimeBrowserChunk.MaxBytes], offsets);
    }

    [Fact]
    public Task OnlyTheCurrentAuthorizedViewCanBeRevealedAndSettingsRemainPrivate()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            var session = store.Next = new Session(store.First) { Metadata = Page, Range = Range };
            var changed = new TaskCompletionSource<RuntimeCompanionPackagePage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var package = new RuntimeCompanionPackage("studio", "Studio", "1.0.0", new('a', 64), PackageReadinessState.Ready, true, true);
            var catalog = new RuntimeCompanionPackagePage(session.Snapshot.RuntimeInstanceId, 1, 1, RuntimeBootstrapState.Ready, false, 0, 1, [package]);
            session.ReadPage = _ => Task.FromResult(catalog);
            session.WaitPage = (page, token) => (page.SessionGeneration == 1 ? changed : new TaskCompletionSource<RuntimeCompanionPackagePage>()).Task.WaitAsync(token);
            Surface surface = new();
            await using var model = new RemoteHostsViewModel(store, () => surface);
            var dialog = new RemoteHostsWindow(model);
            dialog.Show();
            try
            {
                await model.ConnectAsync(Assert.Single(model.Profiles));
                model.ShowPackages();
                var row = Assert.Single(model.Catalog!.Rows);
                await model.InspectPackageAsync(row);
                var stale = model.PresentationViews[0];
                await ManagementWindowAssert.CheckLayoutsAsync(dialog, state: "view-picker");
                var edit = model.OpenViewAsync(stale);
                var sent = Assert.Single(session.Updates);
                Assert.Equal(new RuntimeShellView(package.PackageId, Home.ViewId), sent.Navigation.RightTop);
                Assert.Equal(Home.ViewId, sent.Navigation.PrimaryViewId);
                Assert.False(surface.Revealed);
                session.Metadata = _ => throw new UnauthorizedAccessException("private diagnostic");
                session.Receipt.SetResult(new(sent.MutationId, 2, session.Snapshot with
                    { Revision = 2, Navigation = sent.Navigation, LastMutationId = sent.MutationId }));
                await edit;
                Assert.False(surface.Revealed);
                Assert.Equal(1, surface.Disposals);
                Assert.DoesNotContain("private", model.PresentationStatus);
                await model.CloseViewAsync();
                session.Metadata = Page;
                surface = new();
                await model.InspectPackageAsync(row);
                await model.OpenViewAsync(stale);
                Assert.False(model.Presenting);
                await model.OpenViewAsync(model.PresentationViews[1]);
                Assert.True(surface.Revealed);
                Assert.Single(session.Updates);
                await ManagementWindowAssert.CheckLayoutsAsync(dialog, state: "settings");
                changed.SetResult(catalog with { SessionGeneration = 2, SequenceId = 2 });
                await surface.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(model.ShowingPresentation);
                Assert.Null(model.PresentationContent);
                Assert.Equal(1, surface.Disposals);
                var late = surface = new() { Startup = new(TaskCreationOptions.RunContinuationsAsynchronously) };
                await model.InspectPackageAsync(Assert.Single(model.Catalog!.Rows));
                var opening = model.OpenViewAsync(model.PresentationViews[1]);
                await model.CloseViewAsync();
                surface = new();
                await model.InspectPackageAsync(Assert.Single(model.Catalog.Rows));
                await model.OpenViewAsync(model.PresentationViews[1]);
                late.Startup.SetResult();
                await opening;
                Assert.False(late.Revealed);
                Assert.Equal(1, late.Disposals);
                Assert.Same(surface.Content, model.PresentationContent);
                await model.SuspendAsync();
                Assert.Equal(1, surface.Disposals);
            }
            finally { dialog.Close(); }
        });

    private sealed class Surface : ICompanionSurface
    {
        public Control Content { get; } = new Border();
        internal TaskCompletionSource? Startup;
        internal TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Revealed;
        internal int Disposals;
        public Task ShowAsync(RuntimeBrowserView view, IReadOnlyDictionary<string, byte[]> files, CancellationToken token)
            => Startup?.Task ?? Task.CompletedTask;
        public Task RevealAsync(CancellationToken token)
        {
            Revealed = true;
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            ++Disposals;
            Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
