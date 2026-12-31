using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Sunder.App.Tests.TestSupport;
using Sunder.App.ViewModels;
using Sunder.Companions;
using Sunder.Runtime.Contracts;
using Xunit;

namespace Sunder.App.Tests;

public sealed partial class RemoteHostsViewModelTests
{
    private const string Route = "pkg.0:pkg.0.main:studio:studio.home:sessionId,turnId";
    private const string Parameters = """{"sessionId":"one:two","turnId":null}""";
    private const string Link = """{"viewId":"studio.home","parameters":""" + Parameters + "}";
    private const string EditorLink = """{"packageId":"studio","parameters":null}""";

    [Fact]
    public void LinksRequireBothOwnersAndBoundedNamedParameters()
    {
        var bytes = BrowserViewLink.Encode("pkg.0", ["pkg.0.main"], Route);
        var source = BrowserViewLink.Read("pkg.0", ["pkg.0.main"], bytes);
        Assert.Equal(Assert.Single(source), Assert.Single(BrowserViewLink.Read("studio", ["studio.home"], bytes)));
        Assert.Equal(Parameters, CompanionViewRequest.Parse(Link, "pkg.0", "pkg.0.main", source)?.Parameters);
        Assert.Null(CompanionViewRequest.Parse(Link, "pkg", "pkg.0.main", source));
        Assert.Null(CompanionViewRequest.Parse(Link, "pkg.0", "pkg.0.other", source));
        Assert.Null(CompanionViewRequest.Parse(Link, "pkg.0", "pkg.0.main", []));
        foreach (var invalid in new[]
        {
            Route + ";" + Route, Route + ",sessionId", Route + ",*", Route + "\n",
            Route.Replace("studio", "Studio"), Route.Replace("studio", "bad..id"), Route.Replace("studio", new string('a', 129)),
            Route.Replace("studio.home", "studio.settings"), Route.Replace("pkg.0.main", "pkg.0.other"),
            Route + ";" + Route.Replace("turnId", "key"),
        })
            Assert.Throws<InvalidDataException>(() => BrowserViewLink.Encode("pkg.0", ["pkg.0.main"], invalid));
        foreach (var invalid in new[]
        {
            Link.Replace("sessionId", "SessionId"), Link.Replace("null", "3"), Link.Replace("null", "{}"),
            Link.Replace("one:two", new string('x', 513)), Link.Replace("one:two", @"\u0000"),
            Link.Replace("studio.home", "studio.settings"), Link.Replace(Parameters, "{}"),
            Link.Replace(Parameters, "null"), Link.Replace(Parameters, """{"openUrl":"https://example.invalid"}"""),
            EditorLink.Replace("null", Parameters), EditorLink.Replace("packageId", "viewId"),
            EditorLink.Replace("studio", "not.valid-identifier"),
            """{"packageId":"studio","parameters":{},"sender":"pkg.0.main"}""",
        })
            Assert.Null(CompanionViewRequest.Parse(invalid, "pkg.0", "pkg.0.main", source));
    }

    private sealed class LinkedViews : IAsyncDisposable
    {
        internal readonly Session Session;
        internal readonly RemoteHostsViewModel Model;
        internal readonly Dictionary<Surface, ChannelWriter<string>> Inputs = [];
        internal Surface Source => Inputs.Keys.Single(s => s.View?.ViewId == "pkg.0.main");
        internal Surface Target => Inputs.Keys.Single(s => s.View == Home);
        internal Surface EditorSurface => Inputs.Keys.Single(s => s.View == Settings);
        private readonly TaskCompletionSource<Surface> _destination = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource? HoldReveal;

        internal LinkedViews(bool compact = false, bool matching = true, TaskCompletionSource? startup = null)
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            Session = store.Next = MenuSession(store.First);
            Session.Snapshot = Session.Snapshot with
            {
                Navigation = new(Middle: new("pkg.0", "pkg.0.main"), PrimaryViewId: "pkg.0.main"),
            };
            var bytes = Encoding.UTF8.GetBytes(Route);
            var file = new RuntimeBrowserFile(BrowserViewLink.FileName, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
            Session.Metadata = r => r.Key.PackageId == "studio"
                ? matching ? new(r.Key, new('c', 64), 0, 2, 2, [Home, Settings], [Entry, file]) : Page(r)
                : new(r.Key, new('c', 64), 0, 1, 2, [new("pkg.0.main", "Main")], [Entry, file]);
            Session.Range = r => r.FileSha256 == file.Sha256 ? new(r, bytes.Length, bytes) : Range(r);
            Model = new(store, () =>
            {
                var input = Channel.CreateUnbounded<string>();
                var surface = new Surface { Input = input.Reader, Startup = Inputs.Count == 1 ? startup : null };
                Inputs.Add(surface, input.Writer);
                if (Inputs.Count == 2)
                {
                    surface.Reveal = HoldReveal;
                    _destination.SetResult(surface);
                }
                return surface;
            }, new Layout()) { Compact = compact };
        }

        internal async Task ConnectAsync()
        {
            await Model.RefreshAsync();
            await Model.ConnectAsync(Assert.Single(Model.Profiles));
            Assert.True(Source.Revealed);
            Assert.Single(Inputs);
        }

        internal async Task<Surface> RequestAsync(string body = Link, int id = 1)
        {
            Send(Source, $"{id}:open:{body}");
            return await _destination.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        internal void Send(Surface from, string message) => Assert.True(Inputs[from].TryWrite("view:" + message));
        internal static async Task ExpectAsync(Surface on, int id, string action, string body = "")
            => Assert.Equal((id, action, body), await on.Commands.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        public ValueTask DisposeAsync() => Model.DisposeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LinkStartsOnlyItsDestinationAndPresentsOnlyAfterSelection(bool compact)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var startup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var trial = new LinkedViews(compact, startup: startup);
            await trial.ConnectAsync();
            var source = trial.Source;
            var session = trial.Session;
            var target = await trial.RequestAsync();
            Assert.Equal(Home, target.View);
            Assert.False(target.Commands.Reader.TryPeek(out _));
            startup.SetResult();
            await LinkedViews.ExpectAsync(target, 1, "prepare", Parameters);
            Assert.True(target.Covered);
            Assert.Empty(session.Updates);
            trial.Send(target, "1:yes:prepare");
            await session.FirstUpdate.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var update = Assert.Single(session.Updates);
            Assert.Equal(new RuntimeShellView("studio", "studio.home"), update.Navigation.RightTop);
            Assert.False(target.Revealed);
            session.Snapshot = session.Snapshot with { Revision = 2, Navigation = update.Navigation, LastMutationId = update.MutationId };
            session.Receipt.SetResult(new(update.MutationId, 2, session.Snapshot));
            await LinkedViews.ExpectAsync(target, 1, "present");
            Assert.Same(target.Content, compact ? trial.Model.PresentationContent : trial.Model.Right.Content);
            Assert.True(target.Revealed && !target.Covered);
            Assert.Equal(compact, source.Covered);
            trial.Send(target, "1:yes:present");
            await LinkedViews.ExpectAsync(source, 1, "opened");
            trial.Send(source, "2:open:" + Link);
            if (compact)
                await LinkedViews.ExpectAsync(source, 2, "denied");
            else
            {
                await LinkedViews.ExpectAsync(target, 2, "prepare", Parameters);
                trial.Send(target, "2:yes:prepare");
                await LinkedViews.ExpectAsync(target, 2, "present");
                trial.Send(target, "2:yes:present");
                await LinkedViews.ExpectAsync(source, 2, "opened");
            }
            Assert.Single(session.Updates);
            Assert.Equal(2, trial.Inputs.Count);
            Assert.All(trial.Inputs.Keys, s => Assert.Equal(0, s.Disposals));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LinkRequiresReciprocalDeclarationButCanShowPrivateEditorWithoutParameters(bool compact)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            await using var trial = new LinkedViews(compact, matching: false);
            await trial.ConnectAsync();
            await trial.Model.Preparation;
            trial.Send(trial.Source, "1:open:" + Link);
            await LinkedViews.ExpectAsync(trial.Source, 1, "denied");
            Assert.Single(trial.Inputs);
            trial.Send(trial.Source, "2:open:" + EditorLink);
            await LinkedViews.ExpectAsync(trial.Source, 2, "opened");
            Assert.True(trial.Model.OnSettings && trial.Model.PrivateView);
            Assert.Same(trial.EditorSurface.Content, trial.Model.PresentationContent);
            trial.Send(trial.Source, "3:open:" + Link);
            await LinkedViews.ExpectAsync(trial.Source, 3, "denied");
            trial.Model.ShowViews();
            Assert.Same(trial.Source.Content, compact ? trial.Model.PresentationContent : trial.Model.Middle.Content);
            Assert.Empty(trial.Session.Updates);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SettingsLinkChecksEachInventoryOnceAndRechecksBeforeReveal(bool samePackage)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            await using var trial = new LinkedViews();
            var session = trial.Session;
            if (samePackage)
                session.Snapshot = session.Snapshot with
                {
                    Navigation = new(RightTop: new("studio", Home.ViewId), PrimaryViewId: Home.ViewId),
                };
            await trial.Model.RefreshAsync();
            await trial.Model.ConnectAsync(Assert.Single(trial.Model.Profiles));
            await trial.Model.Preparation;

            var source = samePackage ? trial.Target : trial.Source;
            // Exercise the warm path after an actual user visit. The file
            // preparation pass no longer starts the private editor.
            await trial.Model.NavigateAsync("settings");
            await trial.Model.SelectViewAsync(Assert.Single(trial.Model.PackageSettings));
            var editor = trial.EditorSurface;
            trial.Model.ShowViews();
            var metadata = session.Metadata!;
            var checks = new List<string>();
            session.Metadata = request =>
            {
                Assert.Equal(0, request.Page);
                Assert.NotNull(request.ProjectionIdentity);
                checks.Add(request.Key.PackageId);
                return metadata(request);
            };
            trial.Send(source, "1:open:" + EditorLink);
            await LinkedViews.ExpectAsync(source, 1, "opened");
            Assert.Equal(samePackage ? ["studio", "studio"] : new[] { "pkg.0", "studio", "studio" }, checks);
            Assert.Same(editor.Content, trial.Model.PresentationContent);
            Assert.Empty(session.Updates);
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task LinkCancellationWithdrawsOnlyItsOwnPendingEditor(bool compact, bool manual)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            await using var trial = new LinkedViews(compact);
            await trial.ConnectAsync();
            await trial.Model.Preparation;
            trial.HoldReveal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var editor = await trial.RequestAsync(EditorLink);
            var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            trial.Model.PropertyChanged += (_, _) =>
            {
                if (trial.Model.PresentationContent == editor.Content) shown.TrySetResult();
            };
            await editor.Revealing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(editor.Revealed && trial.Model.OnSettings);
            Assert.Null(trial.Model.PresentationContent);
            if (manual) await trial.Model.SelectViewAsync(Assert.Single(trial.Model.PackageSettings, r => r.Current));
            else trial.Send(trial.Source, "1:cancel:");
            await LinkedViews.ExpectAsync(trial.Source, 1, "denied");
            trial.HoldReveal.SetResult();
            if (manual) await shown.Task.WaitAsync(TimeSpan.FromSeconds(5));
            else Assert.False(shown.Task.IsCompleted);
            Assert.Equal(manual, trial.Model.OnSettings);
            if (manual) Assert.Same(editor.Content, trial.Model.PresentationContent);
            else Assert.Same(trial.Source.Content, compact ? trial.Model.PresentationContent : trial.Model.Middle.Content);
            Assert.Empty(trial.Session.Updates);
            Assert.Equal(0, editor.Disposals);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LinkAbortsDuringAnUncertainCommitEvenWhenAnotherDeviceSelectsTheSameView(bool compact)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            await using var trial = new LinkedViews(compact);
            await trial.ConnectAsync();
            var session = trial.Session;
            await trial.RequestAsync();
            await LinkedViews.ExpectAsync(trial.Target, 1, "prepare", Parameters);
            trial.Send(trial.Target, "1:yes:prepare");
            await session.FirstUpdate.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var edit = Assert.Single(session.Updates);
            session.Snapshot = session.Snapshot with
            {
                Revision = 2, Navigation = edit.Navigation, LastMutationId = Guid.NewGuid(),
            };
            session.Change.SetResult(session.Snapshot);
            await LinkedViews.ExpectAsync(trial.Target, 1, "abort");
            await LinkedViews.ExpectAsync(trial.Source, 1, "denied");
            session.Receipt.SetException(new IOException());
            await WaitForUiAsync();
            Assert.Single(session.Updates);
            Assert.Equal(2, session.Reads);
            Assert.Same(trial.Target.Content, compact ? trial.Model.PresentationContent : trial.Model.Right.Content);
            Assert.False(trial.Target.Commands.Reader.TryPeek(out _));
        });

    [Fact]
    public Task LinkRejectsMalformedRequestsWithoutLosingTheDocument()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            await using var trial = new LinkedViews();
            await trial.ConnectAsync();
            var id = 0;
            foreach (var body in new[]
            {
                "{", Link + "[]", Link.Replace("one:two", @"\ud800"),
                Link.Replace(Parameters, """{"sessionId":"a","sessionId":"b"}"""),
                Link.Replace(Parameters, """{"sessionId":"a","\u0073essionId":"b"}"""),
                Link.Replace("\"parameters\":", "\"parameters\":null,\"parameters\":"),
                Link.Replace("one:two", new string('x', 8050)),
            })
            {
                trial.Send(trial.Source, $"{++id}:open:{body}");
                await LinkedViews.ExpectAsync(trial.Source, id, "denied");
            }
            Assert.Empty(trial.Session.Updates);
            Assert.Single(trial.Inputs);
            await trial.RequestAsync(id: ++id);
            await LinkedViews.ExpectAsync(trial.Target, 1, "prepare", Parameters);
            trial.Send(trial.Target, "1:no:prepare");
            await LinkedViews.ExpectAsync(trial.Source, id, "denied");
        });

    [Fact]
    public Task LinkRetirementJoinsTheSourceAndDestinationBeforeDisposal()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            await using var trial = new LinkedViews();
            await trial.ConnectAsync();
            var source = trial.Source;
            var target = await trial.RequestAsync();
            target.Abort = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await LinkedViews.ExpectAsync(target, 1, "prepare", Parameters);
            var close = trial.Model.BackAsync();
            await LinkedViews.ExpectAsync(target, 1, "abort");
            Assert.False(close.IsCompleted);
            Assert.True(source.Covered && target.Covered);
            Assert.Equal(0, source.Disposals + target.Disposals);
            target.Abort.SetResult();
            await close.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, source.Disposals);
            Assert.Equal(1, target.Disposals);
            Assert.False(source.Commands.Reader.TryPeek(out _));
            Assert.Empty(trial.Session.Updates);
        });

    [Theory]
    [InlineData("cancel")]
    [InlineData("popup")]
    [InlineData("modal")]
    [InlineData("drag")]
    [InlineData("rotate")]
    [InlineData("operation")]
    public Task LinkStopsWhileWaitingForPresentation(string reason)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            await using var trial = new LinkedViews();
            var session = trial.Session;
            var operation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.WaitPage = async (page, token) =>
            {
                await operation.Task.WaitAsync(token);
                session.WaitPage = null;
                return page with { SequenceId = page.SequenceId + 1, PackageOperationActive = true };
            };
            await trial.ConnectAsync();
            await trial.RequestAsync();
            await LinkedViews.ExpectAsync(trial.Target, 1, "prepare", Parameters);
            trial.Send(trial.Target, "1:yes:prepare");
            await session.FirstUpdate.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var edit = Assert.Single(session.Updates);
            session.Snapshot = session.Snapshot with { Revision = 2, Navigation = edit.Navigation, LastMutationId = edit.MutationId };
            session.Receipt.SetResult(new(edit.MutationId, 2, session.Snapshot));
            await LinkedViews.ExpectAsync(trial.Target, 1, "present");
            switch (reason)
            {
                case "cancel": trial.Send(trial.Source, "1:cancel:"); break;
                case "popup": trial.Model.TogglePopup("views"); break;
                case "modal": await trial.Model.NavigateAsync("settings"); break;
                case "drag": trial.Model.CoverPanes(null, false, true); break;
                case "rotate": trial.Model.Compact = true; break;
                case "operation": operation.SetResult(); break;
            }
            await LinkedViews.ExpectAsync(trial.Target, 1, "abort");
            trial.Send(trial.Target, "1:yes:present");
            await LinkedViews.ExpectAsync(trial.Source, 1, "denied");
            Assert.Single(session.Updates);
        });

    [Fact]
    public Task LinkRetiresWhenCommitReconciliationFindsADifferentRuntime()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            await using var trial = new LinkedViews();
            await trial.ConnectAsync();
            var session = trial.Session;
            var source = trial.Source;
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.OnDispose = () => { closed.TrySetResult(); return Task.CompletedTask; };
            var target = await trial.RequestAsync();
            await LinkedViews.ExpectAsync(target, 1, "prepare", Parameters);
            trial.Send(target, "1:yes:prepare");
            await session.FirstUpdate.Task.WaitAsync(TimeSpan.FromSeconds(5));
            session.Snapshot = session.Snapshot with { RuntimeInstanceId = Guid.NewGuid() };
            session.Receipt.SetException(new IOException());
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(trial.Model.Connected);
            Assert.Single(session.Updates);
            Assert.Equal(2, session.Reads);
            await LinkedViews.ExpectAsync(target, 1, "abort");
            Assert.Equal(1, source.Disposals);
            Assert.Equal(1, target.Disposals);
            Assert.False(source.Commands.Reader.TryPeek(out _));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LinkStopsWhenTheUserOpensTheDrawerOrReaffirmsTheCurrentPin(bool drawer)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            await using var trial = new LinkedViews(compact: true);
            await trial.ConnectAsync();
            await trial.RequestAsync();
            await LinkedViews.ExpectAsync(trial.Target, 1, "prepare", Parameters);
            if (drawer) trial.Model.DrawerOpen = true;
            else await trial.Model.SelectViewAsync(Assert.Single(trial.Model.Pins, p => p.Current));
            await LinkedViews.ExpectAsync(trial.Target, 1, "abort");
            await LinkedViews.ExpectAsync(trial.Source, 1, "denied");
            Assert.Same(trial.Source.Content, trial.Model.PresentationContent);
            Assert.Empty(trial.Session.Updates);
        });

    [Fact]
    public Task LinkAcknowledgmentsAreSpecificToOneDeliveryAndPhase()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var surface = new Surface();
            var channel = new CompanionViewChannel(surface, (_, _) => throw new InvalidOperationException());
            Task<bool> Deliver() => channel.DeliverAsync(Parameters, () => Task.FromResult(true), deadline.Token);
            var declined = Deliver();
            await LinkedViews.ExpectAsync(surface, 1, "prepare", Parameters);
            channel.Receive("view:1:no:prepare", deadline.Token);
            Assert.False(await declined);
            await LinkedViews.ExpectAsync(surface, 1, "abort");
            var next = Deliver();
            await LinkedViews.ExpectAsync(surface, 2, "prepare", Parameters);
            channel.Receive("view:1:yes:prepare", deadline.Token);
            channel.Receive("view:2:no:present", deadline.Token);
            channel.Receive("view:2:yes:prepare", deadline.Token);
            await LinkedViews.ExpectAsync(surface, 2, "present");
            channel.Receive("view:2:yes:prepare", deadline.Token);
            channel.Receive("view:1:yes:present", deadline.Token);
            channel.Receive("view:2:no:present", deadline.Token);
            Assert.False(await next);
            await LinkedViews.ExpectAsync(surface, 2, "abort");
        });

    [Fact]
    public Task LinksCanAwaitServicesWithoutOpeningAHostCallerOrConsumingItsCallNumbers()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var token = deadline.Token;
            var session = new Session(new Directory().First);
            var key = new RuntimeBrowserPresentationKey(session.Snapshot.RuntimeInstanceId, 1, "studio", "1.0.0", new('a', 64));
            var input = Channel.CreateUnbounded<string>();
            var surface = new Surface { Input = input.Reader };
            var calls = new List<(string, int)>();
            var responses = Channel.CreateUnbounded<RuntimeBrowserServiceFrame>();
            session.Service = async (request, ct) =>
            {
                if (request.Kind == "take") return await responses.Reader.ReadAsync(ct);
                calls.Add((request.Kind, request.Call));
                if (request.Kind == "submit")
                    await responses.Writer.WriteAsync(new(request.SurfaceId, "value", request.Call, "true"u8.ToArray()), ct);
                return new(request.SurfaceId, "ack", request.Call, default);
            };
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var channel = new CompanionViewChannel(surface, async (body, stop) =>
            {
                started.TrySetResult();
                var reply = await surface.Output.Reader.ReadAsync(stop);
                return body == Link && reply == (1, "value", "true");
            });
            var service = new CompanionServiceClient(session, surface, channel).RunAsync(Page(new(key, null, 0)), Home, token);
            await input.Writer.WriteAsync("view:1:open:" + Link, token);
            await started.Task.WaitAsync(token);
            Assert.Empty(calls);
            await input.Writer.WriteAsync("1:submit:{}", token);
            await LinkedViews.ExpectAsync(surface, 1, "opened");
            await input.Writer.WriteAsync("view:2:open:" + Link, token);
            await input.Writer.WriteAsync("view:1:cancel:", token);
            await input.Writer.WriteAsync("2:submit:{}", token);
            await LinkedViews.ExpectAsync(surface, 2, "denied");
            deadline.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service);
            Assert.Equal([("open", 0), ("submit", 1), ("submit", 2), ("close", 0)], calls);
        });

    [Theory]
    [InlineData("cancel")]
    [InlineData("decline")]
    [InlineData("replace")]
    [InlineData("policy")]
    [InlineData("observe")]
    public Task LinkCannotTakeOverAfterInterruption(string reason)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            await using var trial = new LinkedViews();
            await trial.ConnectAsync();
            var session = trial.Session;
            var source = trial.Source;
            var target = await trial.RequestAsync();
            await LinkedViews.ExpectAsync(target, 1, "prepare", Parameters);
            if (reason == "replace")
            {
                session.Menu = _ => throw new IOException();
                trial.Model.ReloadMenuCommand.Execute(null);
                await Task.WhenAll(source.Disposed.Task, target.Disposed.Task).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(1, source.Disposals);
            }
            else
            {
                if (reason == "observe")
                {
                    session.Change.SetResult(session.Snapshot with { Revision = 2, LastMutationId = Guid.NewGuid() });
                    await session.ObservedAgain.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                if (reason == "cancel") trial.Send(source, "1:cancel:");
                else
                {
                    if (reason == "policy") session.Metadata = _ => throw new UnauthorizedAccessException("private");
                    trial.Send(target, reason == "decline" ? "1:no:prepare" : "1:yes:prepare");
                }
                await LinkedViews.ExpectAsync(target, 1, "abort");
                await LinkedViews.ExpectAsync(source, 1, "denied");
                Assert.Same(source.Content, trial.Model.Middle.Content);
                Assert.DoesNotContain("private", trial.Model.Notice);
            }
            Assert.Empty(session.Updates);
            Assert.False(target.Revealed);
        });
}
