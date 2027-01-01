using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using System.Net.WebSockets;
using System.Security.Authentication;
using Sunder.App.Tests.TestSupport;
using Sunder.App.ViewModels;
using Sunder.App.Views;
using Sunder.Companions;
using Sunder.Core.TestSupport;
using Sunder.Runtime.Contracts;
using Xunit;

namespace Sunder.App.Tests;

public sealed partial class RemoteHostsViewModelTests
{
    [Theory]
    [InlineData(1180)]
    [InlineData(390)]
    public Task DesktopRetriesInPlaceAndOffersOneStatusActionAboveAnOpenDialog(int width)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var clock = new ManualTimeProvider();
            var store = new Directory();
            var local = new RememberedHost("This device", new(store.First.Profile.Host, Guid.Empty), new('d', 64));
            var original = new Session(local);
            var replacement = new Session(local);
            var dials = new List<(string? Ticket, RememberedHost? Expected)>();
            await using var model = new RemoteHostsViewModel(store)
            {
                Clock = clock, InstalledDesktop = true,
                Workspace = (ticket, expected, _) =>
                {
                    dials.Add((ticket, expected));
                    return Task.FromResult<IRemoteSession?>(dials.Count switch
                    {
                        1 => original, 5 => replacement, _ => throw new IOException("private marker"),
                    });
                },
            };
            var view = new RemoteHostsView { DataContext = model };
            var window = new Window { Width = width, Height = 760, Content = view };
            window.Show();
            try
            {
                await model.OpenWorkspaceAsync("one-use");
                await model.NavigateAsync("settings");
                model.SettingsSearch = "provider";
                window.UpdateLayout();
                var modal = view.FindControl<Border>("Modal")!;
                var inner = view.FindControl<Border>("ModalContent")!;
                var compact = model.Compact;
                Assert.Equal(width == 390, compact);
                Assert.True(inner.ClipToBounds);
                Assert.Equal(new CornerRadius(compact ? 0 : 17), inner.CornerRadius);
                if (!compact)
                {
                    Assert.Equal(new CornerRadius(18), modal.CornerRadius);
                    Assert.Equal(new Rect(1, 1, modal.Bounds.Width - 2, modal.Bounds.Height - 2), inner.Bounds);
                }
                original.Change.SetException(new CompanionRequestException(CompanionMessage.Stale));
                await AsyncAssert.WaitForConditionAsync(() => dials.Count == 2);
                Assert.True(original.Disposed);
                Assert.False(model.CanReconnect || model.Choosing || model.ShowStandard);
                Assert.True(model.Reconnecting && model.ShowContent && model.OnSettings);
                Assert.Equal("Reconnecting…", model.ConnectionStatus);
                window.UpdateLayout();
                var bar = view.FindControl<Grid>("ConnectionBar")!;
                var status = Assert.Single(bar.GetVisualChildren().OfType<TextBlock>());
                Assert.True(status.IsEffectivelyVisible);
                var label = status.TranslatePoint(default, view)!.Value;
                await model.ReconnectAsync();
                Assert.Equal(2, dials.Count);
                clock.Advance(TimeSpan.FromSeconds(1));
                await AsyncAssert.WaitForConditionAsync(() => dials.Count == 3);
                clock.Advance(TimeSpan.FromSeconds(3));
                await AsyncAssert.WaitForConditionAsync(() => model.CanReconnect);
                Assert.Equal(4, dials.Count);
                Assert.False(model.Connected || model.ShowWelcome || model.Reconnecting);
                Assert.Equal("Reconnect", model.ConnectionStatus);
                Assert.DoesNotContain("private", model.Notice);
                window.UpdateLayout();
                var reconnect = view.FindControl<Button>("Reconnect")!;
                Assert.True(modal.IsEffectivelyVisible && reconnect.IsEffectivelyVisible && reconnect.IsEffectivelyEnabled);
                Assert.Same(reconnect, Assert.Single(view.GetVisualDescendants().OfType<Button>(),
                    b => Equals(b.Content, "Reconnect") && b.IsEffectivelyVisible));
                var position = reconnect.TranslatePoint(default, view)!.Value;
                Assert.False(status.IsEffectivelyVisible);
                Assert.Equal(label.X, position.X);
                Assert.Equal(compact ? 26 : 32, position.X);
                Assert.InRange(view.Bounds.Height - position.Y, 21, 45);
                Assert.Equal(compact ? 44 : 22, reconnect.Bounds.Height);
                Assert.True(reconnect.Focus(NavigationMethod.Tab));
                ManagementWindowAssert.Click(window, reconnect);
                await AsyncAssert.WaitForConditionAsync(() => model.Connected);
                window.UpdateLayout();
                Assert.True(modal.IsEffectivelyVisible && model.OnSettings);
                Assert.False(reconnect.IsEffectivelyVisible || model.ShowConnectionStatus);
                Assert.Equal("provider", model.SettingsSearch);
                Assert.Equal(5, dials.Count);
                Assert.Equal("one-use", dials[0].Ticket);
                Assert.All(dials.Skip(1), d => { Assert.Null(d.Ticket); Assert.Equal(local, d.Expected); });
                Assert.Empty(replacement.Updates);
                Assert.Empty(store.Connections);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task StoppedRuntimeLeavesOnlyReconnectBesideTheDotAndRequiresAnExplicitStartInDeviceDetails()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var local = new RememberedHost("This device", new(store.First.Profile.Host, Guid.Empty), new('d', 64));
            var first = new Session(local);
            var checks = 0;
            var starts = new List<long>();
            await using var model = new RemoteHostsViewModel(store)
            {
                InstalledDesktop = true,
                Workspace = (_, _, _) => ++checks == 1
                    ? Task.FromResult<IRemoteSession?>(first) : throw new RemoteRuntimeOfflineException(checks),
                StartRuntime = (generation, _) =>
                {
                    starts.Add(generation);
                    return Task.FromResult<IRemoteSession?>(new Session(local));
                },
            };
            var view = new RemoteHostsView { DataContext = model };
            var window = new Window { Width = 1180, Height = 760, Content = view };
            window.Show();
            try
            {
                await model.OpenWorkspaceAsync("one-use");
                first.Change.SetException(new IOException());
                await AsyncAssert.WaitForConditionAsync(() => model.CanStartRuntime);
                window.UpdateLayout();
                var bar = view.FindControl<Grid>("ConnectionBar")!;
                var reconnect = Assert.Single(bar.GetVisualDescendants().OfType<Button>());
                Assert.Equal("Reconnect", reconnect.Content);
                Assert.True(reconnect.IsEffectivelyVisible && reconnect.IsEffectivelyEnabled);
                Assert.DoesNotContain(bar.GetVisualChildren().OfType<TextBlock>(), text => text.IsEffectivelyVisible);
                Assert.DoesNotContain(view.GetVisualDescendants().OfType<Button>(),
                    b => b.IsEffectivelyVisible && b.Content is "Start Runtime" or "Stop Runtime");
                ManagementWindowAssert.Click(window, reconnect);
                await AsyncAssert.WaitForConditionAsync(() => checks == 3 && model.CanStartRuntime);
                Assert.Empty(starts);
                await model.ShowDevicesAsync();
                var picker = model.Picker!;
                Assert.False(picker.ShowDesktopActions || picker.CanStartRuntime);
                var here = Assert.Single(picker.Rows);
                Assert.Equal("Runtime stopped", here.Availability);
                await picker.ActionCommand.ExecuteAsync("start");
                Assert.Empty(starts);
                picker.InspectCommand.Execute(here);
                window.UpdateLayout();
                var start = Assert.Single(view.GetVisualDescendants().OfType<Button>(),
                    b => b.IsEffectivelyVisible && Equals(b.Content, "Start Runtime"));
                ManagementWindowAssert.Click(window, start);
                await AsyncAssert.WaitForConditionAsync(() => model.Connected);
                Assert.Equal([3L], starts);
                Assert.False(model.DevicesOpen || model.CanReconnect || model.CanStartRuntime);
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DroppedViewsWaitForTheNewAuthenticatedMenuAndFollowItsSelection(bool compact)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var first = WorkspaceSession(store);
            var active = new List<Surface>();
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                active.Add(new());
                return active[^1];
            }, new Layout()) { Compact = compact };
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            if (!compact)
            {
                await model.NavigateAsync("settings");
                await model.SelectViewAsync(Assert.Single(model.PackageSettings));
            }
            await model.Preparation;
            Assert.Equal(compact ? 1 : 6, active.Count);
            var pending = new TaskCompletionSource<IRemoteSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            store.Dial = (_, _) => pending.Task;
            first.Change.SetException(new IOException());
            await AsyncAssert.WaitForConditionAsync(() => store.Connections.Count == 2);
            Assert.True(first.Disposed && model.Reconnecting && model.ShowingPresentation);
            Assert.False(model.ShowWelcome || model.ShowStandard || model.Choosing);
            Assert.Null(model.PresentationContent);
            Assert.Equal(!compact, model.SplitBottom);
            Assert.All(active, surface => Assert.Equal(1, surface.Disposals));
            active.Clear();
            var next = MenuSession(first.Host);
            next.Snapshot = first.Snapshot with
            {
                RuntimeInstanceId = Guid.NewGuid(),
                Navigation = new(RightTop: new("studio", Home.ViewId), PrimaryViewId: Home.ViewId),
            };
            pending.SetResult(next);
            await AsyncAssert.WaitForConditionAsync(() => model.PresentationContent is not null);
            Assert.False(model.SplitBottom || model.ShowWelcome);
            Assert.True(model.Connected);
            Assert.Equal(compact ? 1 : 2, active.Count);
            Assert.All(active, surface => Assert.True(surface.Revealed));
            Assert.Equal(compact ? Home : Settings, active.Single(s => s.Content == model.PresentationContent).View);
            if (!compact) Assert.Same(active.Single(s => s.View == Home).Content, model.Right.Content);
            Assert.Empty(next.Updates);
            Assert.Equal([first.Host, first.Host], store.Connections);
        });

    [Theory]
    [InlineData("forget")]
    [InlineData("switch")]
    [InlineData("suspend")]
    [InlineData("disconnect")]
    [InlineData("dispose")]
    [InlineData("wrong-host")]
    public Task ADelayedRetryCannotReclaimAuthority(string action)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var other = new Directory().First;
            store.Saved.AddRange([store.First, other]);
            var old = store.Next = new Session(store.First);
            await using var model = new RemoteHostsViewModel(store);
            await model.RefreshAsync();
            await model.ConnectAsync(model.Profiles[0]);
            var pending = new TaskCompletionSource<IRemoteSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken dial = default;
            store.Dial = (_, stop) => { dial = stop; return pending.Task; };
            old.Change.SetException(new IOException());
            await AsyncAssert.WaitForConditionAsync(() => dial.CanBeCanceled);
            switch (action)
            {
                case "forget":
                    store.Saved.Remove(store.First);
                    await model.ProfileRemovedAsync(store.First.Profile.DeviceId.ToString("D"));
                    break;
                case "switch":
                    store.Dial = null;
                    store.Next = new Session(other);
                    await model.ShowDevicesAsync();
                    var picker = model.Picker!;
                    await picker.SelectCommand.ExecuteAsync(picker.Rows.Single(row => row.Host == other));
                    break;
                case "suspend": await model.SuspendAsync(); break;
                case "disconnect": await model.BackAsync(); break;
                case "dispose": await model.DisposeAsync(); break;
            }
            Assert.Equal(action != "wrong-host", dial.IsCancellationRequested);
            var late = new Session(action == "wrong-host" ? other : store.First);
            pending.SetResult(late);
            await AsyncAssert.WaitForConditionAsync(() => late.Disposed);
            Assert.Equal(0, late.Reads);
            Assert.False(model.CanReconnect || model.Reconnecting);
            Assert.Equal(action == "switch" ? other : null, model.Selected?.Host);
            Assert.Equal(action == "switch", model.Connected);
        });

    [Fact]
    public Task RepeatedClosuresAfterAdmissionShareOneRetryBudgetAndKeepTheProfileDraft()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var clock = new ManualTimeProvider();
            var store = new Directory();
            var host = store.First with { Profile = store.First.Profile with { Direct = "192.168.10.8" } };
            store.Saved.Add(host);
            var first = store.Next = new Session(host);
            await using var model = new RemoteHostsViewModel(store) { Clock = clock };
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            await model.NavigateAsync("profile");
            model.NameDraft = "Unsaved name";
            await model.NetworkChangedAsync(false);
            Assert.True(model.Connected);
            var attempts = new List<Session>();
            store.Dial = (target, _) =>
            {
                var session = new Session(target);
                attempts.Add(session);
                if (attempts.Count <= 3)
                    session.WaitPage = (_, _) => throw new EndOfStreamException();
                return Task.FromResult<IRemoteSession>(session);
            };
            first.Change.SetException(new IOException());
            await AsyncAssert.WaitForConditionAsync(() => attempts.Count == 1 && clock.PendingTimerCount == 1);
            clock.Advance(TimeSpan.FromSeconds(1));
            await AsyncAssert.WaitForConditionAsync(() => attempts.Count == 2 && clock.PendingTimerCount == 1);
            clock.Advance(TimeSpan.FromSeconds(3));
            await AsyncAssert.WaitForConditionAsync(() => model.CanReconnect);
            Assert.Equal(3, attempts.Count);
            Assert.Equal(0, clock.PendingTimerCount);
            Assert.True(model.OnProfile && model.ShowHome);
            Assert.Equal("Unsaved name", model.NameDraft);
            Assert.All(attempts, attempt => Assert.True(attempt.Disposed));
            await model.ReconnectAsync();
            Assert.Equal(4, attempts.Count);
            Assert.All(store.Connections, connected => Assert.Equal(host, connected));
            Assert.True(model.Connected && model.OnProfile);
            Assert.Equal("Unsaved name", model.NameDraft);
            Assert.NotEqual(model.NameDraft, model.ProfileName);
            await model.BackAsync();
            Assert.Empty(model.NameDraft);
        });

    [Fact]
    public Task AStartWithAnUnknownOutcomeOnlyChecksReadinessOnSubsequentAttempts()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var clock = new ManualTimeProvider();
            var store = new Directory();
            var local = new RememberedHost("This device", new(store.First.Profile.Host, Guid.Empty), new('d', 64));
            var starts = new List<long>();
            var dials = new List<string?>();
            await using var model = new RemoteHostsViewModel(store)
            {
                Clock = clock, InstalledDesktop = true,
                Workspace = (launch, _, _) =>
                {
                    dials.Add(launch);
                    return Task.FromResult<IRemoteSession?>(dials.Count switch
                    {
                        1 => throw new RemoteRuntimeOfflineException(41),
                        2 => throw new RemoteRuntimeOfflineException(),
                        _ => new Session(local),
                    });
                },
                StartRuntime = (generation, _) =>
                {
                    starts.Add(generation);
                    throw new IOException("lost reply");
                },
            };
            await model.OpenWorkspaceAsync("ticket");
            Assert.True(model.ShowWelcomeStart && model.CanReconnect);
            Assert.False(model.ShowDeviceAction);
            var starting = model.StartRuntimeHereAsync();
            Assert.True(model.Reconnecting);
            await model.StartRuntimeHereAsync();
            await model.ReconnectAsync();
            Assert.Single(dials);
            clock.Advance(TimeSpan.FromSeconds(1));
            await AsyncAssert.WaitForConditionAsync(() => dials.Count == 2);
            clock.Advance(TimeSpan.FromSeconds(3));
            await starting.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(model.Connected && model.ShowDeviceAction);
            Assert.False(model.CanStartRuntime || model.ShowConnectionStatus);
            Assert.Equal([41L], starts);
            Assert.Equal(["ticket", null, null], dials);
        });

    [Fact]
    public Task ReplacingAnEnrollmentOrItsKeyDuringRecoveryEndsTheOldSession()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            var original = store.Next = new Session(store.First);
            await using var model = new RemoteHostsViewModel(store);
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            var changed = new Session(store.First with { DeviceFingerprint = new('e', 64) });
            store.Dial = (_, _) => Task.FromResult<IRemoteSession>(changed);
            original.Change.SetException(new EndOfStreamException());
            await AsyncAssert.WaitForConditionAsync(() => changed.Disposed && model.Choosing);
            Assert.True(original.Disposed);
            Assert.False(model.HasWorkspace || model.CanReconnect);
            Assert.Equal(0, changed.Reads);
            Assert.Equal(2, store.Connections.Count);
            Assert.Equal(0, store.Enrollments);
        });

    [Theory]
    [InlineData("invalid-frame")]
    [InlineData("tls")]
    [InlineData("cancelled-observer")]
    [InlineData("late-rejection")]
    [InlineData("rejected-retry")]
    public Task RejectionEndsTheSessionEvenWhenAnotherObserverReportsCancellationFirst(string failure)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            var first = store.Next = new Session(store.First);
            await using var model = new RemoteHostsViewModel(store);
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            var rejected = new Session(store.First) { Rejected = true };
            store.Dial = (_, _) => Task.FromResult<IRemoteSession>(rejected);
            first.Rejected = failure == "cancelled-observer";
            if (failure == "late-rejection")
                first.OnDispose = () => { first.Rejected = true; return Task.CompletedTask; };
            first.Change.SetException(failure switch
            {
                "invalid-frame" => new InvalidDataException(),
                "tls" => new WebSocketException("upgrade", new AuthenticationException()),
                _ => new OperationCanceledException(),
            });
            await AsyncAssert.WaitForConditionAsync(() => model.Choosing && !model.Busy);
            await model.ReconnectAsync();
            Assert.False(model.CanReconnect || model.HasWorkspace || model.Connected);
            Assert.True(first.Disposed);
            Assert.Equal(failure == "rejected-retry", rejected.Disposed);
            Assert.Equal(failure == "rejected-retry" ? 2 : 1, store.Connections.Count);
            Assert.Equal(0, rejected.Reads);
            Assert.Equal(0, store.Enrollments);
        });

    [Fact]
    public Task ReturningOnlineDuringACancelledDialResumesOnceAndDisposesTheLateAdmission()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            var first = store.Next = new Session(store.First);
            await using var model = new RemoteHostsViewModel(store);
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            var pending = new TaskCompletionSource<IRemoteSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            var late = new Session(store.First);
            var current = new Session(store.First);
            CancellationToken dial = default;
            store.Dial = (_, token) =>
            {
                if (dial.CanBeCanceled) return Task.FromResult<IRemoteSession>(current);
                dial = token;
                return pending.Task;
            };
            first.Change.SetException(new IOException());
            await AsyncAssert.WaitForConditionAsync(() => dial.CanBeCanceled);
            await model.NetworkChangedAsync(false);
            await model.NetworkChangedAsync(true);
            Assert.True(dial.IsCancellationRequested && model.Reconnecting);
            Assert.Equal(2, store.Connections.Count);
            pending.SetResult(late);
            await AsyncAssert.WaitForConditionAsync(() => model.Connected);
            Assert.True(late.Disposed);
            Assert.Equal(0, late.Reads);
            Assert.Equal(1, current.Reads);
            Assert.Equal(3, store.Connections.Count);
            Assert.False(model.ShowConnectionStatus);
        });

    private sealed class Frame : IDisposable
    {
        internal int Releases;
        public void Dispose() => Releases++;
    }

    private sealed class Draft(Surface source) : ICompanionDraft
    {
        internal int Releases;
        internal int Restores;
        public void Restore(ICompanionSurface replacement)
        {
            var target = Assert.IsType<Surface>(replacement);
            Assert.Equal(1, source.Disposals);
            Assert.NotSame(source, target);
            Assert.Equal(source.View, target.View);
            Assert.False(target.Revealing.Task.IsCompleted);
            Assert.Equal(0, Releases);
            Restores++;
        }
        public void Dispose() => Releases++;
    }

    [Theory]
    [InlineData("ready")]
    [InlineData("text-only")]
    [InlineData("projection")]
    [InlineData("revoked")]
    [InlineData("other-runtime")]
    [InlineData("generation")]
    [InlineData("move")]
    [InlineData("reselected")]
    [InlineData("different-mutation")]
    [InlineData("package-operation")]
    [InlineData("interrupted-edit")]
    [InlineData("resize")]
    [InlineData("popup")]
    [InlineData("dispose")]
    [InlineData("paired")]
    [InlineData("private")]
    public Task OnlyVisibleLocalPanesCanKeepAnImageOrDraftForAnAuthorizedReplacement(string scenario)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var paired = scenario == "paired";
            var local = new RememberedHost("This device", new(store.First.Profile.Host, Guid.Empty), new('d', 64));
            var first = WorkspaceSession(store, paired ? null : local);
            var held = new List<Frame>();
            var drafts = new List<Draft>();
            var original = new List<Surface>();
            var reveal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var input = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = new TaskCompletionSource<IRemoteSession?>(TaskCreationOptions.RunContinuationsAsynchronously);
            ICompanionSurface Create()
            {
                if (first.Disposed) return new Surface { Reveal = reveal, InputReady = input };
                var surface = new Surface();
                if (scenario != "text-only") surface.Capture = () => { held.Add(new()); return held[^1]; };
                surface.Draft = () => { drafts.Add(new(surface)); return drafts[^1]; };
                original.Add(surface);
                return surface;
            }
            await using var model = new RemoteHostsViewModel(store, Create, new Layout())
            {
                InstalledDesktop = !paired,
                Workspace = (launch, _, _) => launch is null ? pending.Task : Task.FromResult<IRemoteSession?>(first),
            };
            if (paired)
            {
                await model.RefreshAsync();
                await model.ConnectAsync(Assert.Single(model.Profiles));
                store.Dial = async (_, _) => (await pending.Task)!;
            }
            else await model.OpenWorkspaceAsync("one-use");
            if (scenario == "private")
            {
                await model.NavigateAsync("settings");
                await model.SelectViewAsync(Assert.Single(model.PackageSettings));
            }
            await model.Preparation;
            Assert.Equal(scenario == "private" ? 6 : 5, original.Count);
            Assert.All(original, surface => Assert.True(surface.Revealed));
            Task? edit = null;
            if (scenario == "interrupted-edit")
            {
                edit = model.FocusAsync(model.Views.First(row => !row.Primary));
                await first.FirstUpdate.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(model.Editing);
            }
            first.Change.SetException(new IOException());
            await AsyncAssert.WaitForConditionAsync(() => first.Disposed && model.Reconnecting);
            if (edit is not null)
            {
                first.Receipt.SetException(new IOException());
                await edit;
            }
            Assert.All(original, surface => Assert.Equal(1, surface.Disposals));
            Assert.Equal(scenario is "paired" or "private" or "interrupted-edit" ? 0 : 5, drafts.Count);
            Assert.Equal(scenario == "text-only" ? 0 : drafts.Count, held.Count);
            Assert.All(held, image => Assert.Equal(0, image.Releases));
            Assert.All(drafts, draft => Assert.Equal(0, draft.Restores));
            var next = WorkspaceSession(store, first.Host);
            next.Snapshot = first.Snapshot with { SequenceId = first.Snapshot.SequenceId + 1 };
            switch (scenario)
            {
                case "other-runtime": next.Snapshot = first.Snapshot with { RuntimeInstanceId = Guid.NewGuid() }; break;
                case "projection":
                    next.Metadata = request => first.Metadata!(request) with { ProjectionIdentity = new('e', 64) };
                    break;
                case "revoked":
                    next.Metadata = request => request.ProjectionIdentity is not null
                        ? throw new UnauthorizedAccessException() : first.Metadata!(request);
                    break;
                case "generation":
                    var read = next.ReadPage!;
                    next.ReadPage = async page => (await read(page)) with { SessionGeneration = 2 };
                    break;
                case "move":
                    var nav = first.Snapshot.Navigation;
                    next.Snapshot = first.Snapshot with { Navigation = nav with { LeftTop = nav.RightTop, RightTop = nav.LeftTop } };
                    break;
                case "reselected":
                    next.Snapshot = first.Snapshot with { Revision = first.Snapshot.Revision + 2, LastMutationId = Guid.NewGuid() };
                    break;
                case "different-mutation":
                    next.Snapshot = first.Snapshot with { LastMutationId = Guid.NewGuid() };
                    break;
                case "package-operation":
                    var pageRead = next.ReadPage!;
                    next.ReadPage = async page => (await pageRead(page)) with { PackageOperationActive = true };
                    break;
                case "resize": model.Compact = true; break;
                case "popup": await model.ShowDevicesAsync(); break;
                case "dispose": await model.DisposeAsync(); break;
            }
            pending.SetResult(next);
            await AsyncAssert.WaitForConditionAsync(() => model.Connected || next.Disposed);
            Assert.Equal(scenario == "dispose", next.Disposed);
            await AsyncAssert.WaitForConditionAsync(() => drafts.All(draft => draft.Releases == 1));
            Assert.All(drafts, draft => Assert.Equal(scenario is "ready" or "text-only" ? 1 : 0, draft.Restores));
            Assert.All(held, image => Assert.Equal(scenario == "ready" ? 0 : 1, image.Releases));
            reveal.SetResult();
            if (scenario == "ready")
            {
                await AsyncAssert.WaitForConditionAsync(() => model.Middle.Content is not null);
                Assert.All(held, image => Assert.Equal(0, image.Releases));
                input.SetResult();
                await AsyncAssert.WaitForConditionAsync(() => held.All(frame => frame.Releases == 1));
            }
            await model.DisposeAsync();
            Assert.All(held, image => Assert.Equal(1, image.Releases));
            Assert.All(drafts, draft => Assert.Equal(1, draft.Releases));
            Assert.All(original, surface => Assert.Equal(1, surface.Disposals));
        });
}
