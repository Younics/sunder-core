using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Sunder.App.Features.Shell.Lifecycle;
using Sunder.App.Features.Shell.State;
using Sunder.App.Models;
using Sunder.App.Services;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Abstractions;
using Xunit;
using static Sunder.App.Tests.TestSupport.AsyncAssert;
using static Sunder.App.Tests.TestSupport.TestPaths;

namespace Sunder.App.Tests;

public sealed partial class MainWindowViewModelShellViewTests
{
    private static readonly RuntimeShellView Chat = new("agent", "agent.chat");
    private static readonly RuntimeShellView Workspaces = new("agent", "agent.workspaces");
    private static readonly RuntimeShellView Subsessions = new("agent", "agent.subsessions");

    [Fact]
    public Task DesktopManagement_WaitsForExplicitViewsAndKeepsWorkspaceAndNativeSelectionsIndependent()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var root = CreateTempDirectory();
        using var store = new ShellStateService(Path.Combine(root, "shell-state.json"));
        var views = FiveRegionViews();
        store.Save(FiveRegionState(views));
        var state = store.Load();
        ShellStateSnapshotFactory.BeginDesktopManagement(state);
        var installed = ShellStateSnapshotFactory.Clone(state);
        ShellStateNormalizer.Normalize(installed, views, ShellNormalizationPolicy.AuthoritativeRuntimeSnapshot);
        ShellStateSnapshotFactory.ApplyPackageLayout(installed, state);

        var runtime = new NavigationRuntime();
        runtime.Publish(new(Middle: new("agent", "view.Middle")));
        var dispatcher = AvaloniaUiDispatcher.Instance;
        var session = runtime.Connect(dispatcher, shareSelection: false);
        await session.ReadInitialAsync(default);
        Assert.Null(session.Selection);
        await using var events = new RuntimeEventSubscriptionService(runtime, new DeveloperLogService());
        var host = CreateRegisteredPackageViewHostService(dispatcher, views.Select(v => (v.PackageId, v.ViewId)).ToArray());
        DisposablePackageView.ResetCreatedCount();
        await using var harness = CreateHarness(root, runtime, host, host, deferInitialHostedViews: true,
            uiDispatcher: dispatcher, initialState: state, initialViews: views, connections: runtime.Connections);
        var shell = harness.ViewModel;
        shell.ConnectNavigation(events, session);
        await shell.ActivateDeferredInitialHostedViewsAsync();
        shell.CompleteInitialReveal();
        await WaitForConditionAsync(() => runtime.Disposals >= 2);
        Assert.Equal(0, DisposablePackageView.CreatedCount);
        Assert.DoesNotContain(shell.ListHotbarViews(), view => view.IsOpen);

        Assert.True(await shell.OpenPackageViewPanelAsync("view.LeftTop"));
        Assert.Equal(1, DisposablePackageView.CreatedCount);
        runtime.Publish(new(RightTop: new("agent", "view.RightTop")));
        session.Invalidate();
        await WaitForConditionAsync(() => runtime.Disposals >= 3);
        Assert.Empty(runtime.Writes);
        Assert.Equal("view.LeftTop", shell.LeftTopPanel.ActiveViewId);
        Assert.Null(shell.RightTopPanel.ActiveViewId);
        Assert.Equal(1, DisposablePackageView.CreatedCount);
        state.ViewOrder["view.Middle"] = 7;
        await shell.FlushShellStateAsync();
        var saved = store.Load();
        Assert.False(saved.IsDesktopManagement);
        Assert.Equal("view.Middle", saved.SelectedMiddleViewId);
        Assert.Equal(7, saved.ViewOrder["view.Middle"]);
        Assert.Null(state.SelectedMiddleViewId);
        state.ViewPackageIds["view.Middle"] = "replacement";
        await shell.FlushShellStateAsync();
        Assert.Null(store.Load().SelectedMiddleViewId);

        runtime.ReplaceInstance();
        session.Invalidate();
        await WaitForConditionAsync(() => !session.IsCurrent);
        Assert.False(await shell.OpenPackageViewPanelAsync("view.Middle"));
    });

    [Fact]
    public Task SharedSelection_OpensRegisteredViewsOnlyAndPreservesUnavailablePanelsOnLocalEdits()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var runtime = new NavigationRuntime();
        var foreign = new RuntimeShellView("another", Workspaces.ViewId);
        var unavailable = new RuntimeShellView("missing", "other");
        runtime.Publish(new(Middle: Chat, LeftTop: Subsessions, RightTop: foreign, LeftBottom: unavailable,
            PrimaryViewId: Subsessions.ViewId));
        await using var events = new RuntimeEventSubscriptionService(runtime, new DeveloperLogService());
        var dispatcher = AvaloniaUiDispatcher.Instance;
        var host = CreateRegisteredPackageViewHostService(dispatcher,
            ("agent", Chat.ViewId), ("agent", Workspaces.ViewId), ("agent", Subsessions.ViewId));
        await using var harness = CreateHarness(CreateTempDirectory(), runtime, host, host,
            uiDispatcher: dispatcher, connections: runtime.Connections);
        var shell = harness.ViewModel;
        var chat = shell.MiddlePanel.HostedView;
        var session = runtime.Connect(dispatcher);
        shell.ConnectNavigation(events, session);
        await WaitForConditionAsync(() => shell.LeftTopPanel.HostedView is not null);
        Assert.Equal(Subsessions.ViewId, shell.LeftTopPanel.ActiveViewId);
        Assert.Same(chat, shell.MiddlePanel.HostedView);
        Assert.Null(shell.RightTopPanel.ActiveViewId);
        Assert.Null(shell.LeftBottomPanel.ActiveViewId);
        Assert.True(shell.IsViewInHotbar(Subsessions.ViewId));
        Assert.Equal(333, shell.LeftPanelWidth);
        Assert.Equal(444, shell.RightPanelWidth);
        shell.CommitLayoutState();
        await shell.FlushShellStateAsync();
        Assert.Empty(runtime.Writes);

        Assert.True(shell.ClosePackageViewPanel(Chat.ViewId));
        await WaitForConditionAsync(() => runtime.Current.Revision == 2);
        var edit = Assert.Single(runtime.Writes);
        Assert.Equal(1, edit.ExpectedRevision);
        Assert.Equal(new RuntimeShellNavigation(ClosedMiddle: Chat, LeftTop: Subsessions, RightTop: foreign,
            LeftBottom: unavailable, PrimaryViewId: Subsessions.ViewId), edit.Navigation);

        runtime.Publish(new(Middle: Chat, RightTop: Workspaces, PrimaryViewId: Chat.ViewId));
        session.Invalidate();
        await WaitForConditionAsync(() => shell.RightTopPanel.HostedView is not null && shell.MiddlePanel.HostedView is not null);
        Assert.Null(shell.LeftTopPanel.ActiveViewId);
        Assert.Equal(Workspaces.ViewId, shell.RightTopPanel.ActiveViewId);
        Assert.Single(runtime.Writes);
        Assert.True(await shell.OpenPackageViewPanelAsync(Subsessions.ViewId));
        await WaitForConditionAsync(() => runtime.Current.Revision == 4);
        Assert.Equal(Subsessions.ViewId, runtime.Current.Navigation.PrimaryViewId);
        Assert.Equal(2, runtime.Writes.Count);
    });

    [Fact]
    public Task SharedSelection_RemoteCloseCancelsAStagedLocalViewBeforeItCanPublish()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var runtime = new NavigationRuntime();
        runtime.Publish(new(Middle: Chat, RightTop: Workspaces));
        var dispatcher = AvaloniaUiDispatcher.Instance;
        var registry = new AppPackageViewRegistry();
        var probe = new PreparedNavigationProbe();
        var services = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        registry.RegisterPackageView<DisposablePackageView>("agent", new PackageViewRegistration(Chat.ViewId, "Chat"), services);
        registry.RegisterPackageView<DisposablePackageView>("agent", new PackageViewRegistration(Workspaces.ViewId, "Workspaces"), services);
        registry.RegisterPackageView<PreparedNavigationPackageView>("agent", new PackageViewRegistration(Subsessions.ViewId, "Subsessions"), services);
        var host = TestAppPackageHost.Create(registry, [], [services], [], sessionFolder: null, uiDispatcher: dispatcher);
        await using var events = new RuntimeEventSubscriptionService(runtime, new DeveloperLogService());
        await using var harness = CreateHarness(CreateTempDirectory(), runtime, host, host,
            uiDispatcher: dispatcher, initialRightTopViewId: Workspaces.ViewId, connections: runtime.Connections);
        var session = runtime.Connect(dispatcher);
        await session.ReadInitialAsync(default);
        var shell = harness.ViewModel;
        shell.ConnectNavigation(events, session);
        var opening = shell.OpenPackageViewPanelAsync(Subsessions.ViewId).AsTask();
        await probe.PreparationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(shell.RightTopPanel.IsDockStaged);
        Assert.Empty(runtime.Writes);

        runtime.Publish(new(Middle: Chat));
        session.Invalidate();
        await probe.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(await opening.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(["prepare", "cancelled"], probe.Events);
        Assert.False(shell.RightTopPanel.IsDockStaged);
        Assert.Null(shell.RightTopPanel.HostedView);
        Assert.Equal(0, harness.StagingSurface.TransitionLeaseCount);
        Assert.Empty(runtime.Writes);
    });

    [Fact]
    public async Task SharedSelection_ReconnectToAnOlderHostStaysLocalUntilNegotiatedAndRetiresReplacedRuntime()
    {
        var runtime = new NavigationRuntime
        {
            BeforeRead = () => throw new RuntimeProtocolException("Selection is unsupported.")
        };
        using var session = runtime.Connect();
        await session.ReadInitialAsync(default);
        var local = new RuntimeShellNavigation(Middle: Chat);
        session.Start(() => local, selection => Volatile.Write(ref local, selection));
        await WaitForConditionAsync(() => runtime.Disposals >= 2);
        session.LocalSelectionChanged(local with { RightTop = Workspaces });
        Assert.Null(session.Selection);
        runtime.Publish(new(LeftTop: Subsessions));
        runtime.BeforeRead = null;
        session.Invalidate();
        await WaitForConditionAsync(() => runtime.Disposals >= 3);
        Assert.Equal(runtime.Current.Navigation, Volatile.Read(ref local));
        runtime.ReplaceInstance();
        session.Invalidate();
        await WaitForConditionAsync(() => !session.IsCurrent);
        Assert.Null(session.Selection);
        session.LocalSelectionChanged(new(Middle: Chat));
        Assert.Empty(runtime.Writes);
        Assert.Equal(Subsessions, Volatile.Read(ref local).LeftTop);
    }

    [Fact]
    public async Task SharedSelection_TwoDevicesConvergeWithoutPublishingStartupOrMirroringReads()
    {
        var runtime = new NavigationRuntime();
        using var first = runtime.Connect();
        using var second = runtime.Connect();
        await first.ReadInitialAsync(default);
        await second.ReadInitialAsync(default);
        var desktop = new RuntimeShellNavigation(Middle: Chat);
        var mobile = new RuntimeShellNavigation();
        first.Start(() => desktop, value => Volatile.Write(ref desktop, value with { PrimaryViewId = null }));
        second.Start(() => mobile, value => Volatile.Write(ref mobile, value with { PrimaryViewId = null }));
        await WaitForConditionAsync(() => runtime.Disposals >= 4);
        Assert.Empty(runtime.Writes);
        desktop = desktop with { RightTop = Workspaces };
        first.LocalSelectionChanged(desktop);
        await WaitForConditionAsync(() => runtime.Current.Revision == 1);
        second.Invalidate();
        await WaitForConditionAsync(() => Volatile.Read(ref mobile) == desktop && runtime.Disposals >= 6);
        Assert.Equal(Workspaces.ViewId, runtime.Current.Navigation.PrimaryViewId);
        mobile = mobile with { Middle = null, ClosedMiddle = Chat };
        second.LocalSelectionChanged(mobile);
        await WaitForConditionAsync(() => runtime.Current.Revision == 2);
        first.Invalidate();
        await WaitForConditionAsync(() => Volatile.Read(ref desktop) == mobile);
        Assert.Equal([0L, 1L], runtime.Writes.Select(item => item.ExpectedRevision));
        Assert.Equal(Workspaces.ViewId, runtime.Current.Navigation.PrimaryViewId);
    }

    [Fact]
    public async Task SharedSelection_RotatedCredentialRequiresReadBeforeAnotherEditCanBeSent()
    {
        var runtime = new NavigationRuntime();
        runtime.Publish(new(Middle: Chat));
        var credential = "first";
        var connections = new RuntimeConnectionState(AppStartupOptions.DefaultRuntimeUrl,
            url => new(url, Volatile.Read(ref credential)));
        using var session = new ShellNavigationSession(connections, connections.CurrentSession, runtime.Current.RuntimeInstanceId,
            runtime, new ImmediateUiDispatcher());
        await session.ReadInitialAsync(default);
        var restored = new TaskCompletionSource<RuntimeShellNavigation>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Start(() => new(Middle: Chat), selection => restored.TrySetResult(selection));
        await WaitForConditionAsync(() => runtime.Disposals >= 2);
        Volatile.Write(ref credential, "second");
        session.LocalSelectionChanged(new(RightTop: Workspaces));
        Assert.Equal(runtime.Current.Navigation, await restored.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(runtime.Writes);
        await WaitForConditionAsync(() => runtime.Disposals >= 4);
        session.LocalSelectionChanged(new(LeftTop: Subsessions));
        await WaitForConditionAsync(() => runtime.Current.Revision == 2);
        Assert.Equal(Subsessions, Assert.Single(runtime.Writes).Navigation.LeftTop);
    }

    [Fact]
    public void SharedSelection_CatalogReplacementNeverStabilizesAReassignedViewId()
    {
        var state = new ShellState();
        var saved = new RuntimeShellNavigation(Middle: Chat, LeftBottom: Subsessions);
        var presenter = new ShellPackageLifecyclePresenter(new ShellCompositionService(), new Dictionary<string, ShellPackageView>(),
            state, [], [], _ => { }, (_, _) => { }, () => { });
        var original = CreateActiveAgentPackage();
        var reassigned = CreateActiveToolsPackage() with
        {
            Views = [new PackageViewDescriptor(Chat.ViewId, "tools", "Different owner", null, "middle")]
        };
        var initial = presenter.PrepareLifecycleChanges([original], prepareNavigation: _ => saved);
        Assert.Equal(RailPlacement.LeftBottom, initial.Snapshot.State.ViewPlacements[Subsessions.ViewId]);
        Assert.Contains(Chat.ViewId, initial.SelectedViewIds);
        presenter.CommitPreparedLifecycleChanges(initial, initial.SelectedViewIds);
        var removed = presenter.PrepareLifecycleChanges([reassigned], prepareNavigation: _ => saved);
        Assert.Empty(removed.SelectedViewIds);
        Assert.Null(removed.Snapshot.State.SelectedMiddleViewId);
        presenter.CommitPreparedLifecycleChanges(removed, removed.SelectedViewIds);
        var restored = presenter.PrepareLifecycleChanges([original], prepareNavigation: _ => saved);
        Assert.Contains(Chat.ViewId, restored.SelectedViewIds);
        Assert.Contains(Subsessions.ViewId, restored.SelectedViewIds);
    }

    [Fact]
    public async Task SharedSelection_SerializesRapidClicksIncludingRevertingAnUnacknowledgedEdit()
    {
        var runtime = new NavigationRuntime();
        var first = new RuntimeShellNavigation(Middle: Chat, PrimaryViewId: Chat.ViewId);
        runtime.Publish(first);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.BeforeWrite = () => held.Task;
        using var session = runtime.Connect();
        await session.ReadInitialAsync(default);
        var local = new RuntimeShellNavigation(Middle: Chat);
        session.Start(() => local, value => local = value);
        session.LocalSelectionChanged(local with { RightTop = Workspaces });
        await WaitForConditionAsync(() => runtime.Writes.Count == 1);
        session.LocalSelectionChanged(local with { RightTop = Subsessions });
        session.LocalSelectionChanged(local);
        session.Invalidate();
        held.SetResult();
        await WaitForConditionAsync(() => runtime.Current.Revision == 3);
        Assert.Equal(first, runtime.Current.Navigation);
        Assert.Equal([1L, 2L], runtime.Writes.Select(w => w.ExpectedRevision));
        Assert.Equal(2, runtime.Writes.Select(w => w.MutationId).Distinct().Count());
        Assert.Equal(Workspaces.ViewId, runtime.Writes.First().Navigation.PrimaryViewId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedSelection_ReconcilesConflictOrLostReplyWithoutReplayingQueuedEdits(bool conflict)
    {
        var runtime = new NavigationRuntime();
        var first = new RuntimeShellNavigation(Middle: Chat);
        runtime.Publish(first);
        using var session = runtime.Connect();
        await session.ReadInitialAsync(default);
        var applied = new TaskCompletionSource<RuntimeShellNavigation>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Start(() => first, selection => applied.TrySetResult(selection));
        var acceptedElsewhere = new RuntimeShellNavigation(ClosedMiddle: Chat);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.BeforeWrite = () => held.Task;
        runtime.LoseReply = !conflict;
        session.LocalSelectionChanged(first with { RightTop = Workspaces });
        await WaitForConditionAsync(() => runtime.Writes.Count == 1);
        session.LocalSelectionChanged(first with { RightTop = Subsessions });
        if (conflict) runtime.Publish(acceptedElsewhere);
        var readAttempts = 0;
        runtime.BeforeRead = () => Interlocked.Increment(ref readAttempts) == 1
            ? throw new IOException("Still disconnected after the write.")
            : Task.CompletedTask;
        held.SetResult();
        var result = await applied.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, Volatile.Read(ref readAttempts));
        Assert.Equal(conflict ? acceptedElsewhere : runtime.Writes.First().Navigation, result);
        Assert.Single(runtime.Writes);
        Assert.Equal(2, runtime.Current.Revision);
    }

    [Fact]
    public async Task SharedSelection_CannotApplyOrSendFromRetiredSessionEvenAfterReturningToSameHost()
    {
        var runtime = new NavigationRuntime();
        runtime.Publish(new(Middle: Chat));
        using var session = runtime.Connect();
        await session.ReadInitialAsync(default);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.BeforeRead = () => { started.TrySetResult(); return release.Task; };
        runtime.Publish(new(RightTop: Workspaces));
        var applied = 0;
        session.Start(() => new(Middle: Chat), _ => Interlocked.Increment(ref applied));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var initial = runtime.Connections.RuntimeUrl;
        runtime.Connections.RuntimeUrl = new Uri("https://other.test/");
        runtime.Connections.RuntimeUrl = initial;
        release.SetResult();
        session.LocalSelectionChanged(new(LeftBottom: Subsessions));
        session.Invalidate();
        await WaitForConditionAsync(() => runtime.Disposals == 2);
        Assert.False(session.IsCurrent);
        Assert.Null(session.Selection);
        Assert.Empty(runtime.Writes);
        Assert.Equal(0, Volatile.Read(ref applied));
    }

    [Fact]
    public void SharedSelection_RemoteCatalogDoesNotOverwriteTheLocalLayoutOnDisk()
    {
        var root = CreateTempDirectory();
        try
        {
            using var service = new ShellStateService(Path.Combine(root, "shell-state.json"));
            service.Save(new() { SelectedMiddleViewId = Chat.ViewId, ViewPackageIds = { [Chat.ViewId] = Chat.PackageId } });
            var remote = service.Load();
            ShellStateSnapshotFactory.ApplyPackageLayout(new() { IsRemoteProjection = true }, remote);
            remote.ViewPackageIds[Subsessions.ViewId] = Subsessions.PackageId;
            remote.SelectedRightTopViewId = Subsessions.ViewId;
            remote.LeftPanelWidth = 420;
            service.Flush(remote);
            var local = service.Load();
            Assert.Equal(Chat.ViewId, local.SelectedMiddleViewId);
            Assert.Null(local.SelectedRightTopViewId);
            Assert.DoesNotContain(Subsessions.ViewId, local.ViewPackageIds.Keys);
            Assert.Equal(420, local.LeftPanelWidth);
            Assert.Equal(Subsessions.ViewId, remote.SelectedRightTopViewId);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class NavigationRuntime : IRuntimeApiClientFactory, IRuntimeShellNavigationClient
    {
        private RuntimeShellNavigationSnapshot _current = new(Guid.NewGuid(), 0, 0, null, new());
        private int _disposed;
        public int Disposals => Volatile.Read(ref _disposed);
        public RuntimeShellNavigationSnapshot Current => Volatile.Read(ref _current);
        public RuntimeConnectionState Connections { get; } = new(AppStartupOptions.DefaultRuntimeUrl, url => new(url, "test"));
        public ConcurrentQueue<RuntimeShellNavigationUpdate> Writes { get; } = new();
        public Func<Task>? BeforeRead { get; set; }
        public Func<Task>? BeforeWrite { get; set; }
        public bool LoseReply { get; set; }

        public ShellNavigationSession Connect(IUiDispatcher? dispatcher = null, bool shareSelection = true) =>
            new(Connections, Connections.CurrentSession, Current.RuntimeInstanceId, this, dispatcher ?? new ImmediateUiDispatcher(), shareSelection);

        public TClient CreateClient<TClient>() where TClient : class, IRuntimeClient =>
            this as TClient ?? throw new InvalidOperationException("Unexpected Runtime request.");

        public void Publish(RuntimeShellNavigation navigation, Guid? mutationId = null)
        {
            var prior = Current;
            Volatile.Write(ref _current, new(prior.RuntimeInstanceId, prior.SequenceId + 2, prior.Revision + 1,
                mutationId ?? Guid.NewGuid(), navigation));
        }

        public void ReplaceInstance() =>
            Volatile.Write(ref _current, new(Guid.NewGuid(), 1, 1, Guid.NewGuid(), new(Middle: Chat)));

        public async Task<RuntimeShellNavigationSnapshot> ReadAsync(Func<RuntimeConnectionInfo> expected, CancellationToken token)
        {
            _ = expected();
            if (BeforeRead is not null) await BeforeRead().WaitAsync(token);
            return Current;
        }

        public async Task<RuntimeShellNavigationCommit> UpdateAsync(RuntimeShellNavigationUpdate update,
            Func<RuntimeConnectionInfo> expected, CancellationToken token)
        {
            _ = expected();
            Writes.Enqueue(update);
            if (BeforeWrite is not null) await BeforeWrite().WaitAsync(token);
            if (update.ExpectedRevision != Current.Revision || update.RuntimeInstanceId != Current.RuntimeInstanceId)
                throw new RuntimeClientException(HttpStatusCode.Conflict, "A different device committed first.");
            Publish(update.Navigation, update.MutationId);
            if (LoseReply) throw new IOException("Response lost after commit.");
            return new(update.MutationId, Current.Revision, Current);
        }

        public void Dispose() => Interlocked.Increment(ref _disposed);
    }
}
