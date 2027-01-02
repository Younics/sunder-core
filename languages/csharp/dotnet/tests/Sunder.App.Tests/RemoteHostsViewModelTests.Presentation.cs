using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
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
    public async Task PortableEntryAndNavigationComeOnlyFromTheCurrentHostDeclaration()
    {
        var session = new Session(new Directory().First);
        var key = new RuntimeBrowserPresentationKey(session.Snapshot.RuntimeInstanceId, 1, "studio", "1.0.0", new('a', 64));
        var module = Entry with { Name = "views/a.mjs" };
        var extra = Entry with { Name = "views/b.js" };
        var navigation = "studio:studio.home:viewer:viewer.main:"u8.ToArray();
        var links = new RuntimeBrowserFile(RuntimeBrowserUi.LinksName, navigation.Length,
            Convert.ToHexStringLower(SHA256.HashData(navigation)));
        var ui = new RuntimeBrowserUi(RuntimeBrowserUi.ProtocolV1, module.Name);
        var page = new RuntimeBrowserPage(key, new('d', 64), 0, 1, 3, [Home], [links, module, extra]) { Ui = ui };
        session.Metadata = _ => page;
        session.Range = r => r.FileSha256 == links.Sha256 ? new(r, navigation.Length, navigation) : Range(r);
        var cache = new CompanionPresentation();
        var inventory = await cache.DiscoverAsync(session, key, default);
        var files = await cache.DownloadAsync(session, inventory, _ => { }, default);
        var bundle = CompanionPresentation.Module(inventory, files);
        Assert.Equal(module.Name, bundle.Entry);
        Assert.Same(files, bundle.Files);
        Assert.Empty(await cache.LinksAsync(session, inventory, files, default));
        foreach (var other in new RuntimeBrowserUi?[]
        {
            null, ui with { Protocol = "sunder.ui.v2" }, ui with { Entry = "views/a.MJS" },
            ui with { Entry = "../a.mjs" }, ui with { Entry = "views/b.js" }, ui with { Links = links },
            ui with { Links = links with { Size = RuntimeBrowserUi.MaxLinksBytes + 1 } },
        })
        {
            page = page with { Ui = other };
            await Assert.ThrowsAsync<InvalidDataException>(() => CompanionPresentation.RevalidateAsync(session, inventory, default));
        }
        page = page with { Ui = ui with { Entry = "views/missing.js" } };
        await Assert.ThrowsAsync<InvalidDataException>(() => CompanionPresentation.InspectAsync(session, key, default));
        page = page with { Ui = ui with { Links = links } };
        await Assert.ThrowsAsync<InvalidDataException>(() => cache.DiscoverAsync(session, key, default));
        var authorized = await CompanionPresentation.InspectAsync(session, key, default);
        var declared = await cache.LinksAsync(session, authorized, files, default);
        Assert.Equal("viewer.main", Assert.Single(declared).ToView);
        Assert.NotNull(CompanionViewRequest.Parse("""{"viewId":"viewer.main","parameters":{}}""", "studio", Home.ViewId, declared));
        Assert.Null(CompanionViewRequest.Parse("""{"viewId":"viewer.main","parameters":{"":null}}""", "studio", Home.ViewId, declared));
        Assert.Null(CompanionViewRequest.Parse("""{"viewId":"viewer.main","parameters":{"id":"1"}}""", "studio", Home.ViewId, declared));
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
    public Task ServiceCallsBindTheInstalledViewAndPreserveUtf8AndStreamCancellationAcrossFragments()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var token = deadline.Token;
            var session = new Session(new Directory().First);
            var key = new RuntimeBrowserPresentationKey(session.Snapshot.RuntimeInstanceId, 1, "studio", "1.0.0", new('a', 64));
            var page = Page(new(key, null, 0));
            var requests = new List<RuntimeBrowserServiceFrame>();
            var responses = Channel.CreateUnbounded<RuntimeBrowserServiceFrame>();
            var input = Channel.CreateUnbounded<string>();
            var surface = new Surface { Input = input.Reader };
            var text = new string('x', RuntimeBrowserServiceFrame.MaxFragmentBytes - 1) + "中:🙂";
            var bytes = Encoding.UTF8.GetBytes(text);
            var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Service = async (frame, ct) =>
            {
                if (frame.Kind == "take") return await responses.Reader.ReadAsync(ct);
                requests.Add(frame);
                if (frame is { Kind: "submit", Call: 1 }) submitted.SetResult();
                return new(frame.SurfaceId, "ack", frame.Call, default);
            };
            var service = new CompanionServiceClient(session, surface).RunAsync(page, Settings, token);
            Assert.Empty(requests);
            await input.Writer.WriteAsync("1:submit:" + text, token);
            await submitted.Task.WaitAsync(token);
            var open = requests[0];
            Assert.Equal(new(key, page.ProjectionIdentity, 0), open.Presentation);
            Assert.Equal(Settings.ViewId, open.ViewId);
            Assert.Equal(bytes, requests.Skip(1).SelectMany(f => f.Data.ToArray()).ToArray());
            var id = open.SurfaceId;
            await responses.Writer.WriteAsync(new(id, "part", 1, requests[1].Data), token);
            await responses.Writer.WriteAsync(new(id, "item", 1, requests[2].Data), token);
            Assert.Equal((1, "item", text), await surface.Output.Reader.ReadAsync(token));
            await input.Writer.WriteAsync("1:advance:", token);
            await input.Writer.WriteAsync("1:cancel:", token);
            var fragment = Enumerable.Range(0, RuntimeBrowserServiceFrame.MaxFragmentBytes)
                .Select(i => (byte)(i % 256)).ToArray();
            await input.Writer.WriteAsync("2:submit:{}", token);
            await input.Writer.WriteAsync("2:supply:" + Convert.ToBase64String(fragment), token);
            await input.Writer.WriteAsync("2:supply:", token);
            await input.Writer.WriteAsync("1:submit:replay", token);
            await Assert.ThrowsAsync<InvalidDataException>(() => service);
            Assert.Equal(["open", "part", "submit", "advance", "cancel", "submit", "supply", "supply", "close"],
                requests.Select(frame => frame.Kind));
            Assert.Equal(fragment, requests[6].Data.ToArray());
            Assert.True(requests[7].Data.IsEmpty);
            Assert.NotEqual(Guid.Empty, id);
            Assert.All(requests, frame => Assert.Equal(id, frame.SurfaceId));
        });

    [Fact]
    public Task ServiceRepliesCannotCombineDifferentCallsOrDeliverInvalidUtf8()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var token = deadline.Token;
            var paired = new Directory().First;
            var local = paired with { Profile = paired.Profile with { DeviceId = Guid.Empty } };
            foreach (var scenario in new[] { "interleaved", "encoding", "paired", "public", "partial", "desktop" })
            {
                var session = new Session(scenario == "paired" ? paired : local);
                var key = new RuntimeBrowserPresentationKey(session.Snapshot.RuntimeInstanceId, 1, "studio", "1.0.0", new('a', 64));
                var page = Page(new(key, null, 0));
                var input = Channel.CreateUnbounded<string>();
                var surface = new Surface { Input = input.Reader };
                var responses = Channel.CreateUnbounded<RuntimeBrowserServiceFrame>();
                var closes = 0;
                session.Service = async (frame, ct) =>
                {
                    if (frame.Kind == "take") return await responses.Reader.ReadAsync(ct);
                    if (frame.Kind == "close") closes++;
                    if (frame is { Kind: "submit", Call: 2 })
                    {
                        if (scenario is "interleaved" or "encoding" or "partial")
                            await responses.Writer.WriteAsync(new(frame.SurfaceId, "part", 1, new byte[RuntimeBrowserServiceFrame.MaxFragmentBytes]), ct);
                        await responses.Writer.WriteAsync(scenario switch
                        {
                            "interleaved" => new(frame.SurfaceId, "value", 2, "true"u8.ToArray()),
                            "encoding" => new(frame.SurfaceId, "item", 1, new byte[] { 0xff }),
                            _ => new(frame.SurfaceId, "launch", 1, "{}"u8.ToArray()),
                        }, ct);
                    }
                    return new(frame.SurfaceId, "ack", frame.Call, default);
                };
                await input.Writer.WriteAsync("1:submit:{}", token);
                await input.Writer.WriteAsync("2:submit:{}", token);
                var service = new CompanionServiceClient(session, surface).RunAsync(page, scenario == "public" ? Home : Settings, token);
                if (scenario == "desktop")
                {
                    Assert.Equal((1, "launch", "{}"), await surface.Output.Reader.ReadAsync(token));
                    await input.Writer.WriteAsync("1:submit:replay", token);
                }
                if (scenario == "encoding") await Assert.ThrowsAsync<DecoderFallbackException>(() => service);
                else await Assert.ThrowsAsync<InvalidDataException>(() => service);
                Assert.Equal(1, closes);
                Assert.False(surface.Output.Reader.TryRead(out _));
            }
        });

    [Fact]
    public Task OpeningAWorkspaceViewFromCompactPackagesKeepsItVisibleWhenRotating()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = WorkspaceSession(store);
            var surfaces = new List<Surface>();
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                surfaces.Add(new());
                return surfaces[^1];
            }) { Compact = true };
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            await model.Preparation;
            var primary = Assert.Single(surfaces, surface => surface.Revealed);
            await model.NavigateAsync("packages");
            Assert.True(model.ShowHome && model.ShowingPackages);
            await model.InspectPackageAsync(model.Catalog!.Rows[1]);
            Assert.Same(primary.Content, model.PresentationContent);
            model.Compact = false;
            Assert.Same(primary.Content, model.Middle.Content);
            Assert.False(model.ModalOpen);
            model.Compact = true;
            Assert.Same(primary.Content, model.PresentationContent);
            Assert.False(model.ShowPresentationHeader || primary.Covered);
            Assert.Equal(5, surfaces.Count);
            Assert.Empty(session.Updates);
        });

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
                await model.ShowDevicesAsync();
                await model.Picker!.SelectCommand.ExecuteAsync(Assert.Single(model.Picker.Rows, d => !d.Local));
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

    private sealed class Surface : ICompanionSurface, ICompanionWorkspaceSurface
    {
        internal List<bool> Themes { get; } = [];
        public void SetLightTheme(bool light) => Themes.Add(light);
        internal bool Covered;
        public void Cover(Avalonia.Rect? overlay, bool dim, bool dragging, bool hidden)
            => Covered = hidden || overlay.HasValue || dim || dragging;
        public Control Content { get; } = new Border();
        internal TaskCompletionSource? Startup;
        internal TaskCompletionSource Revealing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource? Reveal;
        internal TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Revealed;
        internal RuntimeBrowserView? View;
        internal IReadOnlyDictionary<string, byte[]>? Files;
        internal int Disposals;
        internal Func<IDisposable?>? Capture;
        public IDisposable? HoldLastFrame() => Capture?.Invoke();
        internal Func<ICompanionDraft?>? Draft;
        public ICompanionDraft? HoldDraft() => Draft?.Invoke();
        internal TaskCompletionSource? InputReady;
        public Task WaitForInputAsync(CancellationToken token) => InputReady?.Task.WaitAsync(token) ?? Task.CompletedTask;
        internal ChannelReader<string> Input { get; init; } = Channel.CreateUnbounded<string>().Reader;
        internal Channel<(int, string, string)> Output { get; } = Channel.CreateUnbounded<(int, string, string)>();
        internal Channel<(int, string, string)> Commands { get; } = Channel.CreateUnbounded<(int, string, string)>();
        internal TaskCompletionSource? Abort;
        public async Task ViewCommandAsync(int id, string action, string body, CancellationToken token)
        {
            await Commands.Writer.WriteAsync((id, action, body), token);
            if (action == "abort" && Abort is not null) await Abort.Task.WaitAsync(token);
        }
        public Task<string> NextAsync(CancellationToken token) => Input.ReadAsync(token).AsTask();
        public Task ReplyAsync(int call, string kind, string body, CancellationToken token)
            => Output.Writer.WriteAsync((call, kind, body), token).AsTask();
        public Task ShowAsync(RuntimeBrowserView view, string entry, IReadOnlyDictionary<string, byte[]> files, CancellationToken token)
        {
            Assert.Null(View);
            Assert.NotEmpty(files[entry]);
            View = view;
            Files = files;
            return Startup?.Task ?? Task.CompletedTask;
        }
        public Task RevealAsync(CancellationToken token)
        {
            Revealed = true;
            Revealing.TrySetResult();
            return Reveal?.Task.WaitAsync(token) ?? Task.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            ++Disposals;
            Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
