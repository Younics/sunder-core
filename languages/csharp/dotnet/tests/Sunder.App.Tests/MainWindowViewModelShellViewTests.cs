using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Microsoft.Extensions.DependencyInjection;
using Sunder.App.Features.Shell.Layout;
using Sunder.App.Features.Shell.Lifecycle;
using Sunder.App.Features.Shell.Menus;
using Sunder.App.Features.Shell.Panels;
using Sunder.App.Features.Shell.State;
using Sunder.App.Models;
using Sunder.App.Services;
using Sunder.App.Tests.TestSupport;
using Sunder.App.ViewModels;
using Sunder.App.Views;
using Sunder.App.Views.Controls;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Avalonia;
using Sunder.Sdk.Notifications;
using Sunder.Sdk.Rpc;
using Xunit;
using static Sunder.App.Tests.TestSupport.AsyncAssert;
using static Sunder.App.Tests.TestSupport.TestPaths;

namespace Sunder.App.Tests;

[Collection(HeadlessAppCollection.Name)]
public sealed partial class MainWindowViewModelShellViewTests
{
    [Fact]
    public async Task InitialHostedViewNavigation_CompletesBeforeRevealAndShellPersistence()
    {
        var rootPath = CreateTempDirectory();
        var probe = new InitialNavigationProbe();
        var packageViewHostService = CreateNavigationPackageViewHostService(probe);
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService,
            deferInitialHostedViews: true,
            uiDispatcher: new ImmediateUiDispatcher()
        );
        var releaseNavigation = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        probe.NavigateAsync = async (context, cancellationToken) =>
        {
            probe.Context = context;
            probe.Started.SetResult();
            await releaseNavigation.Task.WaitAsync(cancellationToken);
        };
        var attachmentObserved = false;

        var activation = harness.ViewModel.ActivateDeferredInitialHostedViewsAsync(() =>
        {
            attachmentObserved = harness.ViewModel.MiddlePanel.HostedView is not null;
            return Task.CompletedTask;
        });
        await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(attachmentObserved);
        Assert.True(probe.NavigationObservedWarmup);
        Assert.False(activation.IsCompleted);
        Assert.False(File.Exists(harness.StatePath));
        Assert.Equal("agent.chat", probe.Context?.ViewId);
        Assert.Empty(
            probe.Context?.Parameters
                ?? throw new InvalidOperationException("Navigation context was not captured.")
        );

        releaseNavigation.SetResult();
        await activation;
        Assert.False(File.Exists(harness.StatePath));

        harness.ViewModel.CompleteInitialReveal();
        await WaitForConditionAsync(() => File.Exists(harness.StatePath));
    }

    [Fact]
    public async Task InitialHostedViewNavigation_PropagatesStartupCancellationBeforeReveal()
    {
        var rootPath = CreateTempDirectory();
        var probe = new InitialNavigationProbe();
        var packageViewHostService = CreateNavigationPackageViewHostService(probe);
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService,
            deferInitialHostedViews: true,
            uiDispatcher: new ImmediateUiDispatcher()
        );
        var navigationCancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        probe.NavigateAsync = async (_, cancellationToken) =>
        {
            probe.Started.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                navigationCancelled.SetResult();
                throw;
            }
        };
        using var cancellation = new CancellationTokenSource();

        var activation = harness.ViewModel.ActivateDeferredInitialHostedViewsAsync(
            cancellationToken: cancellation.Token
        );
        await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activation);
        await navigationCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(File.Exists(harness.StatePath));
    }

    [Fact]
    public async Task ReleasedBoundaryIsEvictedAndMissingViewCannotReplaceAnotherPanesWorkingSelection()
    {
        var host = CreateRegisteredPackageViewHostService(("agent", "agent.chat"), ("agent", "agent.workspaces"));
        using var harness = CreateHarness(CreateTempDirectory(), new ThrowingRuntimeApiClientFactory(), host, host);
        var shell = harness.ViewModel;
        Assert.True(await shell.OpenPackageViewPanelAsync("agent.chat"));
        Assert.True(await shell.OpenPackageViewPanelAsync("agent.workspaces"));
        var chat = Assert.IsType<HostedPackageViewBoundary>(shell.MiddlePanel.HostedView);
        var workspaces = Assert.IsType<HostedPackageViewBoundary>(shell.RightTopPanel.HostedView);
        workspaces.Release();
        Assert.Null(shell.RightTopPanel.GetRetainedView("agent.workspaces"));
        Assert.True(shell.RightTopPanel.ShowFallbackLines);
        Assert.Contains("unavailable", shell.RightTopPanel.Summary);
        Assert.True(await shell.OpenPackageViewPanelAsync("agent.workspaces"));
        var replacement = Assert.IsType<HostedPackageViewBoundary>(shell.RightTopPanel.HostedView);
        Assert.NotSame(workspaces, replacement);
        Assert.Same(replacement.HostedView, Assert.Single(replacement.Children));
        Assert.False(await shell.OpenPackageViewPanelAsync("agent.subsessions"));
        shell.MovePackageView("agent.subsessions", RailPlacement.Middle, 0);
        Assert.Equal("agent.chat", shell.MiddlePanel.ActiveViewId);
        Assert.Equal("agent.workspaces", shell.RightTopPanel.ActiveViewId);
        Assert.Same(replacement, shell.RightTopPanel.HostedView);
        Assert.Same(chat, shell.MiddlePanel.HostedView);
        Assert.Same(chat.HostedView, Assert.Single(chat.Children));
    }

    [Fact]
    public async Task OpenPackageViewPanelAsync_AddsHiddenViewToHotbarAndOpensPanel()
    {
        using var harness = CreateHarness();

        Assert.False(harness.ViewModel.IsViewInHotbar("agent.subsessions"));

        var opened = await harness.ViewModel.OpenPackageViewPanelAsync(
            "agent.subsessions",
            new Dictionary<string, string?> { ["sessionId"] = Guid.NewGuid().ToString("N") }
        );

        Assert.True(opened);
        Assert.True(harness.ViewModel.IsViewInHotbar("agent.subsessions"));
        Assert.True(harness.ViewModel.HasRightTopPanelContent);
        Assert.Contains(
            harness.ViewModel.ListHotbarViews(),
            view => view.ViewId == "agent.subsessions" && view.IsOpen
        );
    }

    [Fact]
    public async Task PreparedNavigation_KeepsSourcePresentedUntilCandidateIsReady()
    {
        var rootPath = CreateTempDirectory();
        var probe = new PreparedNavigationProbe();
        var registry = new AppPackageViewRegistry();
        var serviceProvider = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        registry.RegisterPackageView<DisposablePackageView>(
            "agent",
            new PackageViewRegistration("agent.chat", "Chat"),
            serviceProvider);
        registry.RegisterPackageView<DisposablePackageView>(
            "agent",
            new PackageViewRegistration("agent.workspaces", "Workspaces"),
            serviceProvider);
        registry.RegisterPackageView<PreparedNavigationPackageView>(
            "agent",
            new PackageViewRegistration("agent.subsessions", "Subsessions"),
            serviceProvider);
        var packageViewHostService = TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null,
            uiDispatcher: new ImmediateUiDispatcher());
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService);
        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.workspaces"));
        var source = Assert.Single(
            harness.ViewModel.RightTopPanel.HostedViews,
            view => view.ViewId == "agent.workspaces");
        var parameters = new Dictionary<string, string?> { ["target"] = "turn-42" };

        var navigation = harness.ViewModel
            .OpenPackageViewPanelAsync("agent.subsessions", parameters)
            .AsTask();
        await probe.PreparationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var candidate = Assert.Single(
            harness.ViewModel.RightTopPanel.HostedViews,
            view => view.ViewId == "agent.subsessions");
        Assert.False(navigation.IsCompleted);
        Assert.Same(source.View, harness.ViewModel.RightTopPanel.HostedView);
        Assert.True(harness.ViewModel.HasRightTopPanelContent);
        Assert.True(harness.ViewModel.RightTopPanel.IsDockVisible);
        Assert.True(Assert.Single(
            harness.ViewModel.ListHotbarViews(),
            view => view.ViewId == "agent.workspaces").IsOpen);
        Assert.False(Assert.Single(
            harness.ViewModel.ListHotbarViews(),
            view => view.ViewId == "agent.subsessions").IsOpen);
        Assert.True(source.IsActive);
        Assert.Equal(1, source.PresentationOpacity);
        Assert.True(source.IsPresentationHitTestVisible);
        Assert.False(candidate.IsActive);
        Assert.True(candidate.IsStaged);
        Assert.True(candidate.IsLayoutVisible);
        Assert.Equal(0, candidate.PresentationOpacity);
        Assert.False(candidate.IsPresentationHitTestVisible);
        Assert.Equal("turn-42", probe.Context?.Parameters["target"]);
        Assert.Equal(["prepare"], probe.Events);

        probe.ReleasePreparation.TrySetResult();

        Assert.True(await navigation.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Same(candidate.View, harness.ViewModel.RightTopPanel.HostedView);
        Assert.False(source.IsActive);
        Assert.True(candidate.IsActive);
        Assert.False(candidate.IsStaged);
        Assert.Equal(1, candidate.PresentationOpacity);
        Assert.True(candidate.IsPresentationHitTestVisible);
        Assert.Equal(["prepare", "ready", "presented"], probe.Events);
    }

    [Fact]
    public async Task PreparedNavigation_StagesClosedDockAndSelectionUntilCommit()
    {
        var rootPath = CreateTempDirectory();
        var probe = new PreparedNavigationProbe();
        var registry = new AppPackageViewRegistry();
        var serviceProvider = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        registry.RegisterPackageView<PreparedNavigationPackageView>(
            "agent",
            new PackageViewRegistration("agent.subsessions", "Subsessions"),
            serviceProvider);
        var packageViewHostService = TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null,
            uiDispatcher: new ImmediateUiDispatcher());
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService);

        var navigation = harness.ViewModel.OpenPackageViewPanelAsync("agent.subsessions").AsTask();
        await probe.PreparationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(navigation.IsCompleted);
        Assert.False(harness.ViewModel.HasRightTopPanelContent);
        Assert.False(harness.ViewModel.RightTopPanel.IsDockVisible);
        Assert.True(harness.ViewModel.RightTopPanel.IsDockStaged);
        Assert.True(harness.ViewModel.RightTopPanel.IsDockLayoutVisible);
        Assert.True(
            harness.StagingSurface.TransitionLeaseCount == 1,
            $"begin={harness.StagingSurface.TransitionBeginCount}; end={harness.StagingSurface.TransitionEndCount}");
        Assert.False(Assert.Single(
            harness.ViewModel.ListHotbarViews(),
            view => view.ViewId == "agent.subsessions").IsOpen);

        probe.ReleasePreparation.TrySetResult();

        Assert.True(await navigation.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(harness.ViewModel.HasRightTopPanelContent);
        Assert.True(harness.ViewModel.RightTopPanel.IsDockVisible);
        Assert.False(harness.ViewModel.RightTopPanel.IsDockStaged);
        Assert.Equal(0, harness.StagingSurface.TransitionLeaseCount);
        Assert.True(Assert.Single(
            harness.ViewModel.ListHotbarViews(),
            view => view.ViewId == "agent.subsessions").IsOpen);
    }

    [Fact]
    public async Task PreparedNavigation_RejectionRestoresSelectionPanelAndDock()
    {
        var rootPath = CreateTempDirectory();
        var probe = new PreparedNavigationProbe { PreparationResult = false };
        var registry = new AppPackageViewRegistry();
        var serviceProvider = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        registry.RegisterPackageView<DisposablePackageView>(
            "agent",
            new PackageViewRegistration("agent.workspaces", "Workspaces"),
            serviceProvider);
        registry.RegisterPackageView<PreparedNavigationPackageView>(
            "agent",
            new PackageViewRegistration("agent.subsessions", "Subsessions"),
            serviceProvider);
        var packageViewHostService = TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null,
            uiDispatcher: new ImmediateUiDispatcher());
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService);
        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.workspaces"));
        var source = harness.ViewModel.RightTopPanel.HostedView;

        var rejected = harness.ViewModel.OpenPackageViewPanelAsync("agent.subsessions").AsTask();
        await probe.PreparationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        probe.ReleasePreparation.TrySetResult();

        Assert.False(await rejected.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Same(source, harness.ViewModel.RightTopPanel.HostedView);
        Assert.True(harness.ViewModel.RightTopPanel.IsDockVisible);
        Assert.False(harness.ViewModel.RightTopPanel.IsDockStaged);
        Assert.Equal(0, harness.StagingSurface.TransitionLeaseCount);
        Assert.True(Assert.Single(
            harness.ViewModel.ListHotbarViews(),
            view => view.ViewId == "agent.workspaces").IsOpen);
        Assert.False(Assert.Single(
            harness.ViewModel.ListHotbarViews(),
            view => view.ViewId == "agent.subsessions").IsOpen);
        Assert.DoesNotContain("presented", probe.Events);
    }

    [Fact]
    public async Task PreparedNavigation_AlreadyActiveViewRetainsSnapshotUntilFinalCommit()
    {
        var rootPath = CreateTempDirectory();
        var probe = new PreparedNavigationProbe();
        var registry = new AppPackageViewRegistry();
        var serviceProvider = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        registry.RegisterPackageView<PreparedNavigationPackageView>(
            "agent",
            new PackageViewRegistration("agent.workspaces", "Workspaces"),
            serviceProvider);
        var packageViewHostService = TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null,
            uiDispatcher: new ImmediateUiDispatcher());
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService);
        probe.ReleasePreparation.TrySetResult();
        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync(
            "agent.workspaces",
            new Dictionary<string, string?> { ["target"] = "initial" }));
        var active = Assert.Single(
            harness.ViewModel.RightTopPanel.HostedViews,
            view => view.ViewId == "agent.workspaces");
        Assert.False(active.IsStaged);
        Assert.Equal(0, harness.StagingSurface.TransitionLeaseCount);
        Assert.Equal(
            harness.StagingSurface.TransitionBeginCount,
            harness.StagingSurface.TransitionEndCount);

        var replacementStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReplacement = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        probe.WaitForPreparationAsync = async cancellationToken =>
        {
            replacementStarted.TrySetResult();
            await releaseReplacement.Task.WaitAsync(cancellationToken);
        };
        var navigation = harness.ViewModel.OpenPackageViewPanelAsync(
            "agent.workspaces",
            new Dictionary<string, string?> { ["target"] = "replacement" }).AsTask();
        await Task.WhenAny(
            replacementStarted.Task,
            navigation,
            Task.Delay(TimeSpan.FromSeconds(2)));
        var completedNavigationResult = navigation.IsCompletedSuccessfully
            ? await navigation
            : (bool?)null;
        Assert.True(
            replacementStarted.Task.IsCompletedSuccessfully,
            $"navigationCompleted={navigation.IsCompleted}; navigationResult={completedNavigationResult}; events={string.Join('|', probe.Events)}");

        Assert.False(navigation.IsCompleted);
        Assert.Same(active.View, harness.ViewModel.RightTopPanel.HostedView);
        Assert.True(active.IsActive);
        Assert.True(
            active.IsStaged,
            string.Join(", ", harness.ViewModel.RightTopPanel.HostedViews.Select(
                view => $"{view.ViewId}:active={view.IsActive}:staged={view.IsStaged}")));
        Assert.Equal(1, active.PresentationOpacity);
        Assert.True(
            harness.StagingSurface.TransitionLeaseCount == 1,
            $"begin={harness.StagingSurface.TransitionBeginCount}; end={harness.StagingSurface.TransitionEndCount}; events={string.Join('|', probe.Events)}");
        Assert.True(Assert.Single(
            harness.ViewModel.ListHotbarViews(),
            view => view.ViewId == "agent.workspaces").IsOpen);

        releaseReplacement.TrySetResult();

        Assert.True(await navigation.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(active.IsActive);
        Assert.False(active.IsStaged);
        Assert.Equal(0, harness.StagingSurface.TransitionLeaseCount);
        Assert.Equal("replacement", probe.Context?.Parameters["target"]);
    }

    [Fact]
    public async Task PreparedNavigation_SupersededCandidateIsUnstagedWithoutPresentation()
    {
        var rootPath = CreateTempDirectory();
        var probe = new PreparedNavigationProbe();
        var registry = new AppPackageViewRegistry();
        var serviceProvider = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        registry.RegisterPackageView<DisposablePackageView>(
            "agent",
            new PackageViewRegistration("agent.chat", "Chat"),
            serviceProvider);
        registry.RegisterPackageView<DisposablePackageView>(
            "agent",
            new PackageViewRegistration("agent.workspaces", "Workspaces"),
            serviceProvider);
        registry.RegisterPackageView<PreparedNavigationPackageView>(
            "agent",
            new PackageViewRegistration("agent.subsessions", "Subsessions"),
            serviceProvider);
        var packageViewHostService = TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null,
            uiDispatcher: new ImmediateUiDispatcher());
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService);
        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.workspaces"));
        var source = Assert.Single(
            harness.ViewModel.RightTopPanel.HostedViews,
            view => view.ViewId == "agent.workspaces");

        var superseded = harness.ViewModel
            .OpenPackageViewPanelAsync("agent.subsessions")
            .AsTask();
        await probe.PreparationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var candidate = Assert.Single(
            harness.ViewModel.RightTopPanel.HostedViews,
            view => view.ViewId == "agent.subsessions");

        var workGate = new WorkGate();
        harness.ViewModel.ConfigurePackageViewWorkScheduler(workGate.RunAsync);
        var latest = harness.ViewModel.OpenPackageViewPanelAsync("agent.workspaces").AsTask();

        await workGate.WaitForRequestAsync();
        await probe.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(await superseded.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(latest.IsCompleted);
        Assert.Same(source.View, harness.ViewModel.RightTopPanel.HostedView);
        Assert.True(source.IsActive);
        Assert.False(candidate.IsActive);
        Assert.False(candidate.IsStaged);
        Assert.Equal(0, candidate.PresentationOpacity);
        Assert.False(candidate.IsPresentationHitTestVisible);
        Assert.False(harness.ViewModel.RightTopPanel.IsDockStaged);
        Assert.Equal(0, harness.StagingSurface.TransitionLeaseCount);

        workGate.ReleaseNext();
        await workGate.WaitForRequestAsync();
        workGate.ReleaseNext();

        Assert.True(await latest.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(["prepare", "cancelled"], probe.Events);
    }

    [Fact]
    public Task HotbarSelection_PreparesEagerlyRetainedViewBeforeCommittingActivationAndNavigation() => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = CreateTempDirectory();
        var probe = new InitialNavigationProbe();
        var registry = new AppPackageViewRegistry();
        var serviceProvider = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        registry.RegisterPackageView<DisposablePackageView>(
            "agent",
            new PackageViewRegistration("agent.chat", "Chat"),
            serviceProvider);
        registry.RegisterPackageView<InitialNavigationPackageView>(
            "agent",
            new PackageViewRegistration("agent.workspaces", "Workspaces"),
            serviceProvider);
        var packageViewHostService = TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null,
            uiDispatcher: new ImmediateUiDispatcher());
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService);
        var workGate = new WorkGate();
        harness.ViewModel.ConfigurePackageViewWorkScheduler(workGate.RunAsync);
        var releaseNavigation = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var navigationCancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        probe.NavigateAsync = async (_, cancellationToken) =>
        {
            probe.Started.TrySetResult();
            try
            {
                await releaseNavigation.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                navigationCancelled.TrySetResult();
                throw;
            }
        };
        var item = Assert.Single(harness.ViewModel.RightTopBar.Items);
        var retainedView = harness.ViewModel.RightTopPanel.GetRetainedView("agent.workspaces");
        Assert.NotNull(retainedView);
        Assert.False(harness.ViewModel.RightTopPanel.HasHostedView);

        item.Activate();

        await workGate.WaitForRequestAsync();
        Assert.False(harness.ViewModel.HasRightTopPanelContent);
        Assert.Null(harness.ViewModel.RightTopPanel.HostedView);
        Assert.False(probe.WarmupCompleted);
        Assert.False(probe.Started.Task.IsCompleted);

        workGate.ReleaseNext();
        await workGate.WaitForRequestAsync();
        Assert.True(probe.WarmupCompleted);
        Assert.Same(retainedView, harness.ViewModel.RightTopPanel.HostedView);
        Assert.False(probe.Started.Task.IsCompleted);

        workGate.ReleaseNext();
        await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(probe.NavigationObservedWarmup);

        item.Activate();

        Assert.False(harness.ViewModel.HasRightTopPanelContent);
        Assert.False(harness.ViewModel.RightTopPanel.HasHostedView);
        Assert.Same(retainedView, harness.ViewModel.RightTopPanel.GetRetainedView("agent.workspaces"));
        await navigationCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
    });

    [Fact]
    public async Task PreparedRetainedSideView_ReactivatesAfterDeferredPreparation()
    {
        var rootPath = CreateTempDirectory();
        var packageViewHostService = CreateRegisteredPackageViewHostService(
            ("agent", "agent.workspaces"));
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService);
        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.workspaces"));
        var retained = Assert.Single(
            harness.ViewModel.RightTopPanel.HostedViews,
            view => view.ViewId == "agent.workspaces");
        var workGate = new WorkGate();
        harness.ViewModel.ConfigurePackageViewWorkScheduler(workGate.RunAsync);

        Assert.True(harness.ViewModel.ClosePackageViewPanel("agent.workspaces"));
        // Consume deferred close cancellation without yielding off the control's owner thread.
        workGate.WaitForRequest();
        workGate.ReleaseNext();
        Assert.False(retained.IsActive);
        Assert.Null(harness.ViewModel.RightTopPanel.HostedView);

        var reopen = harness.ViewModel.OpenPackageViewPanelAsync("agent.workspaces").AsTask();
        await workGate.WaitForRequestAsync();

        Assert.False(retained.IsActive);
        Assert.Null(harness.ViewModel.RightTopPanel.HostedView);
        workGate.ReleaseNext();
        await workGate.WaitForRequestAsync();
        Assert.True(retained.IsActive, workGate.Diagnostics);
        Assert.Same(retained.View, harness.ViewModel.RightTopPanel.HostedView);
        workGate.ReleaseNext();
        Assert.True(await reopen.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public Task RapidSamePlacementSwitch_OnlyLatestViewAttachesAndNavigates() => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = CreateTempDirectory();
        var packageViewHostService = CreateRegisteredPackageViewHostService(
            ("agent", "agent.workspaces"),
            ("agent", "agent.subsessions"));
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService);
        Assert.True(await harness.ViewModel.AddPackageViewToDefaultHotbarAsync(
            "agent.subsessions"));
        var workGate = new WorkGate();
        harness.ViewModel.ConfigurePackageViewWorkScheduler(workGate.RunAsync);

        var first = harness.ViewModel.OpenPackageViewPanelAsync("agent.workspaces").AsTask();
        await workGate.WaitForRequestAsync();
        var latest = harness.ViewModel.OpenPackageViewPanelAsync("agent.subsessions").AsTask();
        await workGate.WaitForRequestAsync();

        Assert.Null(harness.ViewModel.RightTopPanel.ActiveViewId);
        Assert.Null(harness.ViewModel.RightTopPanel.HostedView);
        workGate.ReleaseNext();
        await workGate.WaitForRequestAsync();
        Assert.Equal("agent.subsessions", harness.ViewModel.RightTopPanel.ActiveViewId);
        Assert.Same(
            harness.ViewModel.RightTopPanel.GetRetainedView("agent.subsessions"),
            harness.ViewModel.RightTopPanel.HostedView);
        workGate.ReleaseNext();

        Assert.False(await first.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(await latest.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("agent.subsessions", harness.ViewModel.RightTopPanel.ActiveViewId);
        Assert.Contains(
            harness.ViewModel.RightTopPanel.HostedViews,
            view => view.ViewId == "agent.workspaces" && !view.IsActive);
    });

    [Fact]
    public async Task SamePlacementSupersession_CancelsPriorRequestBeforeLatestWorkStarts()
    {
        var rootPath = CreateTempDirectory();
        var packageViewHostService = CreateRegisteredPackageViewHostService(
            ("agent", "agent.workspaces"),
            ("agent", "agent.subsessions"));
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService);
        Assert.True(await harness.ViewModel.AddPackageViewToDefaultHotbarAsync(
            "agent.subsessions"));
        var firstWorkStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var latestWorkStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken firstRequestCancellation = default;
        var priorCancellationObservedAtLatestStart = 0;
        var workIndex = 0;
        harness.ViewModel.ConfigurePackageViewWorkScheduler(async (work, cancellationToken) =>
        {
            if (Interlocked.Increment(ref workIndex) == 1)
            {
                firstRequestCancellation = cancellationToken;
                firstWorkStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return;
            }

            if (firstRequestCancellation.IsCancellationRequested)
            {
                Interlocked.Exchange(ref priorCancellationObservedAtLatestStart, 1);
            }
            latestWorkStarted.TrySetResult();
            await work(cancellationToken);
        });

        var superseded = harness.ViewModel.OpenPackageViewPanelAsync(
            "agent.workspaces").AsTask();
        await firstWorkStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var latest = harness.ViewModel.OpenPackageViewPanelAsync(
            "agent.subsessions").AsTask();
        await latestWorkStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, Volatile.Read(ref priorCancellationObservedAtLatestStart));
        Assert.False(await superseded.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(await latest.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("agent.subsessions", harness.ViewModel.RightTopPanel.ActiveViewId);
    }

    [Fact]
    public async Task ClosePanel_DetachesImmediatelyWithSingleGeometryCommit()
    {
        var rootPath = CreateTempDirectory();
        var packageViewHostService = CreateRegisteredPackageViewHostService(
            ("agent", "agent.workspaces"));
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService);
        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.workspaces"));
        var hostedView = harness.ViewModel.RightTopPanel.HostedView;
        var shellStateChangeCount = 0;
        harness.ViewModel.ShellViewStateChanged += () => shellStateChangeCount++;

        Assert.True(harness.ViewModel.ClosePackageViewPanel("agent.workspaces"));

        Assert.Null(harness.ViewModel.RightTopPanel.HostedView);
        Assert.False(harness.ViewModel.RightTopPanel.IsDockVisible);
        Assert.Equal(1, shellStateChangeCount);
        Assert.Contains(
            harness.ViewModel.RightTopPanel.HostedViews,
            view => ReferenceEquals(view.View, hostedView) && !view.IsActive);
    }

    [Fact]
    public async Task ReopenAfterImmediateClose_ReusesRetainedContent()
    {
        var rootPath = CreateTempDirectory();
        var packageViewHostService = CreateRegisteredPackageViewHostService(
            ("agent", "agent.workspaces"));
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService);
        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.workspaces"));
        var hostedView = harness.ViewModel.RightTopPanel.HostedView;
        var shellStateChangeCount = 0;
        harness.ViewModel.ShellViewStateChanged += () => shellStateChangeCount++;

        Assert.True(harness.ViewModel.ClosePackageViewPanel("agent.workspaces"));
        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.workspaces"));

        Assert.Same(hostedView, harness.ViewModel.RightTopPanel.HostedView);
        Assert.True(harness.ViewModel.RightTopPanel.IsDockVisible);
        Assert.Equal(2, shellStateChangeCount);
    }

    [Fact]
    public async Task PanelInteraction_DoesNotCancelOrRestartActivePreloadPass()
    {
        var rootPath = CreateTempDirectory();
        var packageViewHostService = CreateRegisteredPackageViewHostService(
            ("agent", "agent.chat"),
            ("agent", "agent.workspaces"),
            ("agent", "agent.subsessions"));
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService);
        var firstPreloadWaitStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPreloadWait = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var preloadCompleted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var preloadWaitCount = 0;
        CancellationToken firstPreloadCancellation = default;
        harness.ViewModel.StartPackageViewPreloading(
            async (work, cancellationToken) =>
            {
                var waitIndex = Interlocked.Increment(ref preloadWaitCount);
                if (waitIndex == 1)
                {
                    firstPreloadCancellation = cancellationToken;
                    firstPreloadWaitStarted.TrySetResult();
                    await releaseFirstPreloadWait.Task.WaitAsync(cancellationToken);
                }

                await work(cancellationToken);
                if (waitIndex == 3)
                {
                    preloadCompleted.TrySetResult();
                }
            },
            static (work, cancellationToken) => work(cancellationToken));
        await firstPreloadWaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(
            await harness.ViewModel.OpenPackageViewPanelAsync("agent.workspaces")
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(2)));

        Assert.False(firstPreloadCancellation.IsCancellationRequested);
        releaseFirstPreloadWait.TrySetResult();
        await preloadCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(3, preloadWaitCount);
        Assert.False(firstPreloadCancellation.IsCancellationRequested);
    }

    [Fact]
    public Task QuitStopsPreloadingWithoutDisposingPresentationOrAllowingAnotherPass()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var dispatcher = AvaloniaUiDispatcher.Instance;
        var host = CreateRegisteredPackageViewHostService(dispatcher, ("agent", "agent.workspaces"));
        await using var harness = CreateHarness(CreateTempDirectory(), new ThrowingRuntimeApiClientFactory(), host, host, uiDispatcher: dispatcher);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ViewModel.StartPackageViewPreloading(async (_, token) =>
        {
            started.TrySetResult(token);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { canceled.TrySetResult(); }
        }, static (work, token) => work(token));
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var panel = harness.ViewModel.RightTopPanel;
        harness.ViewModel.StopPackageViewPreloading();
        harness.ViewModel.StopPackageViewPreloading();
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(token.IsCancellationRequested);
        var attempts = 0;
        harness.ViewModel.StartPackageViewPreloading((_, _) =>
        {
            Interlocked.Increment(ref attempts);
            return Task.CompletedTask;
        }, static (work, cancellation) => work(cancellation));
        Assert.True(await harness.ViewModel.ReloadPackageViewAsync("agent.workspaces"));
        Assert.Same(panel, harness.ViewModel.RightTopPanel);
        Assert.Equal(0, attempts);
    });

    [Fact]
    public async Task ReloadPackageViewAsync_DoesNotRunPreloadCancellationCallbacksInline()
    {
        var rootPath = CreateTempDirectory();
        var packageViewHostService = CreateRegisteredPackageViewHostService(
            ("agent", "agent.workspaces"));
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService);
        var preloadStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var waitCount = 0;
        CancellationToken preloadCancellation = default;
        var reloadThreadId = 0;
        var reloadCallInProgress = 0;
        var callbackRanInline = 0;
        harness.ViewModel.StartPackageViewPreloading(
            async (work, cancellationToken) =>
            {
                if (Interlocked.Increment(ref waitCount) != 1)
                {
                    await work(cancellationToken);
                    return;
                }

                preloadCancellation = cancellationToken;
                using var registration = cancellationToken.Register(() =>
                {
                    if (
                        Environment.CurrentManagedThreadId == Volatile.Read(ref reloadThreadId)
                        && Volatile.Read(ref reloadCallInProgress) != 0
                    )
                    {
                        Interlocked.Exchange(ref callbackRanInline, 1);
                    }
                });
                preloadStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            },
            static (work, cancellationToken) => work(cancellationToken));
        await preloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Volatile.Write(ref reloadThreadId, Environment.CurrentManagedThreadId);
        Volatile.Write(ref reloadCallInProgress, 1);
        Task<bool> reload;
        try
        {
            reload = harness.ViewModel.ReloadPackageViewAsync("agent.workspaces").AsTask();
        }
        finally
        {
            Volatile.Write(ref reloadCallInProgress, 0);
        }

        Assert.True(preloadCancellation.IsCancellationRequested);
        Assert.Equal(0, Volatile.Read(ref callbackRanInline));
        Assert.True(await reload.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public Task DeferredPresentation_OnlyLatestRequestNavigatesWithItsParameters() => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = CreateTempDirectory();
        var probe = new InitialNavigationProbe();
        var registry = new AppPackageViewRegistry();
        var serviceProvider = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        registry.RegisterPackageView<InitialNavigationPackageView>(
            "agent",
            new PackageViewRegistration("agent.workspaces", "Workspaces"),
            serviceProvider);
        var packageViewHostService = TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null,
            uiDispatcher: new ImmediateUiDispatcher());
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService);
        var workGate = new WorkGate();
        harness.ViewModel.ConfigurePackageViewWorkScheduler(workGate.RunAsync);
        probe.NavigateAsync = (context, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            probe.Context = context;
            probe.Started.TrySetResult();
            return ValueTask.CompletedTask;
        };

        var firstOpen = harness.ViewModel.OpenPackageViewPanelAsync(
            "agent.workspaces",
            new Dictionary<string, string?> { ["request"] = "first" }).AsTask();
        await workGate.WaitForRequestAsync();
        Assert.True(harness.ViewModel.ClosePackageViewPanel("agent.workspaces"));
        var latestOpen = harness.ViewModel.OpenPackageViewPanelAsync(
            "agent.workspaces",
            new Dictionary<string, string?> { ["request"] = "latest" }).AsTask();

        for (var workIndex = 0; workIndex < 2; workIndex++)
        {
            await workGate.WaitForRequestAsync();
            workGate.ReleaseNext();
        }

        Assert.False(await firstOpen.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(await latestOpen.WaitAsync(TimeSpan.FromSeconds(2)));
        await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("latest", probe.Context?.Parameters["request"]);
    });

    [Fact]
    public async Task ClosePackageViewPanelAsync_ClosesPanelWithoutRemovingHotbarItem()
    {
        using var harness = CreateHarness();
        await harness.ViewModel.OpenPackageViewPanelAsync("agent.subsessions");

        var closed = harness.ViewModel.ClosePackageViewPanel("agent.subsessions");

        Assert.True(closed);
        Assert.True(harness.ViewModel.IsViewInHotbar("agent.subsessions"));
        Assert.False(harness.ViewModel.HasRightTopPanelContent);
        Assert.Contains(
            harness.ViewModel.ListHotbarViews(),
            view => view.ViewId == "agent.subsessions" && !view.IsOpen
        );
    }

    [Fact]
    public void ClosePackageViewPanel_WhenOnlyMiddleViewIsSelected_ClearsMiddleSelection()
    {
        using var harness = CreateHarness();

        var closed = harness.ViewModel.ClosePackageViewPanel("agent.chat");

        Assert.True(closed);
        Assert.False(harness.ViewModel.HasMiddleSelection);
        Assert.False(harness.ViewModel.MiddlePanel.HasHostedView);
        Assert.Contains(
            harness.ViewModel.ListHotbarViews(),
            view => view.ViewId == "agent.chat" && !view.IsOpen
        );
        Assert.False(
            Assert.Single(
                Assert.Single(GetPackageMenuGroups(harness.ViewModel)).Children,
                view => view.Id == "view:agent.chat"
            ).IsEnabled
        );
    }

    [Fact]
    public async Task ClosePackageViewPanel_WhenClosingFirstMiddleView_SelectsNextMiddleView()
    {
        using var harness = CreateHarness();
        harness.ViewModel.MovePackageView("agent.workspaces", RailPlacement.Middle, 1);
        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.chat"));

        var closed = harness.ViewModel.ClosePackageViewPanel("agent.chat");

        var hotbarViews = harness.ViewModel.ListHotbarViews();
        Assert.True(closed);
        Assert.True(harness.ViewModel.HasMiddleSelection);
        Assert.Contains(hotbarViews, view => view.ViewId == "agent.chat" && !view.IsOpen);
        Assert.Contains(
            hotbarViews,
            view =>
                view.ViewId == "agent.workspaces"
                && view.Placement == PackageViewPlacement.Middle
                && view.IsOpen
        );
    }

    [Fact]
    public async Task RemovePackageViewFromHotbar_HidesViewAndClosesPanel()
    {
        using var harness = CreateHarness();
        await harness.ViewModel.OpenPackageViewPanelAsync("agent.subsessions");

        var removed = harness.ViewModel.RemovePackageViewFromHotbar("agent.subsessions");

        Assert.True(removed);
        Assert.False(harness.ViewModel.IsViewInHotbar("agent.subsessions"));
        Assert.False(harness.ViewModel.HasRightTopPanelContent);
        Assert.DoesNotContain(
            harness.ViewModel.ListHotbarViews(),
            view => view.ViewId == "agent.subsessions"
        );
    }

    [Fact]
    public async Task ReloadPackageViewAsync_ReplacesOpenHostedView()
    {
        var rootPath = CreateTempDirectory();
        var packageViewHostService = CreateRegisteredPackageViewHostService();
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService
        );
        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.chat"));
        var originalView = AssertHostedView<DisposablePackageView>(
            harness.ViewModel.MiddlePanel.HostedView
        );

        var reloaded = await harness.ViewModel.ReloadPackageViewAsync("agent.chat");
        var reloadedView = AssertHostedView<DisposablePackageView>(
            harness.ViewModel.MiddlePanel.HostedView
        );

        Assert.True(reloaded);
        Assert.True(originalView.IsDisposed);
        Assert.NotSame(originalView, reloadedView);
        Assert.True(harness.ViewModel.HasMiddleSelection);
        Assert.Contains(
            harness.ViewModel.ListHotbarViews(),
            view => view.ViewId == "agent.chat" && view.IsOpen
        );
    }

    [Fact]
    public async Task ReloadPackageViewAsync_WhenViewIsClosed_InvalidatesWithoutCreatingHostedView()
    {
        var rootPath = CreateTempDirectory();
        var packageViewHostService = CreateRegisteredPackageViewHostService(
            ("agent", "agent.chat"),
            ("agent", "agent.workspaces")
        );
        DisposablePackageView.ResetCreatedCount();
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService
        );
        var createdCountAfterInitialSelection = DisposablePackageView.CreatedCount;

        var reloaded = await harness.ViewModel.ReloadPackageViewAsync("agent.workspaces");

        Assert.True(reloaded);
        Assert.Equal(createdCountAfterInitialSelection, DisposablePackageView.CreatedCount);
        Assert.False(harness.ViewModel.RightTopPanel.HasHostedView);
    }

    [Fact]
    public Task ReloadPackageViewAsync_DoesNotReattachViewClosedDuringDeferredReload()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = CreateTempDirectory();
        var dispatcher = AvaloniaUiDispatcher.Instance;
        var packageViewHostService = CreateRegisteredPackageViewHostService(dispatcher);
        await using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService,
            uiDispatcher: dispatcher);
        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.chat"));
        var originalView = AssertHostedView<DisposablePackageView>(
            harness.ViewModel.MiddlePanel.HostedView);
        var createdCountBeforeReload = DisposablePackageView.CreatedCount;
        var workRequested = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWork = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ViewModel.ConfigurePackageViewWorkScheduler(async (work, cancellationToken) =>
        {
            workRequested.TrySetResult();
            await releaseWork.Task.WaitAsync(cancellationToken);
            await work(cancellationToken);
        });

        var reload = harness.ViewModel.ReloadPackageViewAsync("agent.chat").AsTask();
        await workRequested.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(createdCountBeforeReload, DisposablePackageView.CreatedCount);
        Assert.False(originalView.IsDisposed);
        Assert.True(harness.ViewModel.ClosePackageViewPanel("agent.chat"));
        releaseWork.TrySetResult();

        Assert.False(await reload.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(originalView.IsDisposed);
        Assert.False(harness.ViewModel.HasMiddleSelection);
        Assert.False(harness.ViewModel.MiddlePanel.HasHostedView);
    });

    [Fact]
    public Task ReloadPackageViewAsync_DoesNotSupersedeLaterParameterizedOpen() => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = CreateTempDirectory();
        var probe = new InitialNavigationProbe();
        var registry = new AppPackageViewRegistry();
        var serviceProvider = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        registry.RegisterPackageView<InitialNavigationPackageView>(
            "agent",
            new PackageViewRegistration("agent.workspaces", "Workspaces"),
            serviceProvider);
        var packageViewHostService = TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null,
            uiDispatcher: new ImmediateUiDispatcher());
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService);
        probe.NavigateAsync = (context, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            probe.Context = context;
            return ValueTask.CompletedTask;
        };
        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.workspaces"));
        var workGate = new WorkGate();
        harness.ViewModel.ConfigurePackageViewWorkScheduler(workGate.RunAsync);

        var reload = harness.ViewModel.ReloadPackageViewAsync("agent.workspaces").AsTask();
        await workGate.WaitForRequestAsync();
        var latestOpen = harness.ViewModel.OpenPackageViewPanelAsync(
            "agent.workspaces",
            new Dictionary<string, string?> { ["request"] = "latest" }).AsTask();
        await workGate.WaitForRequestAsync();

        workGate.ReleaseNext();
        await workGate.WaitForRequestAsync();
        workGate.ReleaseNext();

        Assert.False(await reload.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(await latestOpen.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("latest", probe.Context?.Parameters["request"]);
    });

    [Fact]
    public void GetMainMenuItems_IncludesCommandGlyphsAndHotbarState()
    {
        using var harness = CreateHarness();

        var group = Assert.Single(GetPackageMenuGroups(harness.ViewModel));

        Assert.Equal("A", group.Glyph);
        Assert.Contains(
            group.Children,
            view => view.Id == "view:agent.chat" && view.Glyph == "A" && !view.IsEnabled
        );
        Assert.Contains(
            group.Children,
            view => view.Id == "view:agent.workspaces" && view.Glyph == "W" && !view.IsEnabled
        );
        Assert.Contains(
            group.Children,
            view => view.Id == "view:agent.subsessions" && view.Glyph == "S" && view.IsEnabled
        );
    }

    [Fact]
    public async Task GetMainMenuItems_AgentChatReflectsRemoveAndReopenHotbarState()
    {
        using var harness = CreateHarness();
        var initialItem = Assert.Single(
            Assert.Single(GetPackageMenuGroups(harness.ViewModel)).Children,
            view => view.Id == "view:agent.chat"
        );

        Assert.True(harness.ViewModel.IsViewInHotbar("agent.chat"));
        Assert.False(initialItem.IsEnabled);

        Assert.True(harness.ViewModel.RemovePackageViewFromHotbar("agent.chat"));

        var removedItem = Assert.Single(
            Assert.Single(GetPackageMenuGroups(harness.ViewModel)).Children,
            view => view.Id == "view:agent.chat"
        );
        Assert.False(harness.ViewModel.IsViewInHotbar("agent.chat"));
        Assert.False(harness.ViewModel.HasMiddleSelection);
        Assert.True(removedItem.IsEnabled);

        await Assert.IsType<Func<CancellationToken, Task>>(removedItem.ExecuteAsync)(CancellationToken.None);

        var reopenedItem = Assert.Single(
            Assert.Single(GetPackageMenuGroups(harness.ViewModel)).Children,
            view => view.Id == "view:agent.chat"
        );
        Assert.True(harness.ViewModel.IsViewInHotbar("agent.chat"));
        Assert.True(harness.ViewModel.HasMiddleSelection);
        Assert.Contains(
            harness.ViewModel.ListHotbarViews(),
            view => view.ViewId == "agent.chat" && view.IsOpen
        );
        Assert.False(reopenedItem.IsEnabled);
    }

    [Fact]
    public async Task PackageShellViewService_ListHotbarViews_UsesSnapshotWhenCalledOffUiThread()
    {
        var shellViewService = new AppPackageShellViewService();
        using var harness = CreateHarness(shellViewService: shellViewService);

        var initialViews = await Task.Run(() => shellViewService.ListHotbarViews());

        Assert.Contains(initialViews, view => view.ViewId == "agent.chat" && view.IsOpen);
        Assert.False(shellViewService.IsViewInHotbar("agent.subsessions"));

        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.subsessions"));

        var updatedViews = await Task.Run(() => shellViewService.ListHotbarViews());
        Assert.True(shellViewService.IsViewInHotbar("agent.subsessions"));
        Assert.Contains(updatedViews, view => view.ViewId == "agent.subsessions" && view.IsOpen);

        harness.ViewModel.Dispose();
        Assert.Empty(shellViewService.ListHotbarViews());
    }

    [Fact]
    public async Task PackageShellViewService_SnapshotsNavigationParametersBeforeDeferredDispatch()
    {
        var rootPath = CreateTempDirectory();
        var probe = new InitialNavigationProbe();
        probe.NavigateAsync = (context, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            probe.Context = context;
            return ValueTask.CompletedTask;
        };
        var registry = new AppPackageViewRegistry();
        var serviceProvider = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        registry.RegisterPackageView<InitialNavigationPackageView>(
            "agent",
            "agent.subsessions",
            serviceProvider);
        var packageViewHostService = TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null,
            uiDispatcher: new ImmediateUiDispatcher());
        var dispatcher = new DeferredUiDispatcher();
        var shellViewService = new AppPackageShellViewService(dispatcher);
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService,
            shellViewService);
        var parameters = new Dictionary<string, string?> { ["sessionId"] = "original" };

        var open = shellViewService.OpenViewPanelAsync("agent.subsessions", parameters).AsTask();
        await dispatcher.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        parameters["sessionId"] = "mutated";
        dispatcher.Release.TrySetResult();

        Assert.True(await open.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("original", probe.Context?.Parameters["sessionId"]);
        Assert.Throws<NotSupportedException>(() =>
            Assert.IsAssignableFrom<IDictionary<string, string?>>(probe.Context?.Parameters)["sessionId"] = "changed");
    }

    [Fact]
    public async Task SwitchingPackageViews_DoesNotChangePanelWidths()
    {
        using var harness = CreateHarness();
        var originalLeftWidth = harness.ViewModel.LeftPanelWidth;
        var originalRightWidth = harness.ViewModel.RightPanelWidth;

        await harness.ViewModel.OpenPackageViewPanelAsync("agent.workspaces");
        await harness.ViewModel.OpenPackageViewPanelAsync("agent.subsessions");
        await harness.ViewModel.OpenPackageViewPanelAsync("agent.workspaces");
        await harness.ViewModel.OpenPackageViewPanelAsync("agent.subsessions");

        Assert.Equal(originalLeftWidth, harness.ViewModel.LeftPanelWidth);
        Assert.Equal(originalRightWidth, harness.ViewModel.RightPanelWidth);
    }

    [Fact]
    public async Task SwitchingPackageViews_RetainsOpenedHostedViews()
    {
        DisposablePackageView.ResetCreatedCount();
        var rootPath = CreateTempDirectory();
        var packageViewHostService = CreateRegisteredPackageViewHostService(
            ("agent", "agent.workspaces"),
            ("agent", "agent.subsessions")
        );
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService
        );

        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.workspaces"));
        var workspaceView = AssertHostedView<DisposablePackageView>(
            harness.ViewModel.RightTopPanel.HostedView
        );

        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.subsessions"));
        var subsessionsView = AssertHostedView<DisposablePackageView>(
            harness.ViewModel.RightTopPanel.HostedView
        );

        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.workspaces"));
        var reopenedWorkspaceView = AssertHostedView<DisposablePackageView>(
            harness.ViewModel.RightTopPanel.HostedView
        );

        Assert.Same(workspaceView, reopenedWorkspaceView);
        Assert.NotSame(workspaceView, subsessionsView);
        Assert.Equal(2, DisposablePackageView.CreatedCount);
        Assert.Contains(
            harness.ViewModel.RightTopPanel.HostedViews,
            view => view.ViewId == "agent.workspaces"
        );
        Assert.Contains(
            harness.ViewModel.RightTopPanel.HostedViews,
            view => view.ViewId == "agent.subsessions"
        );
    }

    [Fact]
    public async Task RemovePackageViewFromHotbar_RetainsHiddenHostedViewForReuse()
    {
        DisposablePackageView.ResetCreatedCount();
        var rootPath = CreateTempDirectory();
        var packageViewHostService = CreateRegisteredPackageViewHostService(
            ("agent", "agent.workspaces"),
            ("agent", "agent.subsessions")
        );
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService
        );
        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.workspaces"));
        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.subsessions"));
        var retainedWorkspace = Assert.Single(
            harness.ViewModel.RightTopPanel.HostedViews,
            view => view.ViewId == "agent.workspaces");

        var removed = harness.ViewModel.RemovePackageViewFromHotbar("agent.workspaces");

        Assert.True(removed);
        Assert.Contains(retainedWorkspace, harness.ViewModel.RightTopPanel.HostedViews);
        Assert.False(retainedWorkspace.IsActive);
        Assert.Contains(
            harness.ViewModel.RightTopPanel.HostedViews,
            view => view.ViewId == "agent.subsessions"
        );
        AssertHostedView<DisposablePackageView>(harness.ViewModel.RightTopPanel.HostedView);
    }

    [Fact]
    public async Task OpeningAndClosingPackageView_DoesNotChangePanelWidths()
    {
        using var harness = CreateHarness();
        var originalLeftWidth = harness.ViewModel.LeftPanelWidth;
        var originalRightWidth = harness.ViewModel.RightPanelWidth;

        for (var index = 0; index < 5; index++)
        {
            Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.subsessions"));
            Assert.True(harness.ViewModel.ClosePackageViewPanel("agent.subsessions"));
        }

        Assert.Equal(originalLeftWidth, harness.ViewModel.LeftPanelWidth);
        Assert.Equal(originalRightWidth, harness.ViewModel.RightPanelWidth);
    }

    [Fact]
    public async Task LayoutController_CommitsOncePerOpenAndCloseAndSkipsSameSideSwitch()
    {
        using var harness = CreateHarness();
        var shellGrid = new Grid
        {
            RowDefinitions = new RowDefinitions("*,0,*"),
        };
        var topGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("0,0,*,0,0"),
        };
        var bottomGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,0,*"),
        };
        shellGrid.Arrange(new Rect(0, 0, 1200, 800));
        topGrid.Arrange(new Rect(0, 0, 1200, 560));
        bottomGrid.Arrange(new Rect(0, 0, 1200, 236));
        var leftSplitter = new GridSplitter();
        var rightSplitter = new GridSplitter();
        var bottomRowSplitter = new GridSplitter();
        var bottomColumnSplitter = new GridSplitter();
        var controller = new MainWindowLayoutController(
            shellGrid,
            topGrid,
            bottomGrid,
            leftSplitter,
            rightSplitter,
            bottomRowSplitter,
            bottomColumnSplitter,
            new Border(),
            new Border(),
            new Border(),
            new Border(),
            () => harness.ViewModel);
        controller.ApplyAdaptiveLayout();
        var initialCommitCount = controller.GeometryCommitCount;
        harness.ViewModel.ShellViewStateChanged += controller.ApplyAdaptiveLayout;

        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.workspaces"));
        var openedCommitCount = controller.GeometryCommitCount;
        Assert.Equal(initialCommitCount + 1, openedCommitCount);

        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.subsessions"));
        Assert.Equal(openedCommitCount, controller.GeometryCommitCount);

        Assert.True(harness.ViewModel.ClosePackageViewPanel("agent.subsessions"));
        Assert.Equal(openedCommitCount + 1, controller.GeometryCommitCount);
    }

    [Fact]
    public async Task LayoutController_RealSplitterDragHasSingleGeometryOwner()
    {
        await HeadlessAppCollection.Session.Dispatch(async () =>
        {
            using var harness = CreateHarness();
            Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.workspaces"));
            var shell = new Grid { RowDefinitions = new RowDefinitions("*,0,0") };
            var top = new Grid { ColumnDefinitions = new ColumnDefinitions("0,0,*,4,280") };
            shell.Children.Add(top);
            var bottom = new Grid { ColumnDefinitions = new ColumnDefinitions("*,0,*") };
            var splitter = new ShellGridSplitter
            {
                Width = 4,
                ResizeDirection = GridResizeDirection.Columns,
                ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                Background = Avalonia.Media.Brushes.Gray,
                Template = new Avalonia.Controls.Templates.FuncControlTemplate<GridSplitter>((_, _) =>
                    new Border { Background = Avalonia.Media.Brushes.Gray }),
            };
            Grid.SetColumn(splitter, 3);
            top.Children.Add(splitter);
            var controller = new MainWindowLayoutController(shell, top, bottom,
                new GridSplitter(), splitter, new GridSplitter(), new GridSplitter(),
                new Border(), new Border(), new Border(), new Border(), () => harness.ViewModel);
            harness.ViewModel.PropertyChanged += (_, _) => controller.ApplyAdaptiveLayout();
            var window = new Window { Width = 1200, Height = 800, Content = shell };
            window.Show();
            try
            {
                controller.ApplyAdaptiveLayout();
                window.UpdateLayout();
                var original = top.ColumnDefinitions[4].ActualWidth;
                var origin = splitter.TranslatePoint(new Point(2, 100), window)!.Value;
                Avalonia.Headless.HeadlessWindowExtensions.MouseDown(window, origin, Avalonia.Input.MouseButton.Left);
                // Avalonia 12 starts the drag after the threshold-crossing move;
                // measure deltas from that established gesture, not MouseDown.
                origin += new Vector(-10, 0);
                Avalonia.Headless.HeadlessWindowExtensions.MouseMove(window, origin);
                window.UpdateLayout();
                original = top.ColumnDefinitions[4].ActualWidth;
                for (var step = 1; step <= 6; step++)
                {
                    var target = origin + new Vector(-step * 10, 0);
                    Avalonia.Headless.HeadlessWindowExtensions.MouseMove(window, target);
                    window.UpdateLayout();
                    Assert.InRange(Math.Abs(top.ColumnDefinitions[4].ActualWidth - (original + step * 10)), 0, 1);
                    Assert.InRange(Math.Abs(harness.ViewModel.RightPanelWidth - top.ColumnDefinitions[4].ActualWidth), 0, 1);
                }
                Avalonia.Headless.HeadlessWindowExtensions.MouseUp(window, origin + new Vector(-60, 0), Avalonia.Input.MouseButton.Left);
                window.UpdateLayout();
                controller.ApplyAdaptiveLayout();
                window.UpdateLayout();
                Assert.InRange(Math.Abs(top.ColumnDefinitions[4].ActualWidth - original - 60), 0, 1);

                // Repeated input at a clamp must not let GridSplitter's native
                // write escape the model when ApplyAdaptiveLayout is a no-op.
                origin = splitter.TranslatePoint(new Point(2, 100), window)!.Value;
                Avalonia.Headless.HeadlessWindowExtensions.MouseDown(window, origin, Avalonia.Input.MouseButton.Left);
                for (var step = 1; step <= 3; step++)
                {
                    Avalonia.Headless.HeadlessWindowExtensions.MouseMove(window, origin + new Vector(step * 180, 0));
                    window.UpdateLayout();
                    Assert.InRange(Math.Abs(harness.ViewModel.RightPanelWidth - top.ColumnDefinitions[4].ActualWidth), 0, 1);
                }
                Avalonia.Headless.HeadlessWindowExtensions.MouseUp(window, origin + new Vector(540, 0), Avalonia.Input.MouseButton.Left);
                var clampedWidth = harness.ViewModel.RightPanelWidth;
                splitter.RaiseEvent(new Avalonia.Input.KeyEventArgs
                {
                    RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent,
                    Key = Avalonia.Input.Key.Left,
                });
                window.UpdateLayout();
                Assert.Equal(clampedWidth + splitter.KeyboardIncrement, harness.ViewModel.RightPanelWidth);
                Assert.InRange(Math.Abs(harness.ViewModel.RightPanelWidth - top.ColumnDefinitions[4].ActualWidth), 0, 1);
                return true;
            }
            finally { window.Close(); }
        }, default);
    }

    [Fact]
    public async Task ApplyPackageLifecycleChangesAsync_WhenRuntimeHasNoActivePackages_RemovesLoadedPackageViews()
    {
        using var harness = CreateHarness(new EmptyRuntimeApiClientFactory());

        Assert.Contains(
            GetPackageMenuGroups(harness.ViewModel),
            group => group.Id == "package:agent"
        );
        Assert.True(harness.ViewModel.IsViewInHotbar("agent.chat"));

        await harness.ViewModel.ApplyPackageLifecycleSnapshotAsync(CreateRuntimeSnapshot([], []), []);

        Assert.Empty(GetPackageMenuGroups(harness.ViewModel));
        Assert.Empty(harness.ViewModel.ListHotbarViews());
        Assert.False(harness.ViewModel.HasMiddleSelection);
        Assert.Equal("No packages loaded", harness.ViewModel.SyncStatusText);
    }

    [Fact]
    public Task ApplyPackageLifecycleChangesAsync_WhenPackageRemoved_RetiresCachedPackageViewsAfterCommit()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = CreateTempDirectory();
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var packageViewHostService = CreatePackageViewHostService();
        await packageViewHostService.ApplyPackageDeltaAsync(
            [CreateActiveAgentPackage()],
            [RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder)]
        );
        await using var harness = CreateHarness(
            rootPath,
            new EmptyRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService,
            uiDispatcher: AvaloniaUiDispatcher.Instance
        );
        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.chat"));
        var hostedBoundary = Assert.IsType<HostedPackageViewBoundary>(
            harness.ViewModel.MiddlePanel.HostedView
        );
        var hostedView = Assert.IsAssignableFrom<Control>(hostedBoundary.HostedView);

        await harness.ViewModel.ApplyPackageLifecycleSnapshotAsync(CreateRuntimeSnapshot([], []), []);
        await packageViewHostService.WaitForRetirementsAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, packageViewHostService.RetirementFailureCount);
        Assert.True(
            Assert.IsType<bool>(
                hostedView
                    .GetType()
                    .GetProperty(nameof(ShellLifecycleThreadAffinedPackageView.IsDisposed))
                    ?.GetValue(hostedView)
            )
        );
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ApplyPackageLifecycleSnapshotAsync_StabilizesSelectedCandidateBeforeVisibleCommit(bool acceptsNavigation)
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var uiThreadId = Environment.CurrentManagedThreadId;
        var rootPath = CreateTempDirectory();
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var navigationGatePath = Path.Combine(rootPath, "navigation-gate");
        var package = CreateActiveAgentPackage();
        var firstSource = RuntimeContractTestData.Snapshot(
            "agent",
            PackageSourceKind.Dev,
            packageSourceFolder
        );
        var dispatcher = AvaloniaUiDispatcher.Instance;
        var packageViewHostService = CreatePackageViewHostService();
        await packageViewHostService.ApplyPackageDeltaAsync([package], [firstSource]);
        await using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService,
            uiDispatcher: dispatcher
        );
        var originalBoundary = Assert.IsType<HostedPackageViewBoundary>(
            harness.ViewModel.MiddlePanel.HostedView
        );
        var originalView = Assert.IsAssignableFrom<Control>(originalBoundary.HostedView);
        File.WriteAllText(
            Path.Combine(
                packageSourceFolder,
                ShellLifecycleTestPackageModule.NavigationGatePathFileName
            ),
            navigationGatePath
        );
        File.WriteAllText(Path.Combine(packageSourceFolder, "replacement-content"), string.Empty);
        File.WriteAllText(Path.Combine(packageSourceFolder, ShellLifecycleTestPackageModule.PrepareChatFileName),
            acceptsNavigation.ToString());
        var replacementSource = RuntimeContractTestData.Snapshot(
            "agent",
            PackageSourceKind.Dev,
            packageSourceFolder
        );

        // A snapshot may arrive off-thread; both generations' controls still belong to the shell.
        var apply = Task.Run(() => harness.ViewModel.ApplyPackageLifecycleSnapshotAsync(
            CreateRuntimeSnapshot([package], [replacementSource], generation: 2),
            [replacementSource],
            ["agent"]
        ));
        try
        {
            await WaitForConditionAsync(() => File.Exists(navigationGatePath + ".started"));

            Assert.False(apply.IsCompleted);
            Assert.Same(originalBoundary, harness.ViewModel.MiddlePanel.HostedView);
            Assert.Same(originalView, packageViewHostService.GetOrCreateView("agent.chat"));
            Assert.False(
                Assert.IsType<bool>(
                    originalView
                        .GetType()
                        .GetProperty(nameof(ShellLifecycleThreadAffinedPackageView.IsDisposed))
                        ?.GetValue(originalView)
                )
            );

            File.WriteAllText(navigationGatePath + ".release", string.Empty);
            if (!acceptsNavigation)
            {
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => apply);
                Assert.Contains("rejected navigation", failure.Message);
                Assert.Same(originalBoundary, harness.ViewModel.MiddlePanel.HostedView);
                Assert.Same(originalView, packageViewHostService.GetOrCreateView("agent.chat"));
                return;
            }
            await apply.WaitAsync(TimeSpan.FromSeconds(5));
            await packageViewHostService
                .WaitForRetirementsAsync()
                .WaitAsync(TimeSpan.FromSeconds(5));

            var replacementBoundary = Assert.IsType<HostedPackageViewBoundary>(
                harness.ViewModel.MiddlePanel.HostedView
            );
            Assert.NotSame(originalBoundary, replacementBoundary);
            Assert.NotSame(originalView, replacementBoundary.HostedView);
            var replacement = Assert.IsAssignableFrom<Control>(replacementBoundary.HostedView);
            Assert.Equal(uiThreadId, replacement.GetType()
                .GetProperty(nameof(ShellLifecycleThreadAffinedPackageView.OwnerThreadId))!.GetValue(replacement));
            Assert.Equal(true, replacement.GetType().GetProperty(nameof(ShellLifecyclePreparedChatView.Presented))!.GetValue(replacement));
            Assert.True(
                Assert.IsType<bool>(
                    originalView
                        .GetType()
                        .GetProperty(nameof(ShellLifecycleThreadAffinedPackageView.IsDisposed))
                        ?.GetValue(originalView)
                )
            );
            Assert.Equal(uiThreadId, originalView.GetType()
                .GetProperty(nameof(ShellLifecycleThreadAffinedPackageView.DisposeThreadId))!.GetValue(originalView));
        }
        finally
        {
            File.WriteAllText(navigationGatePath + ".release", string.Empty);
        }
    });

    [Fact]
    public async Task ApplyPackageLifecycleSnapshotAsync_CancellationDuringAuxiliaryRefreshPreservesCommittedShellSuccess()
    {
        using var harness = CreateHarness(new EmptyRuntimeApiClientFactory());
        using var cancellation = new CancellationTokenSource();
        var auxiliaryRefreshStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var apply = harness.ViewModel.ApplyPackageLifecycleSnapshotAsync(
            CreateRuntimeSnapshot([], [], generation: 2),
            [],
            retryDisabledPackageIds: null,
            cancellationToken: cancellation.Token,
            refreshAuxiliaryPackageViewsAsync: async operationCancellation =>
            {
                auxiliaryRefreshStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, operationCancellation);
            });
        await auxiliaryRefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Empty(harness.ViewModel.ListHotbarViews());
        Assert.Equal("No packages loaded", harness.ViewModel.SyncStatusText);
        cancellation.Cancel();

        await apply.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(harness.ViewModel.ListHotbarViews());
        Assert.Equal("No packages loaded", harness.ViewModel.SyncStatusText);
    }

    [Fact]
    public Task SelectedRuntimeBackedChat_RemainsPreparedAcrossInstallUpdateRemoveRetryAndRefresh()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = CreateTempDirectory();
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        File.WriteAllText(
            Path.Combine(
                packageSourceFolder,
                ShellLifecycleTestPackageModule.InvokeRuntimeDuringNavigationMarkerFileName),
            string.Empty);
        var runtimeHandler = new PackageRuntimePingHandler();
        using var runtimeTransport = new RuntimeClientTransport(
            () => new RuntimeConnectionInfo(new Uri("http://127.0.0.1:5199"), "test-token"),
            runtimeHandler);
        var packageViewHostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(),
            [],
            [],
            [],
            sessionFolder: null,
            getRuntimeConnectionInfo: runtimeTransport.GetConnectionInfo,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync);
        await using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService,
            uiDispatcher: AvaloniaUiDispatcher.Instance,
            initialState: new ShellState(),
            initialViews: []);
        Assert.False(harness.ViewModel.HasMiddleSelection);
        Assert.Equal("WELCOME", harness.ViewModel.MiddlePanel.Title);
        var package = CreateActiveAgentPackage();

        async Task ApplyAsync(
            ActivePackageDescriptor activePackage,
            PackageUiSnapshotDescriptor source,
            long generation,
            IReadOnlyCollection<string>? retryPackageIds = null)
        {
            var expectedInvocations = runtimeHandler.RpcRequestCount + 1;
            await harness.ViewModel.ApplyPackageLifecycleSnapshotAsync(
                CreateRuntimeSnapshot([activePackage], [source], generation),
                [source],
                retryPackageIds).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(expectedInvocations, runtimeHandler.RpcRequestCount);
            Assert.True(harness.ViewModel.HasMiddleSelection);
            Assert.Equal("agent.chat", Assert.Single(harness.ViewModel.MiddleBar.Items, item => item.IsSelected).Id);
            Assert.Equal("agent.chat", harness.ViewModel.MiddlePanel.ActiveViewId);
            var boundary = Assert.IsType<HostedPackageViewBoundary>(harness.ViewModel.MiddlePanel.HostedView);
            Assert.Equal("agent.chat", GetViewId(Assert.IsAssignableFrom<Control>(boundary.HostedView)));
        }

        var installSource = RuntimeContractTestData.Snapshot(
            "agent",
            PackageSourceKind.Dev,
            packageSourceFolder);
        await ApplyAsync(package, installSource, generation: 1, ["agent"]);
        var installedView = Assert.IsType<HostedPackageViewBoundary>(
            harness.ViewModel.MiddlePanel.HostedView).HostedView;

        File.WriteAllText(Path.Combine(packageSourceFolder, "updated-content"), string.Empty);
        var updateSource = RuntimeContractTestData.Snapshot(
            "agent",
            PackageSourceKind.Dev,
            packageSourceFolder);
        var updatedPackage = package with { Version = "2.0.0" };
        await ApplyAsync(updatedPackage, updateSource, generation: 2, ["agent"]);
        Assert.NotSame(
            installedView,
            Assert.IsType<HostedPackageViewBoundary>(harness.ViewModel.MiddlePanel.HostedView).HostedView);

        await ApplyAsync(updatedPackage, updateSource, generation: 3);

        var requestsBeforeRemove = runtimeHandler.RpcRequestCount;
        await harness.ViewModel.ApplyPackageLifecycleSnapshotAsync(
            CreateRuntimeSnapshot([], [], generation: 4),
            []).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(requestsBeforeRemove, runtimeHandler.RpcRequestCount);
        Assert.False(harness.ViewModel.HasMiddleSelection);

        await ApplyAsync(updatedPackage, updateSource, generation: 5, ["agent"]);

        File.WriteAllText(
            Path.Combine(
                packageSourceFolder,
                ShellLifecycleTestPackageModule.ThrowNavigationMarkerFileName),
            string.Empty);
        File.WriteAllText(Path.Combine(packageSourceFolder, "rejected-content"), string.Empty);
        var rejectedSource = RuntimeContractTestData.Snapshot(
            "agent",
            PackageSourceKind.Dev,
            packageSourceFolder);
        var stagedBeforeRejection = harness.StagingSurface.StagedViews.Count;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.ViewModel.ApplyPackageLifecycleSnapshotAsync(
                CreateRuntimeSnapshot([updatedPackage], [rejectedSource], generation: 6),
                [rejectedSource],
                ["agent"]));
        var rejectedView = Assert.Single(
            harness.StagingSurface.StagedViews.Skip(stagedBeforeRejection));
        await packageViewHostService.WaitForRetirementsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var requestsBeforeRetiredCall = runtimeHandler.RpcRequestCount;

        var retiredCall = Assert.IsAssignableFrom<Task>(rejectedView.GetType()
            .GetMethod(nameof(ShellLifecycleThreadAffinedPackageView.InvokeRuntimePingAsync))!
            .Invoke(rejectedView, [CancellationToken.None]));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => retiredCall);
        Assert.Equal(requestsBeforeRetiredCall, runtimeHandler.RpcRequestCount);

        File.Delete(Path.Combine(
            packageSourceFolder,
            ShellLifecycleTestPackageModule.ThrowNavigationMarkerFileName));
        File.WriteAllText(Path.Combine(packageSourceFolder, "recovered-content"), string.Empty);
        var recoveredSource = RuntimeContractTestData.Snapshot(
            "agent",
            PackageSourceKind.Dev,
            packageSourceFolder);
        await ApplyAsync(updatedPackage, recoveredSource, generation: 7, ["agent"]);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RetainedRuntimeBackedChat_KeepsVisibleBoundaryAndExactRpcAcrossDevAddRemove(bool exactSourceAuthority)
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var root = CreateTempDirectory();
        var folder = CreateAppPackageSource(root, "agent");
        File.WriteAllText(Path.Combine(folder, ShellLifecycleTestPackageModule.InvokeRuntimeDuringNavigationMarkerFileName), "");
        var projectFolder = CreateAppPackageSource(Path.Combine(root, "project"), "project");
        File.WriteAllText(Path.Combine(projectFolder, ShellLifecycleTestPackageModule.SkipViewMarkerFileName), "");
        var handler = new PackageRuntimePingHandler();
        using var transport = new RuntimeClientTransport(() => new RuntimeConnectionInfo(new Uri("http://127.0.0.1:5199"), "test-token"), handler);
        var host = TestAppPackageHost.Create(new AppPackageViewRegistry(), [], [], [], null,
            getRuntimeConnectionInfo: transport.GetConnectionInfo, downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync);
        await using var harness = CreateHarness(root, new ThrowingRuntimeApiClientFactory(), host, host, uiDispatcher: AvaloniaUiDispatcher.Instance);
        var builder = CreateActiveAgentPackage();
        var project = builder with { PackageId = "project", DisplayName = "Project", Views = [] };
        var source = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, folder) with
        { ActivationFingerprint = new('a', 64), PolicySubject = exactSourceAuthority ? new("agent", "1.0.0", new('c', 64)) : null };
        var projectSource = RuntimeContractTestData.Snapshot("project", PackageSourceKind.Dev, projectFolder) with { ActivationFingerprint = new('b', 64), SessionGeneration = 2 };
        await harness.ViewModel.ApplyPackageLifecycleSnapshotAsync(CreateRuntimeSnapshot([builder], [source], 1), [source]);
        var boundary = Assert.IsType<HostedPackageViewBoundary>(harness.ViewModel.MiddlePanel.HostedView);
        var view = boundary.HostedView!;
        var staged = harness.StagingSurface.StagedViews.Count;
        Assert.Equal(1, handler.RpcRequestCount);
        source = source with { SessionGeneration = 2 };
        await harness.ViewModel.ApplyPackageLifecycleSnapshotAsync(CreateRuntimeSnapshot([builder, project], [source, projectSource], 2), [source, projectSource]);
        await host.WaitForRetirementsAsync();
        Assert.Same(boundary, harness.ViewModel.MiddlePanel.HostedView);
        Assert.Same(view, boundary.HostedView);
        Assert.Equal(staged, harness.StagingSurface.StagedViews.Count);
        Assert.Equal(1, handler.RpcRequestCount);
        source = source with { SessionGeneration = 3 };
        await harness.ViewModel.ApplyPackageLifecycleSnapshotAsync(CreateRuntimeSnapshot([builder], [source], 3), [source]);
        await host.WaitForRetirementsAsync();
        Assert.Same(boundary, harness.ViewModel.MiddlePanel.HostedView);
        Assert.Equal(staged, harness.StagingSurface.StagedViews.Count);
        var ping = (Task)view.GetType().GetMethod(nameof(ShellLifecycleThreadAffinedPackageView.InvokeRuntimePingAsync))!.Invoke(view, [CancellationToken.None])!;
        await ping;
        Assert.Equal(2, handler.RpcRequestCount);
        Assert.Equal(exactSourceAuthority ? [1L, 2L] : new long[] { 1L, 2L, 2L, 3L }, handler.OpenGenerations.ToArray());
    });

    [Fact]
    public Task ApplyPackageLifecycleSnapshotAsync_StagesAllSelectionsBeforeExactOnceAttachmentAwareNavigation()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = CreateTempDirectory();
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var activityPath = Path.Combine(rootPath, "navigation-activity");
        var package = CreateActiveAgentPackage();
        var firstSource = RuntimeContractTestData.Snapshot(
            "agent",
            PackageSourceKind.Dev,
            packageSourceFolder
        );
        var packageViewHostService = CreatePackageViewHostService();
        await packageViewHostService.ApplyPackageDeltaAsync([package], [firstSource]);
        await using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService,
            uiDispatcher: AvaloniaUiDispatcher.Instance
        );
        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.workspaces"));
        File.WriteAllText(
            Path.Combine(
                packageSourceFolder,
                ShellLifecycleTestPackageModule.NavigationActivityPathFileName
            ),
            activityPath
        );
        File.WriteAllText(
            Path.Combine(
                packageSourceFolder,
                ShellLifecycleTestPackageModule.WaitForAttachmentMarkerFileName
            ),
            string.Empty
        );
        File.WriteAllText(Path.Combine(packageSourceFolder, "replacement-content"), string.Empty);
        var replacementSource = RuntimeContractTestData.Snapshot(
            "agent",
            PackageSourceKind.Dev,
            packageSourceFolder
        );

        await harness
            .ViewModel.ApplyPackageLifecycleSnapshotAsync(
                CreateRuntimeSnapshot([package], [replacementSource], generation: 2),
                [replacementSource],
                ["agent"]
            )
            .WaitAsync(TimeSpan.FromSeconds(5));

        var activity = File.ReadAllLines(activityPath);
        Assert.Equal(1, activity.Count(line => line == "navigation-started:agent.chat"));
        Assert.Equal(1, activity.Count(line => line == "navigation-completed:agent.chat"));
        Assert.Equal(1, activity.Count(line => line == "navigation-started:agent.workspaces"));
        Assert.Equal(1, activity.Count(line => line == "navigation-completed:agent.workspaces"));
        Assert.True(
            Array.IndexOf(activity, "loaded")
                < Array.IndexOf(activity, "navigation-started:agent.chat")
        );
        Assert.Equal(2, harness.StagingSurface.MaximumStagedViewCount);
        Assert.Equal(2, harness.StagingSurface.StagedViews.Count);
        Assert.Empty(harness.StagingSurface.ActiveViews);
        Assert.Same(
            harness.StagingSurface.StagedViews.Single(view => GetViewId(view) == "agent.chat"),
            Assert
                .IsType<HostedPackageViewBoundary>(harness.ViewModel.MiddlePanel.HostedView)
                .HostedView
        );
        Assert.Same(
            harness.StagingSurface.StagedViews.Single(view =>
                GetViewId(view) == "agent.workspaces"
            ),
            Assert
                .IsType<HostedPackageViewBoundary>(harness.ViewModel.RightTopPanel.HostedView)
                .HostedView
        );
    });

    [Fact]
    public Task ApplyPackageLifecycleSnapshotAsync_WhenAttachmentAwareNavigationFails_DetachesAndDisposesCandidate()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = CreateTempDirectory();
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var activityPath = Path.Combine(rootPath, "navigation-activity");
        var package = CreateActiveAgentPackage();
        var firstSource = RuntimeContractTestData.Snapshot(
            "agent",
            PackageSourceKind.Dev,
            packageSourceFolder
        );
        var packageViewHostService = CreatePackageViewHostService();
        await packageViewHostService.ApplyPackageDeltaAsync([package], [firstSource]);
        await using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService,
            uiDispatcher: AvaloniaUiDispatcher.Instance
        );
        var originalBoundary = Assert.IsType<HostedPackageViewBoundary>(
            harness.ViewModel.MiddlePanel.HostedView
        );
        var originalView = Assert.IsAssignableFrom<Control>(originalBoundary.HostedView);
        File.WriteAllText(
            Path.Combine(
                packageSourceFolder,
                ShellLifecycleTestPackageModule.NavigationActivityPathFileName
            ),
            activityPath
        );
        File.WriteAllText(
            Path.Combine(
                packageSourceFolder,
                ShellLifecycleTestPackageModule.WaitForAttachmentMarkerFileName
            ),
            string.Empty
        );
        File.WriteAllText(
            Path.Combine(
                packageSourceFolder,
                ShellLifecycleTestPackageModule.ThrowNavigationMarkerFileName
            ),
            string.Empty
        );
        File.WriteAllText(Path.Combine(packageSourceFolder, "replacement-content"), string.Empty);
        var replacementSource = RuntimeContractTestData.Snapshot(
            "agent",
            PackageSourceKind.Dev,
            packageSourceFolder
        );

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.ViewModel.ApplyPackageLifecycleSnapshotAsync(
                CreateRuntimeSnapshot([package], [replacementSource], generation: 2),
                [replacementSource],
                ["agent"]
            )
        );

        Assert.Contains("requested navigation failure", error.Message, StringComparison.Ordinal);
        var candidateView = Assert.Single(harness.StagingSurface.StagedViews);
        await packageViewHostService.WaitForRetirementsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(originalBoundary, harness.ViewModel.MiddlePanel.HostedView);
        Assert.Same(originalView, packageViewHostService.GetOrCreateView("agent.chat"));
        Assert.False(GetIsDisposed(originalView));
        Assert.True(GetIsDisposed(candidateView));
        Assert.Null(candidateView.Parent);
        Assert.Empty(harness.StagingSurface.ActiveViews);
        Assert.Equal(
            1,
            File.ReadAllLines(activityPath).Count(line => line == "navigation-started:agent.chat")
        );
    });

    [Fact]
    public Task ApplyPackageLifecycleSnapshotAsync_WhenAttachmentAwareNavigationIsCancelled_DetachesAndPreservesCurrentGeneration()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = CreateTempDirectory();
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var navigationGatePath = Path.Combine(rootPath, "navigation-gate");
        var package = CreateActiveAgentPackage();
        var firstSource = RuntimeContractTestData.Snapshot(
            "agent",
            PackageSourceKind.Dev,
            packageSourceFolder
        );
        var packageViewHostService = CreatePackageViewHostService();
        await packageViewHostService.ApplyPackageDeltaAsync([package], [firstSource]);
        await using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService,
            uiDispatcher: AvaloniaUiDispatcher.Instance
        );
        var originalBoundary = Assert.IsType<HostedPackageViewBoundary>(
            harness.ViewModel.MiddlePanel.HostedView
        );
        var originalView = Assert.IsAssignableFrom<Control>(originalBoundary.HostedView);
        File.WriteAllText(
            Path.Combine(
                packageSourceFolder,
                ShellLifecycleTestPackageModule.NavigationGatePathFileName
            ),
            navigationGatePath
        );
        File.WriteAllText(
            Path.Combine(
                packageSourceFolder,
                ShellLifecycleTestPackageModule.WaitForAttachmentMarkerFileName
            ),
            string.Empty
        );
        File.WriteAllText(Path.Combine(packageSourceFolder, "replacement-content"), string.Empty);
        var replacementSource = RuntimeContractTestData.Snapshot(
            "agent",
            PackageSourceKind.Dev,
            packageSourceFolder
        );
        using var cancellation = new CancellationTokenSource();

        var apply = harness.ViewModel.ApplyPackageLifecycleSnapshotAsync(
            CreateRuntimeSnapshot([package], [replacementSource], generation: 2),
            [replacementSource],
            ["agent"],
            cancellation.Token
        );
        try
        {
            await WaitForConditionAsync(() => File.Exists(navigationGatePath + ".started"));
            var candidateView = Assert.Single(harness.StagingSurface.StagedViews);
            Assert.Single(harness.StagingSurface.ActiveViews);

            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => apply);
            await packageViewHostService
                .WaitForRetirementsAsync()
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(originalBoundary, harness.ViewModel.MiddlePanel.HostedView);
            Assert.Same(originalView, packageViewHostService.GetOrCreateView("agent.chat"));
            Assert.False(GetIsDisposed(originalView));
            Assert.True(GetIsDisposed(candidateView));
            Assert.Null(candidateView.Parent);
            Assert.Empty(harness.StagingSurface.ActiveViews);
        }
        finally
        {
            File.WriteAllText(navigationGatePath + ".release", string.Empty);
        }
    });

    [Fact]
    public Task AutomaticPackageRecoveryLifecycle_PreservesLayoutAndSelectedViews()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        await using var harness = CreateActivePackageHarness();
        harness.ViewModel.MovePackageView("agent.workspaces", RailPlacement.LeftTop, 0);

        Assert.True(harness.ViewModel.HasLeftTopPanelContent);
        Assert.True(harness.ViewModel.HasMiddleSelection);
        Assert.False(harness.ViewModel.IsViewInHotbar("agent.subsessions"));

        await harness.ViewModel.ApplyPackageLifecycleSnapshotAsync(
            harness.RuntimeSnapshot!,
            harness.PackageSources!,
            AppPackageQuarantineRetryIntent.ForAutomaticPackageRecovery("agent")
        );

        var hotbarViews = harness.ViewModel.ListHotbarViews();
        Assert.True(harness.ViewModel.HasLeftTopPanelContent);
        Assert.True(harness.ViewModel.HasMiddleSelection);
        Assert.False(harness.ViewModel.IsViewInHotbar("agent.subsessions"));
        Assert.Equal(333, harness.ViewModel.LeftPanelWidth);
        Assert.Equal(444, harness.ViewModel.RightPanelWidth);
        Assert.Contains(
            hotbarViews,
            view =>
                view.ViewId == "agent.workspaces"
                && view.Placement == PackageViewPlacement.LeftTop
                && view.IsOpen
        );
        Assert.Contains(
            hotbarViews,
            view =>
                view.ViewId == "agent.chat"
                && view.Placement == PackageViewPlacement.Middle
                && view.IsOpen
        );
        Assert.DoesNotContain(hotbarViews, view => view.ViewId == "agent.subsessions");
        Assert.Contains(
            GetPackageMenuGroups(harness.ViewModel),
            group => group.Id == "package:agent"
        );
        Assert.Equal("1 package(s) active", harness.ViewModel.SyncStatusText);
    });

    [Fact]
    public async Task ShellPackageLifecyclePresenter_PreparedCommitRebuildsItemsWithoutRenavigatingStabilizedSelection()
    {
        var packageViewHostService = CreateRegisteredPackageViewHostService(
            ("agent", "agent.chat"),
            ("tools", "tools.dashboard")
        );
        try
        {
            var shellState = new ShellState
            {
                HasInitializedLayout = true,
                ViewPlacements = new Dictionary<string, RailPlacement>
                {
                    ["agent.chat"] = RailPlacement.Middle,
                    ["tools.dashboard"] = RailPlacement.Middle,
                },
                SelectedMiddleViewId = "tools.dashboard",
            };
            var viewsById = new Dictionary<string, ShellPackageView>(
                StringComparer.OrdinalIgnoreCase
            )
            {
                ["agent.chat"] = new(
                    "agent.chat",
                    "agent",
                    "Agent",
                    "1.0.0",
                    "Chat",
                    "A",
                    RailPlacement.Middle,
                    PackageReadinessState.Ready,
                    ShowInHotbarByDefault: true,
                    PackageGlyph: "A"
                ),
                ["tools.dashboard"] = new(
                    "tools.dashboard",
                    "tools",
                    "Tools",
                    "1.0.0",
                    "Dashboard",
                    "T",
                    RailPlacement.Middle,
                    PackageReadinessState.Ready,
                    ShowInHotbarByDefault: true,
                    PackageGlyph: "T"
                ),
            };
            var middleBar = new PackageIconBarViewModel(
                RailPlacement.Middle,
                Orientation.Horizontal,
                (_, _, _) => { },
                _ => ValueTask.FromResult(false),
                _ => false
            );
            var middlePanel = new ShellPanelViewModel();
            var selectionPresenter = new ShellSelectionPresenter();
            var panelContentPresenter = new ShellPanelContentPresenter(
                packageViewHostService,
                [],
                []
            );
            var navigatedViewIds = new List<string>();
            var railCollectionPresenter = new ShellRailCollectionPresenter(
                viewsById,
                shellState,
                selectionPresenter,
                panelContentPresenter,
                CreateShellItem,
                navigatedViewIds.Add,
                _ => { }
            );
            var slots = new[]
            {
                new ShellPlacementSlot(RailPlacement.Middle, middleBar, middlePanel, _ => { }),
            };
            var lifecyclePresenter = new ShellPackageLifecyclePresenter(
                new ShellCompositionService(),
                viewsById,
                shellState,
                [],
                [],
                _ => { },
                (createHostedViews, stabilizedViewIds) =>
                    railCollectionPresenter.Rebuild(slots, createHostedViews, stabilizedViewIds),
                () => { },
                _ => middlePanel.ClearRetainedViews(),
                impactedPackageIds => railCollectionPresenter.RefreshPackageMetadata(
                    slots,
                    impactedPackageIds)
            );
            railCollectionPresenter.Rebuild(slots, createHostedViews: true);
            var originalHostedBoundary = Assert.IsType<HostedPackageViewBoundary>(
                middlePanel.HostedView
            );
            var originalHostedView = Assert.IsType<DisposablePackageView>(
                originalHostedBoundary.HostedView
            );
            var originalToolsItem = Assert.Single(
                middleBar.Items,
                item => item.Id == "tools.dashboard"
            );
            var originalAgentItem = Assert.Single(middleBar.Items, item => item.Id == "agent.chat");
            Assert.Equal(["tools.dashboard"], navigatedViewIds);

            var presentation = lifecyclePresenter.PrepareLifecycleChanges([
                CreateActiveAgentPackage() with
                {
                    Version = "1.0.1",
                },
                CreateActiveToolsPackage(),
            ]);
            lifecyclePresenter.CommitPreparedLifecycleChanges(
                presentation,
                new HashSet<string>(["tools.dashboard"], StringComparer.OrdinalIgnoreCase)
            );

            Assert.NotSame(originalHostedBoundary, middlePanel.HostedView);
            Assert.False(originalHostedView.IsDisposed);
            Assert.NotSame(
                originalToolsItem,
                Assert.Single(middleBar.Items, item => item.Id == "tools.dashboard")
            );
            Assert.NotSame(
                originalAgentItem,
                Assert.Single(middleBar.Items, item => item.Id == "agent.chat")
            );
            Assert.True(selectionPresenter.HasMiddleSelection);
            Assert.Equal(["tools.dashboard"], navigatedViewIds);

            var hostedViewAfterLifecycleCommit = middlePanel.HostedView;
            Assert.True(middlePanel.StageHostedView("tools.dashboard"));
            var stagedView = Assert.Single(
                middlePanel.HostedViews,
                view => view.ViewId == "tools.dashboard");
            lifecyclePresenter.ApplyPackageMetadata([
                CreateActiveAgentPackage() with { Version = "1.0.1" },
                CreateActiveToolsPackage() with { Readiness = PackageReadinessState.Degraded },
            ]);

            Assert.Same(hostedViewAfterLifecycleCommit, middlePanel.HostedView);
            Assert.True(stagedView.IsStaged);
            Assert.Equal("PACKAGE DEGRADED", middlePanel.Summary);
            Assert.Contains("Readiness: Degraded", middlePanel.Lines);
            Assert.Equal(["tools.dashboard"], navigatedViewIds);
        }
        finally
        {
            await packageViewHostService.DisposeAsync();
        }
    }

    [Fact]
    public Task ApplyPackageLifecycleChangesAsync_WhenPackageRepeatedlyReinstalled_DoesNotDuplicateHotbarViews()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = CreateTempDirectory();
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var packageSource = RuntimeContractTestData.Snapshot(
            "agent",
            PackageSourceKind.Dev,
            packageSourceFolder
        );
        var runtimeApiClientFactory = new MutableRuntimeApiClientFactory
        {
            ActivePackages = [CreateActiveAgentPackage()],
            PackageSources = [packageSource],
        };
        var packageViewHostService = CreatePackageViewHostService();
        await using var harness = CreateHarness(
            rootPath,
            runtimeApiClientFactory,
            packageViewHostService,
            packageViewHostService,
            uiDispatcher: AvaloniaUiDispatcher.Instance
        );

        for (var index = 0; index < 3; index++)
        {
            runtimeApiClientFactory.ActivePackages = [];
            runtimeApiClientFactory.PackageSources = [];
            await harness.ViewModel.ApplyPackageLifecycleSnapshotAsync(
                CreateRuntimeSnapshot([], [], index * 2 + 2),
                [],
                ["agent"]
            );

            runtimeApiClientFactory.ActivePackages = [CreateActiveAgentPackage()];
            runtimeApiClientFactory.PackageSources = [packageSource];
            await harness.ViewModel.ApplyPackageLifecycleSnapshotAsync(
                CreateRuntimeSnapshot([CreateActiveAgentPackage()], [packageSource], index * 2 + 3),
                [packageSource],
                ["agent"]
            );
        }

        var hotbarViewIds = harness
            .ViewModel.ListHotbarViews()
            .Select(view => view.ViewId)
            .ToArray();

        Assert.Equal(
            hotbarViewIds.Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            hotbarViewIds.Length
        );
        Assert.Single(
            hotbarViewIds,
            viewId => string.Equals(viewId, "agent.chat", StringComparison.OrdinalIgnoreCase)
        );
        Assert.Single(
            hotbarViewIds,
            viewId => string.Equals(viewId, "agent.workspaces", StringComparison.OrdinalIgnoreCase)
        );
        Assert.DoesNotContain(
            hotbarViewIds,
            viewId => string.Equals(viewId, "agent.subsessions", StringComparison.OrdinalIgnoreCase)
        );
    });

    [Fact]
    public void MovePackageView_WhenSelectedMiddleViewMovesOut_SelectsFirstRemainingMiddleView()
    {
        var rootPath = CreateTempDirectory();
        var packageViewHostService = CreateRegisteredPackageViewHostService(("agent", "agent.chat"), ("agent", "agent.workspaces"));
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService
        );

        harness.ViewModel.MovePackageView("agent.workspaces", RailPlacement.Middle, 1);
        Assert.Contains(
            harness.ViewModel.ListHotbarViews(),
            view =>
                view.ViewId == "agent.workspaces"
                && view.Placement == PackageViewPlacement.Middle
                && view.IsOpen
        );

        harness.ViewModel.MovePackageView("agent.workspaces", RailPlacement.RightTop, 0);

        var hotbarViews = harness.ViewModel.ListHotbarViews();
        Assert.True(harness.ViewModel.HasMiddleSelection);
        Assert.Contains(
            hotbarViews,
            view =>
                view.ViewId == "agent.chat"
                && view.Placement == PackageViewPlacement.Middle
                && view.IsOpen
        );
        Assert.Contains(
            hotbarViews,
            view =>
                view.ViewId == "agent.workspaces"
                && view.Placement == PackageViewPlacement.RightTop
                && view.IsOpen
        );
        Assert.DoesNotContain(
            hotbarViews,
            view =>
                view.ViewId == "agent.workspaces" && view.Placement == PackageViewPlacement.Middle
        );
        Assert.True(harness.ViewModel.MiddlePanel.HasHostedView);
        Assert.False(harness.ViewModel.MiddlePanel.ShowFallbackLines);
        AssertHostedView<DisposablePackageView>(harness.ViewModel.MiddlePanel.HostedView);
    }

    [Fact]
    public async Task MovePackageView_WhenSelectedHostedViewMovesBetweenSideRails_ClearsPreviousPanelBeforeReusingCachedView()
    {
        var rootPath = CreateTempDirectory();
        var packageViewHostService = CreateRegisteredPackageViewHostService(
            ("agent", "agent.chat"),
            ("agent", "agent.workspaces")
        );
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService
        );
        Assert.True(await harness.ViewModel.OpenPackageViewPanelAsync("agent.workspaces"));
        var hostedView = AssertHostedView<DisposablePackageView>(
            harness.ViewModel.RightTopPanel.HostedView
        );

        harness.ViewModel.MovePackageView("agent.workspaces", RailPlacement.LeftTop, 0);

        Assert.Equal("agent.workspaces", harness.ViewModel.LeftTopPanel.ActiveViewId);
        Assert.Same(
            hostedView,
            AssertHostedView<DisposablePackageView>(harness.ViewModel.LeftTopPanel.HostedView)
        );
        Assert.Null(harness.ViewModel.RightTopPanel.ActiveViewId);
        Assert.False(harness.ViewModel.RightTopPanel.HasHostedView);

        harness.ViewModel.MovePackageView("agent.workspaces", RailPlacement.RightTop, 0);

        Assert.Equal("agent.workspaces", harness.ViewModel.RightTopPanel.ActiveViewId);
        Assert.Same(
            hostedView,
            AssertHostedView<DisposablePackageView>(harness.ViewModel.RightTopPanel.HostedView)
        );
        Assert.Null(harness.ViewModel.LeftTopPanel.ActiveViewId);
        Assert.False(harness.ViewModel.LeftTopPanel.HasHostedView);
    }

    [Fact]
    public async Task PackageFaulted_PreservesPackageViewsAndLayoutForSessionQuarantine()
    {
        var rootPath = CreateTempDirectory();
        var packageViewHostService = CreateRegisteredPackageViewHostService(
            ("agent", "agent.chat"),
            ("agent", "agent.workspaces")
        );
        using var harness = CreateHarness(
            rootPath,
            new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService
        );

        await packageViewHostService.DisablePackageAsync(
            "agent",
            "Hosted view failed.",
            PackageFailureOrigin.AppHostedView
        );

        Assert.Single(GetPackageMenuGroups(harness.ViewModel));
        Assert.Equal(2, harness.ViewModel.ListHotbarViews().Count);
        Assert.True(harness.ViewModel.HasMiddleSelection);
        Assert.True(Assert.IsType<HostedPackageViewBoundary>(
            harness.ViewModel.MiddlePanel.HostedView).IsFaulted);
    }

    [Fact]
    public void LifecycleProjection_PreservesQuarantinedLayoutOnlyWhilePackageRemainsRuntimeActive()
    {
        var package = CreateActiveAgentPackage();
        var state = new ShellState
        {
            HasInitializedLayout = true,
            SelectedMiddleViewId = "agent.chat",
            ViewPlacements = new Dictionary<string, RailPlacement>(StringComparer.OrdinalIgnoreCase)
            {
                ["agent.chat"] = RailPlacement.Middle,
            },
            ViewOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["agent.chat"] = 3,
            },
        };
        var composition = new ShellCompositionService();
        var initial = composition.Compose(
            [package],
            state,
            systemStatus: null,
            warnings: [],
            errors: [],
            ShellNormalizationPolicy.AuthoritativeRuntimeSnapshot);
        var views = initial.PackageViews.ToDictionary(
            view => view.ViewId,
            StringComparer.OrdinalIgnoreCase);
        var presenter = new ShellPackageLifecyclePresenter(
            composition,
            views,
            state,
            [],
            [],
            _ => { },
            (_, _) => { },
            () => { },
            isPackageAppUiQuarantined: packageId => packageId == "agent");

        var quarantined = presenter.PrepareLifecycleChanges(
            activePackages: [],
            runtimeActivePackages: [package]);

        Assert.Equal(initial.PackageViews.Count, quarantined.Snapshot.PackageViews.Count);
        Assert.Contains(
            quarantined.Snapshot.PackageViews,
            view => view.ViewId == "agent.chat");
        Assert.Equal("agent.chat", quarantined.Snapshot.State.SelectedMiddleViewId);
        Assert.Equal(RailPlacement.Middle, quarantined.Snapshot.State.ViewPlacements["agent.chat"]);
        Assert.Equal(3, quarantined.Snapshot.State.ViewOrder["agent.chat"]);
        Assert.Empty(quarantined.SelectedViewIds);

        var uninstalled = presenter.PrepareLifecycleChanges(
            activePackages: [],
            runtimeActivePackages: []);

        Assert.Empty(uninstalled.Snapshot.PackageViews);
        Assert.Null(uninstalled.Snapshot.State.SelectedMiddleViewId);
        Assert.Empty(uninstalled.Snapshot.State.ViewPlacements);
        Assert.Empty(uninstalled.Snapshot.State.ViewOrder);
    }

    [Fact]
    public async Task MovePackageView_WhenMovedForwardWithinSameBar_UsesTargetIndexAfterRemoval()
    {
        using var harness = CreateHarness();
        Assert.True(
            await harness.ViewModel.AddPackageViewToHotbarAsync(
                "agent.workspaces",
                PackageViewPlacement.Middle,
                1
            )
        );
        Assert.True(
            await harness.ViewModel.AddPackageViewToHotbarAsync(
                "agent.subsessions",
                PackageViewPlacement.Middle,
                2
            )
        );

        harness.ViewModel.MovePackageView("agent.chat", RailPlacement.Middle, 2);

        Assert.Equal(
            ["agent.workspaces", "agent.subsessions", "agent.chat"],
            GetMiddleHotbarOrder(harness.ViewModel)
        );
    }

    [Fact]
    public async Task MovePackageView_WhenDroppedIntoSameSlotWithinSameBar_DoesNotReorder()
    {
        using var harness = CreateHarness();
        Assert.True(
            await harness.ViewModel.AddPackageViewToHotbarAsync(
                "agent.workspaces",
                PackageViewPlacement.Middle,
                1
            )
        );
        Assert.True(
            await harness.ViewModel.AddPackageViewToHotbarAsync(
                "agent.subsessions",
                PackageViewPlacement.Middle,
                2
            )
        );

        harness.ViewModel.MovePackageView("agent.workspaces", RailPlacement.Middle, 1);

        Assert.Equal(
            ["agent.chat", "agent.workspaces", "agent.subsessions"],
            GetMiddleHotbarOrder(harness.ViewModel)
        );
    }

    [Fact]
    public async Task MovePackageView_WhenMovedUpWithinSameBar_PreservesRequestedTargetIndex()
    {
        using var harness = CreateHarness();
        Assert.True(
            await harness.ViewModel.AddPackageViewToHotbarAsync(
                "agent.workspaces",
                PackageViewPlacement.Middle,
                1
            )
        );
        Assert.True(
            await harness.ViewModel.AddPackageViewToHotbarAsync(
                "agent.subsessions",
                PackageViewPlacement.Middle,
                2
            )
        );

        harness.ViewModel.MovePackageView("agent.subsessions", RailPlacement.Middle, 1);

        Assert.Equal(
            ["agent.chat", "agent.subsessions", "agent.workspaces"],
            GetMiddleHotbarOrder(harness.ViewModel)
        );
    }

    [Fact]
    public async Task MovePackageView_WhenMovedForwardWithinVerticalBar_UsesTargetIndexAfterRemoval()
    {
        using var harness = CreateHarness();
        harness.ViewModel.MovePackageView("agent.chat", RailPlacement.RightTop, 0);
        Assert.True(
            await harness.ViewModel.AddPackageViewToHotbarAsync(
                "agent.subsessions",
                PackageViewPlacement.RightTop,
                2
            )
        );

        harness.ViewModel.MovePackageView("agent.chat", RailPlacement.RightTop, 2);

        Assert.Equal(
            ["agent.workspaces", "agent.subsessions", "agent.chat"],
            GetRightTopHotbarOrder(harness.ViewModel)
        );
    }

    [Fact]
    public async Task BottomSplitPanelContent_IsTrueOnlyWhenBothBottomPanelsHaveContent()
    {
        using var harness = CreateHarness();

        Assert.False(harness.ViewModel.HasAnyBottomPanelContent);
        Assert.False(harness.ViewModel.HasBottomSplitPanelContent);

        Assert.True(
            await harness.ViewModel.AddPackageViewToHotbarAsync(
                "agent.chat",
                PackageViewPlacement.LeftBottom,
                0,
                openPanel: true
            )
        );

        Assert.True(harness.ViewModel.HasAnyBottomPanelContent);
        Assert.False(harness.ViewModel.HasBottomSplitPanelContent);

        Assert.True(
            await harness.ViewModel.AddPackageViewToHotbarAsync(
                "agent.workspaces",
                PackageViewPlacement.RightBottom,
                0,
                openPanel: true
            )
        );

        Assert.True(harness.ViewModel.HasAnyBottomPanelContent);
        Assert.True(harness.ViewModel.HasBottomSplitPanelContent);
    }

    [Fact]
    public void CalculateTopColumnWidths_PreservesRequestedSideWidthsWhenSpaceAllows()
    {
        var widths = ShellLayoutCalculator.CalculateTopColumnWidths(
            totalWidth: 1476,
            requestedLeftWidth: 360,
            requestedRightWidth: 360,
            hasLeftPanel: true,
            hasRightPanel: true
        );

        Assert.Equal(360, widths.LeftWidth);
        Assert.Equal(360, widths.RightWidth);
    }

    [Fact]
    public void CalculateTopColumnWidths_ClampsVisualWidthsWhenMiddleNeedsSpace()
    {
        var widths = ShellLayoutCalculator.CalculateTopColumnWidths(
            totalWidth: 900,
            requestedLeftWidth: 360,
            requestedRightWidth: 360,
            hasLeftPanel: true,
            hasRightPanel: true
        );

        Assert.True(widths.LeftWidth < 360);
        Assert.True(widths.RightWidth < 360);
        Assert.Equal(widths.LeftWidth, widths.RightWidth);
    }

    [Fact]
    public void ShellLayoutCalculator_CalculatesVerticalWeightsForBottomPanels()
    {
        var noBottom = ShellLayoutCalculator.CalculateVerticalWeights(0.42, hasBottom: false);
        var clampedLow = ShellLayoutCalculator.CalculateVerticalWeights(0, hasBottom: true);
        var clampedHigh = ShellLayoutCalculator.CalculateVerticalWeights(1, hasBottom: true);

        Assert.Equal((1, 0, 0), noBottom);
        Assert.Equal(0.10, clampedLow.TopWeight);
        Assert.Equal(ShellLayoutCalculator.SplitterThickness, clampedLow.SplitterHeight);
        Assert.Equal(0.90, clampedLow.BottomWeight, precision: 10);
        Assert.Equal(0.90, clampedHigh.TopWeight);
        Assert.Equal(0.10, clampedHigh.BottomWeight, precision: 10);
    }

    [Fact]
    public void ShellLayoutCalculator_CalculatesBottomColumnWeightsForVisiblePanels()
    {
        Assert.Equal(
            (1, 0),
            ShellLayoutCalculator.CalculateBottomColumnWeights(
                0.35,
                hasLeftBottom: true,
                hasRightBottom: false
            )
        );
        Assert.Equal(
            (0, 1),
            ShellLayoutCalculator.CalculateBottomColumnWeights(
                0.35,
                hasLeftBottom: false,
                hasRightBottom: true
            )
        );
        Assert.Equal(
            (0, 0),
            ShellLayoutCalculator.CalculateBottomColumnWeights(
                0.35,
                hasLeftBottom: false,
                hasRightBottom: false
            )
        );

        var both = ShellLayoutCalculator.CalculateBottomColumnWeights(
            1,
            hasLeftBottom: true,
            hasRightBottom: true
        );
        Assert.Equal(0.99, both.LeftWeight);
        Assert.Equal(0.01, both.RightWeight, precision: 10);
    }

    [Fact]
    public async Task ApplyRuntimeAddressAsync_WhenAddressIsInvalid_DoesNotUseRuntimeApiClient()
    {
        using var harness = CreateHarness(new ThrowingRuntimeApiClientFactory());

        harness.ViewModel.RuntimeAddressText = "not a url";
        await harness.ViewModel.ApplyRuntimeAddressCommand.ExecuteAsync(null);

        Assert.False(harness.ViewModel.IsRuntimeBusy);
        Assert.True(harness.ViewModel.IsRuntimeRunning);
        Assert.Equal("Runtime address invalid", harness.ViewModel.SystemStatusText);
        Assert.Contains("not a url", harness.ViewModel.RuntimeLastError);
    }

    [Fact]
    public async Task RefreshRuntimeAsync_WhenStatusAndHealthFail_ClearsBusyState()
    {
        var runtimeApiClientFactory = new StaticRuntimeApiClientFactory(
            [],
            [],
            _ =>
                Task.FromException<SystemStatusResponse?>(
                    new InvalidOperationException("status failed")
                ),
            _ => Task.FromException<bool>(new InvalidOperationException("health failed"))
        );
        using var harness = CreateHarness(runtimeApiClientFactory);

        await harness.ViewModel.RefreshRuntimeCommand.ExecuteAsync(null);

        Assert.False(harness.ViewModel.IsRuntimeBusy);
        Assert.False(harness.ViewModel.IsRuntimeRunning);
        Assert.False(harness.ViewModel.IsRuntimeReady);
        Assert.Equal("Runtime unavailable", harness.ViewModel.RuntimeStatusText);
        Assert.Equal("Runtime unavailable", harness.ViewModel.SystemStatusText);
        Assert.Equal("status failed", harness.ViewModel.RuntimeLastError);
    }

    private static IReadOnlyList<ShellMenuItem> GetPackageMenuGroups(
        MainWindowViewModel viewModel
    ) =>
        viewModel
            .GetMainMenuItems()
            .Single(item => item.Id == "view")
            .Children.Single(item => item.Id == "view:packages")
            .Children.Where(item => item.Id.StartsWith("package:", StringComparison.Ordinal))
            .ToArray();

    private static MainWindowViewModelHarness CreateHarness(
        IRuntimeApiClientFactory? runtimeApiClientFactory = null,
        AppPackageShellViewService? shellViewService = null
    )
    {
        var rootPath = CreateTempDirectory();
        var packageViewHostService = CreateRegisteredPackageViewHostService(
            ("agent", "agent.chat"), ("agent", "agent.workspaces"), ("agent", "agent.subsessions"));
        return CreateHarness(
            rootPath,
            runtimeApiClientFactory ?? new ThrowingRuntimeApiClientFactory(),
            packageViewHostService,
            packageViewHostService,
            shellViewService: shellViewService
        );
    }

    private static MainWindowViewModelHarness CreateActivePackageHarness()
    {
        var rootPath = CreateTempDirectory();
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var packageSources = new[]
        {
            RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder),
        };
        var runtimeSnapshot = CreateRuntimeSnapshot(
            [CreateActiveAgentPackage()],
            packageSources
        );
        var runtimeApiClientFactory = new StaticRuntimeApiClientFactory(
            runtimeSnapshot.ActivePackages,
            packageSources
        );
        var packageViewHostService = CreatePackageViewHostService();
        return CreateHarness(
            rootPath,
            runtimeApiClientFactory,
            packageViewHostService,
            packageViewHostService,
            runtimeSnapshot: runtimeSnapshot,
            uiDispatcher: AvaloniaUiDispatcher.Instance,
            runtimePackageSources: packageSources
        );
    }

    private static MainWindowViewModelHarness CreateHarness(
        string rootPath,
        IRuntimeApiClientFactory runtimeApiClientFactory,
        PackageViewHostService packageViewHostService,
        PackageViewHostService? disposablePackageViewHostService = null,
        AppPackageShellViewService? shellViewService = null,
        RuntimePackageSnapshot? runtimeSnapshot = null,
        bool deferInitialHostedViews = false,
        IUiDispatcher? uiDispatcher = null,
        string? initialRightTopViewId = null,
        IReadOnlyList<PackageUiSnapshotDescriptor>? runtimePackageSources = null,
        ShellState? initialState = null,
        IReadOnlyList<ShellPackageView>? initialViews = null,
        bool preserveStateForRestart = false,
        SunderUpdateService? updateService = null,
        IWindowLauncher? windowLauncher = null,
        RuntimeConnectionState? connections = null
    )
    {
        var state = initialState ?? new ShellState
        {
            HasInitializedLayout = true,
            ViewPlacements = new Dictionary<string, RailPlacement>
            {
                ["agent.chat"] = RailPlacement.Middle,
                ["agent.workspaces"] = RailPlacement.RightTop,
                ["agent.subsessions"] = RailPlacement.RightTop,
            },
            LeftPanelWidth = 333,
            RightPanelWidth = 444,
            HiddenHotbarViewIds = ["agent.subsessions"],
            SelectedMiddleViewId = "agent.chat",
            SelectedRightTopViewId = initialRightTopViewId,
        };
        var snapshot = new ShellSnapshot(
            initialViews ?? [
                new ShellPackageView(
                    "agent.chat",
                    "agent",
                    "Agent",
                    "1.0.0",
                    "Chat",
                    "A",
                    RailPlacement.Middle,
                    PackageReadinessState.Ready,
                    ShowInHotbarByDefault: true,
                    PackageGlyph: "A"
                ),
                new ShellPackageView(
                    "agent.workspaces",
                    "agent",
                    "Agent",
                    "1.0.0",
                    "Workspaces",
                    "W",
                    RailPlacement.RightTop,
                    PackageReadinessState.Ready,
                    ShowInHotbarByDefault: true,
                    PackageGlyph: "A"
                ),
                new ShellPackageView(
                    "agent.subsessions",
                    "agent",
                    "Agent",
                    "1.0.0",
                    "Subsessions",
                    "S",
                    RailPlacement.RightTop,
                    PackageReadinessState.Ready,
                    ShowInHotbarByDefault: false,
                    PackageGlyph: "A"
                ),
            ],
            state,
            StartupWarnings: [],
            StartupErrors: [],
            SystemStatusText: "Runtime Ready",
            SyncStatusText: "3 package view(s) active"
        );
        var statePath = Path.Combine(rootPath, "shell-state.json");
        var viewModel = new MainWindowViewModel(
            windowLauncher ?? new TestWindowLauncher(),
            new ShellStateService(statePath),
            snapshot,
            packageViewHostService,
            connections ?? new RuntimeConnectionState(AppStartupOptions.DefaultRuntimeUrl),
            runtimeApiClientFactory,
            new RuntimeAvailabilityManager(new AppStartupOptions()),
            new SystemStatusResponse("Runtime", "1.0.0", true, DateTimeOffset.UtcNow),
            new NotificationCenterService(Path.Combine(rootPath, "notifications.json")),
            shellViewService,
            updateService: updateService,
            deferInitialHostedViews: deferInitialHostedViews,
            uiDispatcher: uiDispatcher ?? new ImmediateUiDispatcher()
        );
        var stagingSurface = new TestPackageViewStagingSurface();
        viewModel.ConfigurePackageViewStagingSurface(
            stagingSurface.Stage,
            stagingSurface.DetachAll,
            stagingSurface.AcquireTransition
        );
        return new MainWindowViewModelHarness(
            viewModel,
            rootPath,
            statePath,
            stagingSurface,
            disposablePackageViewHostService,
            runtimeSnapshot,
            runtimePackageSources,
            preserveStateForRestart
        );
    }

    private static RuntimePackageSnapshot CreateRuntimeSnapshot(
        IReadOnlyList<ActivePackageDescriptor> activePackages,
        IReadOnlyList<PackageUiSnapshotDescriptor> packageSources,
        long generation = 1
    ) =>
        new(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            generation,
            generation,
            RuntimeBootstrapState.Ready,
            activePackages,
            [],
            [],
            []
        );

    private static ActivePackageDescriptor CreateActiveAgentPackage() =>
        new(
            "agent",
            "Agent",
            "1.0.0",
            PackageHostRoles.App | PackageHostRoles.Runtime,
            null,
            true,
            PackageReadinessState.Ready,
            [
                new PackageViewDescriptor(
                    "agent.chat",
                    "agent",
                    "Chat",
                    new PackageIconDescriptor("A", AssetPath: null),
                    "middle"
                ),
                new PackageViewDescriptor(
                    "agent.workspaces",
                    "agent",
                    "Workspaces",
                    new PackageIconDescriptor("W", AssetPath: null),
                    "right-top"
                ),
                new PackageViewDescriptor(
                    "agent.subsessions",
                    "agent",
                    "Subsessions",
                    new PackageIconDescriptor("S", AssetPath: null),
                    "right-top",
                    ShowInHotbarByDefault: false
                ),
            ]
        );

    private static ActivePackageDescriptor CreateActiveToolsPackage() =>
        new(
            "tools",
            "Tools",
            "1.0.0",
            PackageHostRoles.App | PackageHostRoles.Runtime,
            null,
            true,
            PackageReadinessState.Ready,
            [
                new PackageViewDescriptor(
                    "tools.dashboard",
                    "tools",
                    "Dashboard",
                    new PackageIconDescriptor("T", AssetPath: null),
                    "middle"
                ),
            ]
        );

    private static ShellItemViewModel CreateShellItem(
        ShellPackageView packageView,
        Action<ShellItemViewModel> onSelect
    ) =>
        new(
            packageView.ViewId,
            packageView.Glyph,
            iconUri: null,
            packageView.Title,
            packageView.PackageDisplayName,
            packageView.Title,
            packageView.Placement,
            onSelect
        );

    private static PackageViewHostService CreatePackageViewHostService() =>
        TestAppPackageHost.Create(
            new AppPackageViewRegistry(),
            [],
            [],
            [],
            sessionFolder: null,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync
        );

    private static PackageViewHostService CreateRegisteredPackageViewHostService(
        params (string PackageId, string ViewId)[] registrations
    ) => CreateRegisteredPackageViewHostService(new ImmediateUiDispatcher(), registrations);

    private static PackageViewHostService CreateRegisteredPackageViewHostService(
        IUiDispatcher dispatcher,
        params (string PackageId, string ViewId)[] registrations
    )
    {
        var registry = new AppPackageViewRegistry();
        var serviceProvider = new ServiceCollection().BuildServiceProvider();
        if (registrations.Length == 0)
        {
            registrations = [("agent", "agent.chat")];
        }

        foreach (var registration in registrations)
        {
            registry.RegisterPackageView<DisposablePackageView>(
                registration.PackageId,
                new PackageViewRegistration(registration.ViewId, registration.ViewId),
                serviceProvider
            );
        }

        return TestAppPackageHost.Create(
            registry,
            [],
            [],
            [],
            sessionFolder: null,
            uiDispatcher: dispatcher
        );
    }

    private static PackageViewHostService CreateNavigationPackageViewHostService(
        InitialNavigationProbe probe
    )
    {
        var registry = new AppPackageViewRegistry();
        var serviceProvider = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        registry.RegisterPackageView<InitialNavigationPackageView>(
            "agent",
            "agent.chat",
            serviceProvider
        );
        return TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null,
            uiDispatcher: new ImmediateUiDispatcher()
        );
    }

    private static string CreateAppPackageSource(string rootPath, string packageId)
    {
        var packageSourceFolder = Path.Combine(rootPath, "package-source");
        var libraryFolder = Path.Combine(packageSourceFolder, "lib");
        Directory.CreateDirectory(libraryFolder);

        var assemblyPath = typeof(ShellLifecycleTestPackageModule).Assembly.Location;
        var entryAssemblyFileName = Path.GetFileName(assemblyPath);
        RuntimeContractTestData.WriteAppProjectionManifest(
            packageSourceFolder,
            packageId,
            $"lib/{entryAssemblyFileName}");
        File.WriteAllBytes(Path.Combine(packageSourceFolder, "icon.png"), [1, 2, 3]);

        foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll"))
        {
            File.Copy(file, Path.Combine(libraryFolder, Path.GetFileName(file)), overwrite: true);
        }

        var depsPath = Path.ChangeExtension(assemblyPath, ".deps.json");
        if (File.Exists(depsPath))
        {
            File.Copy(
                depsPath,
                Path.Combine(libraryFolder, Path.GetFileName(depsPath)),
                overwrite: true
            );
        }

        return packageSourceFolder;
    }

    private static string[] GetMiddleHotbarOrder(MainWindowViewModel viewModel) =>
        viewModel
            .ListHotbarViews()
            .Where(view => view.Placement == PackageViewPlacement.Middle)
            .OrderBy(view => view.Order)
            .Select(view => view.ViewId)
            .ToArray();

    private static string[] GetRightTopHotbarOrder(MainWindowViewModel viewModel) =>
        viewModel
            .ListHotbarViews()
            .Where(view => view.Placement == PackageViewPlacement.RightTop)
            .OrderBy(view => view.Order)
            .Select(view => view.ViewId)
            .ToArray();

    private static TView AssertHostedView<TView>(object? hostedView)
        where TView : Control
    {
        var boundary = Assert.IsType<HostedPackageViewBoundary>(hostedView);
        return Assert.IsType<TView>(boundary.HostedView);
    }

    private static bool GetIsDisposed(object view) =>
        Assert.IsType<bool>(
            view.GetType()
                .GetProperty(nameof(ShellLifecycleThreadAffinedPackageView.IsDisposed))
                ?.GetValue(view)
        );

    private static string GetViewId(Control view) =>
        Assert.IsType<string>(
            view.GetType()
                .GetProperty(nameof(ShellLifecycleThreadAffinedPackageView.NavigatedViewId))
                ?.GetValue(view)
        );

    private sealed class MainWindowViewModelHarness(
        MainWindowViewModel viewModel,
        string rootPath,
        string statePath,
        TestPackageViewStagingSurface stagingSurface,
        PackageViewHostService? packageViewHostService = null,
        RuntimePackageSnapshot? runtimeSnapshot = null,
        IReadOnlyList<PackageUiSnapshotDescriptor>? packageSources = null,
        bool preserveStateForRestart = false
    ) : IDisposable, IAsyncDisposable
    {
        public MainWindowViewModel ViewModel { get; } = viewModel;

        public RuntimePackageSnapshot? RuntimeSnapshot { get; } = runtimeSnapshot;

        public IReadOnlyList<PackageUiSnapshotDescriptor>? PackageSources { get; } = packageSources;

        public string StatePath { get; } = statePath;

        public TestPackageViewStagingSurface StagingSurface { get; } = stagingSurface;

        public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

        public async ValueTask DisposeAsync()
        {
            ViewModel.Dispose();
            if (packageViewHostService is not null)
            {
                await packageViewHostService.DisposeAsync().ConfigureAwait(false);
            }
            try
            {
                if (!preserveStateForRestart && Directory.Exists(rootPath))
                {
                    Directory.Delete(rootPath, recursive: true);
                }
            }
            catch
            {
                // Test cleanup should not hide assertion failures.
            }
        }
    }

    private sealed class ThrowingRuntimeApiClientFactory : IRuntimeApiClientFactory
    {
        public TClient CreateClient<TClient>()
            where TClient : class, IRuntimeClient =>
            throw new InvalidOperationException("Runtime API is not used by these tests.");
    }

    private sealed class EmptyRuntimeApiClientFactory : IRuntimeApiClientFactory
    {
        public TClient CreateClient<TClient>()
            where TClient : class, IRuntimeClient =>
            (TClient)(object)new StaticRuntimeApiClient([], []);
    }

    private sealed class MutableRuntimeApiClientFactory : IRuntimeApiClientFactory
    {
        public IReadOnlyList<ActivePackageDescriptor> ActivePackages { get; set; } = [];

        public IReadOnlyList<PackageUiSnapshotDescriptor> PackageSources { get; set; } = [];

        public TClient CreateClient<TClient>()
            where TClient : class, IRuntimeClient =>
            (TClient)(object)new StaticRuntimeApiClient(ActivePackages, PackageSources);
    }

    private sealed class StaticRuntimeApiClientFactory(
        IReadOnlyList<ActivePackageDescriptor> activePackages,
        IReadOnlyList<PackageUiSnapshotDescriptor> packageSources,
        Func<CancellationToken, Task<SystemStatusResponse?>>? getSystemStatusAsync = null,
        Func<CancellationToken, Task<bool>>? isRuntimeHealthyAsync = null,
        Func<
            CancellationToken,
            Task<IReadOnlyList<ActivePackageDescriptor>>
        >? getActivePackagesAsync = null,
        Func<
            CancellationToken,
            Task<IReadOnlyList<PackageUiSnapshotDescriptor>>
        >? getActivePackageSourcesAsync = null
    ) : IRuntimeApiClientFactory
    {
        public TClient CreateClient<TClient>()
            where TClient : class, IRuntimeClient =>
            (TClient)
                (object)
                    new StaticRuntimeApiClient(
                        activePackages,
                        packageSources,
                        getSystemStatusAsync,
                        isRuntimeHealthyAsync,
                        getActivePackagesAsync,
                        getActivePackageSourcesAsync
                    );
    }

    private sealed class StaticRuntimeApiClient(
        IReadOnlyList<ActivePackageDescriptor> activePackages,
        IReadOnlyList<PackageUiSnapshotDescriptor> packageSources,
        Func<CancellationToken, Task<SystemStatusResponse?>>? getSystemStatusAsync = null,
        Func<CancellationToken, Task<bool>>? isRuntimeHealthyAsync = null,
        Func<
            CancellationToken,
            Task<IReadOnlyList<ActivePackageDescriptor>>
        >? getActivePackagesAsync = null,
        Func<
            CancellationToken,
            Task<IReadOnlyList<PackageUiSnapshotDescriptor>>
        >? getActivePackageSourcesAsync = null
    ) : IRuntimeShellClient
    {
        public Task<SystemStatusResponse?> GetSystemStatusAsync(
            CancellationToken cancellationToken = default
        ) =>
            getSystemStatusAsync?.Invoke(cancellationToken)
            ?? Task.FromResult<SystemStatusResponse?>(null);

        public Task<bool> IsRuntimeHealthyAsync(CancellationToken cancellationToken = default) =>
            isRuntimeHealthyAsync?.Invoke(cancellationToken) ?? Task.FromResult(true);

        public Task<IReadOnlyList<ActivePackageDescriptor>> GetActivePackagesAsync(
            CancellationToken cancellationToken = default
        ) => getActivePackagesAsync?.Invoke(cancellationToken) ?? Task.FromResult(activePackages);

        public Task<IReadOnlyList<SessionPackageDescriptor>> GetSessionPackagesAsync(
            CancellationToken cancellationToken = default
        ) => Task.FromResult<IReadOnlyList<SessionPackageDescriptor>>([]);

        public Task<RuntimePackageSnapshot> GetRuntimePackageSnapshotAsync(
            CancellationToken cancellationToken = default
        ) => Task.FromResult(CreateRuntimeSnapshot(activePackages, packageSources));

        public Task<IReadOnlyList<PackageUiSnapshotDescriptor>> GetActivePackageUiSnapshotsAsync(
            string appRid,
            CancellationToken cancellationToken = default
        ) =>
            getActivePackageSourcesAsync?.Invoke(cancellationToken)
            ?? Task.FromResult(packageSources);

        public Task<IReadOnlyList<PackageUiSnapshotDescriptor>> GetStagedPackageUiSnapshotsAsync(
            string stageId,
            string appRid,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(packageSources);

        public Task DownloadPackageUiSnapshotAsync(
            PackageUiSnapshotDescriptor snapshot,
            Stream destination,
            CancellationToken cancellationToken = default
        ) => Task.CompletedTask;

        public Uri CreatePackageAssetUri(string packageId, string assetPath) =>
            new($"https://runtime.test/api/v1/packages/{packageId}/assets/{assetPath}");

        public Task ShutdownAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public void Dispose() { }
    }

    private sealed class DisposablePackageView
        : Control,
            IPackageViewWarmupTarget,
            IPackageViewNavigationTarget,
            IDisposable
    {
        // Deferred shell tests use an inline dispatcher, so keep lifecycle probes off
        // Avalonia's thread-affined DataContext fallback path.
        public DisposablePackageView()
        {
            CreatedCount++;
        }

        public static int CreatedCount { get; private set; }

        public bool IsDisposed { get; private set; }

        public static void ResetCreatedCount() => CreatedCount = 0;

        public ValueTask WarmupAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public ValueTask OnNavigatedToAsync(
            PackageViewNavigationContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public void Dispose()
        {
            IsDisposed = true;
        }
    }

    private sealed class InitialNavigationPackageView(InitialNavigationProbe probe)
        : Control,
            IPackageViewWarmupTarget,
            IPackageViewNavigationTarget
    {
        public ValueTask WarmupAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            probe.WarmupCompleted = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask OnNavigatedToAsync(
            PackageViewNavigationContext context,
            CancellationToken cancellationToken = default)
        {
            probe.NavigationObservedWarmup = probe.WarmupCompleted;
            return probe.NavigateAsync(context, cancellationToken);
        }
    }

    private sealed class PreparedNavigationPackageView(PreparedNavigationProbe probe)
        : Control,
            IPackageViewNavigationPreparationTarget
    {
        public ValueTask<bool> PrepareNavigationAsync(
            PackageViewNavigationContext context,
            CancellationToken cancellationToken = default)
            => probe.PrepareAsync(context, cancellationToken);

        public ValueTask OnNavigationPresentedAsync(
            PackageViewNavigationContext context,
            CancellationToken cancellationToken = default)
            => probe.OnPresentedAsync(context, cancellationToken);
    }

    private sealed class PreparedNavigationProbe
    {
        public List<string> Events { get; } = [];

        public TaskCompletionSource PreparationStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleasePreparation { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource CancellationObserved { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public PackageViewNavigationContext? Context { get; private set; }

        public bool PreparationResult { get; init; } = true;

        public Func<CancellationToken, Task>? WaitForPreparationAsync { get; set; }

        public async ValueTask<bool> PrepareAsync(
            PackageViewNavigationContext context,
            CancellationToken cancellationToken)
        {
            Context = context;
            Events.Add("prepare");
            PreparationStarted.TrySetResult();
            try
            {
                if (WaitForPreparationAsync is { } waitForPreparationAsync)
                {
                    await waitForPreparationAsync(cancellationToken);
                }
                else
                {
                    await ReleasePreparation.Task.WaitAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Events.Add("cancelled");
                CancellationObserved.TrySetResult();
                throw;
            }
            Events.Add("ready");
            return PreparationResult;
        }

        public ValueTask OnPresentedAsync(
            PackageViewNavigationContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(Context?.ViewId, context.ViewId);
            Assert.Equal(
                Context?.Parameters.GetValueOrDefault("target"),
                context.Parameters.GetValueOrDefault("target"));
            Events.Add("presented");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class InitialNavigationProbe
    {
        public bool WarmupCompleted { get; set; }

        public bool NavigationObservedWarmup { get; set; }

        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public PackageViewNavigationContext? Context { get; set; }

        public Func<
            PackageViewNavigationContext,
            CancellationToken,
            ValueTask
        >
            NavigateAsync
        { get; set; } = static (_, _) => ValueTask.CompletedTask;
    }

    private sealed class ImmediateUiDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;

        public Task InvokeAsync(Action action)
        {
            action();
            return Task.CompletedTask;
        }

        public Task InvokeAsync(Func<Task> action) => action();

        public Task<T> InvokeAsync<T>(Func<T> action) => Task.FromResult(action());

        public Task<T> InvokeAsync<T>(Func<Task<T>> action) => action();
    }

    private sealed class DeferredUiDispatcher : IUiDispatcher
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool CheckAccess() => false;

        public Task InvokeAsync(Action action) => throw new NotSupportedException();

        public Task InvokeAsync(Func<Task> action) => throw new NotSupportedException();

        public Task<T> InvokeAsync<T>(Func<T> action) => throw new NotSupportedException();

        public async Task<T> InvokeAsync<T>(Func<Task<T>> action)
        {
            Started.TrySetResult();
            await Release.Task;
            return await action();
        }
    }

    private sealed class WorkGate
    {
        private readonly object _syncRoot = new();
        private readonly Queue<WorkRequest> _work = new();
        private readonly Queue<WorkRequest> _requestNotifications = new();
        private readonly List<WorkRequest> _allRequests = [];
        private readonly SemaphoreSlim _requested = new(0);
        private long _nextRequestId;

        public string Diagnostics
        {
            get
            {
                lock (_syncRoot)
                {
                    return string.Join(
                        ", ",
                        _allRequests
                            .Select(request => $"request {request.Id}: {request.State}"));
                }
            }
        }

        public async Task RunAsync(
            Func<CancellationToken, Task> work,
            CancellationToken cancellationToken)
        {
            var completion = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            WorkRequest request;
            lock (_syncRoot)
            {
                request = new WorkRequest(++_nextRequestId, completion, cancellationToken);
                _work.Enqueue(request);
                _requestNotifications.Enqueue(request);
                _allRequests.Add(request);
            }
            _requested.Release();
            using var cancellationRegistration = cancellationToken.Register(
                () => completion.TrySetCanceled(cancellationToken));
            try
            {
                await completion.Task;
                lock (_syncRoot)
                {
                    request.State = "running";
                }
                await work(cancellationToken);
            }
            finally
            {
                lock (_syncRoot)
                {
                    request.State = cancellationToken.IsCancellationRequested
                        ? "cancelled"
                        : "completed";
                }
            }
        }

        public async Task WaitForRequestAsync()
        {
            while (await _requested.WaitAsync(TimeSpan.FromSeconds(2)))
            {
                WorkRequest request;
                lock (_syncRoot)
                {
                    request = _requestNotifications.Dequeue();
                }
                if (!request.Completion.Task.IsCompleted
                    && !request.CancellationToken.IsCancellationRequested)
                {
                    return;
                }
            }

            throw new TimeoutException(
                $"No work request was queued within the timeout. {Diagnostics}");
        }

        public void WaitForRequest()
        {
            while (_requested.Wait(TimeSpan.FromSeconds(2)))
            {
                WorkRequest request;
                lock (_syncRoot)
                {
                    request = _requestNotifications.Dequeue();
                }
                if (!request.Completion.Task.IsCompleted
                    && !request.CancellationToken.IsCancellationRequested)
                {
                    return;
                }
            }

            throw new TimeoutException(
                $"No work request was queued within the timeout. {Diagnostics}");
        }

        public void ReleaseNext()
        {
            var request = TakeNextRequest();
            request.Completion.TrySetResult();
        }

        private WorkRequest TakeNextRequest()
        {
            WorkRequest? request = null;
            lock (_syncRoot)
            {
                while (_work.Count > 0)
                {
                    var candidate = _work.Dequeue();
                    if (!candidate.Completion.Task.IsCompleted
                        && !candidate.CancellationToken.IsCancellationRequested)
                    {
                        candidate.State = "released";
                        request = candidate;
                        break;
                    }
                }
            }

            Assert.NotNull(request);
            return request;
        }

        private sealed class WorkRequest(
            long id,
            TaskCompletionSource completion,
            CancellationToken cancellationToken)
        {
            public long Id { get; } = id;

            public TaskCompletionSource Completion { get; } = completion;

            public CancellationToken CancellationToken { get; } = cancellationToken;

            public string State { get; set; } = "queued";
        }
    }

    private sealed class TestPackageViewStagingSurface
    {
        private readonly List<Control> _activeViews = [];

        public List<Control> StagedViews { get; } = [];

        public IReadOnlyList<Control> ActiveViews => _activeViews;

        public int MaximumStagedViewCount { get; private set; }

        public int TransitionLeaseCount { get; private set; }

        public int TransitionBeginCount { get; private set; }

        public int TransitionEndCount { get; private set; }

        public void Stage(Control view)
        {
            StagedViews.Add(view);
            _activeViews.Add(view);
            view.Measure(new Size(800, 600));
            view.Arrange(new Rect(new Size(800, 600)));
            MaximumStagedViewCount = Math.Max(MaximumStagedViewCount, _activeViews.Count);
            view.RaiseEvent(new RoutedEventArgs(Control.LoadedEvent));
        }

        public void DetachAll() => _activeViews.Clear();

        public IDisposable AcquireTransition()
        {
            TransitionBeginCount++;
            TransitionLeaseCount++;
            return new TransitionLease(this);
        }

        private void EndTransition()
        {
            TransitionEndCount++;
            TransitionLeaseCount--;
        }

        private sealed class TransitionLease(TestPackageViewStagingSurface owner) : IDisposable
        {
            private TestPackageViewStagingSurface? _owner = owner;

            public void Dispose() => Interlocked.Exchange(ref _owner, null)?.EndTransition();
        }
    }

    private sealed class PackageRuntimePingHandler : HttpMessageHandler
    {
        private int _rpcRequestCount;
        public System.Collections.Concurrent.ConcurrentQueue<long> OpenGenerations { get; } = new();

        public int RpcRequestCount => Volatile.Read(ref _rpcRequestCount);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.RequestUri?.AbsolutePath == "/api/handshake")
            {
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"protocolIdentity\":\"dev.sunder.runtime\",\"protocolRevision\":1,\"minimumSupportedRevision\":1,\"maximumSupportedRevision\":1,\"runtimeInstanceId\":\"11111111-1111-1111-1111-111111111111\",\"supportedFeatures\":[\"api.v1\",\"official-runtime-downloads.v1\",\"app-web-rpc.v1\",\"schema-first-rpc.v1\"],\"product\":{\"productName\":\"Sunder.Runtime.Host\",\"productVersion\":\"Development\",\"informationalVersion\":\"Development\"}}",
                        System.Text.Encoding.UTF8,
                        "application/json"),
                });
            }

            if (request.RequestUri?.AbsolutePath == "/api/v1/rpc/app-sessions/open")
            {
                using var body = System.Text.Json.JsonDocument.Parse(request.Content!.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult());
                OpenGenerations.Enqueue(body.RootElement.GetProperty("sessionGeneration").GetInt64());
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"sessionId\":\"test-app-session-" + OpenGenerations.Count + "\"}",
                        System.Text.Encoding.UTF8,
                        "application/json"),
                });
            }

            if (request.RequestUri?.AbsolutePath == "/api/v1/rpc/app-sessions/close")
            {
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
            }

            Assert.Equal("/api/v1/rpc/app/invoke", request.RequestUri?.AbsolutePath);
            Interlocked.Increment(ref _rpcRequestCount);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"value\":{\"value\":\"ok\"},\"error\":null}",
                    System.Text.Encoding.UTF8,
                    "application/json"),
            });
        }
    }
}

public sealed class ShellLifecycleTestPackageModule : ISunderAppPackageModule, Sunder.App.Bridge.IAppPackageEntryPointV1
{
    public ValueTask<Sunder.App.Bridge.IAppPackageActivationV1> CreateAsync(Sunder.App.Bridge.IAppPackageHostV1 host, Sunder.App.Bridge.IAppContributionSinkV1 contributions)
        => Sunder.Sdk.Avalonia.Hosting.AppPackageRuntime.CreateAsync(this, host, contributions);
    public const string ActivationGatePathFileName = "activation-gate-path";

    public const string NavigationGatePathFileName = "navigation-gate-path";
    public const string PrepareChatFileName = "prepare-chat";

    public const string NavigationActivityPathFileName = "navigation-activity-path";

    public const string WaitForAttachmentMarkerFileName = "wait-for-attachment";

    public const string ThrowNavigationMarkerFileName = "throw-navigation";

    public const string SkipViewMarkerFileName = "skip-view";

    public const string ThrowAfterViewMarkerFileName = "throw-after-view";

    public const string ThrowServiceDisposalMarkerFileName = "throw-service-disposal";

    public const string RegisterReservedHostCapabilityMarkerFileName =
        "register-reserved-host-capability";

    public const string RegisterSettingsViewMarkerFileName = "register-settings-view";

    public const string StageSideEffectsPathFileName = "stage-side-effects-path";

    public const string ActivationServicePathFileName = "activation-service-path";

    public const string InvokeRuntimeDuringNavigationMarkerFileName =
        "invoke-runtime-during-navigation";

    private string? _packageFolder;

    public static async Task ThrowManagedFaultAsync()
    {
        await Task.Delay(10).ConfigureAwait(false);
        _ = int.Parse("candidate managed fault");
    }

    public void ConfigureAppServices(IServiceCollection services, IPackageContext context)
    {
        _packageFolder = context.ContentRootPath;
        var activationServicePath = Path.Combine(_packageFolder, ActivationServicePathFileName);
        if (File.Exists(activationServicePath))
        {
            services.AddSingleton(_ => new ShellLifecycleActivationService(File.ReadAllText(activationServicePath)));
        }
        if (HasMarker(ThrowServiceDisposalMarkerFileName))
        {
            services.AddSingleton<ShellLifecycleThrowingOwnedService>();
        }
        if (HasMarker(RegisterReservedHostCapabilityMarkerFileName))
        {
            services.AddSingleton<IPackageContext>(context);
        }
    }

    public void RegisterAppContributions(
        ISunderAppContributionRegistry registry,
        IServiceProvider services
    )
    {
        if (HasMarker(ThrowServiceDisposalMarkerFileName))
        {
            _ = services.GetRequiredService<ShellLifecycleThrowingOwnedService>();
        }
        if (!HasMarker(SkipViewMarkerFileName))
        {
            var chat = new PackageViewRegistration("agent.chat", "Chat", iconAssetPath: "icon.png");
            if (HasMarker(PrepareChatFileName)) registry.RegisterPackageView<ShellLifecyclePreparedChatView>(chat);
            else registry.RegisterPackageView<ShellLifecycleThreadAffinedPackageView>(chat);
            registry.RegisterPackageView<ShellLifecycleThreadAffinedPackageView>(
                new PackageViewRegistration(
                    "agent.workspaces",
                    "Workspaces",
                    defaultPlacement: PackageViewPlacement.RightTop
                )
            );
            registry.RegisterPackageView<ShellLifecycleThreadAffinedPackageView>(
                new PackageViewRegistration(
                    "agent.subsessions",
                    "Subsessions",
                    defaultPlacement: PackageViewPlacement.LeftTop,
                    showInHotbarByDefault: false
                )
            );
        }
        if (HasMarker(RegisterSettingsViewMarkerFileName))
        {
            registry.RegisterSettingsView<ShellLifecycleThreadAffinedPackageView>();
        }

        var sideEffectsPathDescriptor = Path.Combine(_packageFolder!, StageSideEffectsPathFileName);
        if (File.Exists(sideEffectsPathDescriptor))
        {
            var sideEffectsPath = File.ReadAllText(sideEffectsPathDescriptor);
            services
                .GetRequiredService<IPackageNotificationService>()
                .PublishAsync(new PackageNotificationRequest("Candidate", "Candidate notification"))
                .GetAwaiter()
                .GetResult();
            services
                .GetRequiredService<IBackgroundTaskQueue>()
                .Enqueue(
                    new BackgroundTaskRequest(
                        "Candidate work",
                        "candidate",
                        BackgroundTaskIndicator.Hidden,
                        BackgroundTaskConcurrencyMode.SequentialWithinGroup,
                        CanCancel: true,
                        _ =>
                        {
                            File.WriteAllText(sideEffectsPath, "executed");
                            return Task.CompletedTask;
                        }
                    )
                );
        }

        var activationGateDescriptor = Path.Combine(_packageFolder!, ActivationGatePathFileName);
        if (File.Exists(activationGateDescriptor))
        {
            var activationGatePath = File.ReadAllText(activationGateDescriptor);
            File.WriteAllText(activationGatePath + ".started", string.Empty);
            while (!File.Exists(activationGatePath + ".release"))
            {
                Thread.Sleep(10);
            }
        }

        if (HasMarker(ThrowAfterViewMarkerFileName))
        {
            throw new InvalidOperationException(
                "Test package requested activation failure after registering contributions."
            );
        }
    }

    private bool HasMarker(string fileName) =>
        !string.IsNullOrWhiteSpace(_packageFolder)
        && File.Exists(Path.Combine(_packageFolder, fileName));

    public void StartAppServices(IServiceProvider services, CancellationToken activationCancellationToken)
    {
        if (HasMarker(ActivationServicePathFileName))
        {
            services.GetRequiredService<ShellLifecycleActivationService>().Start(activationCancellationToken);
        }
    }
}

public sealed class ShellLifecycleThrowingOwnedService : IDisposable
{
    public void Dispose()
        => throw new InvalidOperationException("Test package service disposal failed.");
}

public sealed class ShellLifecyclePreparedChatView(ISunderRpcClient runtime, IServiceProvider services)
    : ShellLifecycleThreadAffinedPackageView(runtime, services), IPackageViewNavigationPreparationTarget
{
    public bool Presented { get; private set; }

    public async ValueTask<bool> PrepareNavigationAsync(PackageViewNavigationContext context, CancellationToken cancellationToken)
    {
        await OnNavigatedToAsync(context, cancellationToken);
        return bool.Parse(File.ReadAllText(Path.Combine(ContentRootPath, ShellLifecycleTestPackageModule.PrepareChatFileName)));
    }

    public ValueTask OnNavigationPresentedAsync(PackageViewNavigationContext context, CancellationToken cancellationToken)
    {
        Presented = true;
        return ValueTask.CompletedTask;
    }
}

public class ShellLifecycleThreadAffinedPackageView
    : Control,
        IDisposable,
        IPackageViewNavigationTarget
{
    private static readonly SunderRpcEndpointReference RuntimePingEndpoint = new("rpc1_test_runtime_ping");
    // Keep package-local DTO metadata out of the process-wide default JSON cache.
    private static readonly System.Text.Json.JsonSerializerOptions DevelopmentProbeJson = new()
    {
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    };
    private readonly TaskCompletionSource _attachedOrLoaded = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly ISunderRpcClient _runtime;

    public ShellLifecycleThreadAffinedPackageView(
        ISunderRpcClient runtime,
        IServiceProvider serviceProvider)
    {
        _runtime = runtime;
        ServiceProvider = serviceProvider;
        AttachedToVisualTree += (_, _) => RecordAttachment("attached");
        Loaded += (_, _) => RecordAttachment("loaded");
    }

    public IServiceProvider ServiceProvider { get; }

    // BCL-only test probes execute against this view's package-local SDK and container.
    public string ContentRootPath => ServiceProvider.GetRequiredService<IPackageContext>().ContentRootPath;

    public async Task<(IAsyncDisposable Lifetime, Func<Task<string>> Status, Func<bool, Task> SetWatch)> LoadDevelopmentAsync(string folder, bool watch)
    {
        var session = await ServiceProvider.GetRequiredService<IPackageDevelopmentService>().LoadAsync(folder, watch);
        return (session, async () => System.Text.Json.JsonSerializer.Serialize(await session.GetStatusAsync(), DevelopmentProbeJson),
            enabled => session.SetWatchAsync(enabled));
    }

    public void QueueRetentionWork(Func<CancellationToken, Task> execute)
        => ServiceProvider.GetRequiredService<IBackgroundTaskQueue>().Enqueue(new("Builder work", "retention-test", BackgroundTaskIndicator.Hidden,
            BackgroundTaskConcurrencyMode.ParallelWithinGroup, true, context => execute(context.CancellationToken)));

    public ISunderRpcClient RuntimeClient => _runtime;

    public int OwnerThreadId { get; } = Environment.CurrentManagedThreadId;

    public bool IsDisposed { get; private set; }

    public int DisposeThreadId { get; private set; }

    public string? NavigatedViewId { get; private set; }

    public async ValueTask OnNavigatedToAsync(
        PackageViewNavigationContext context,
        CancellationToken cancellationToken = default
    )
    {
        NavigatedViewId = context.ViewId;
        AppendNavigationActivity($"navigation-started:{context.ViewId}");
        var packageFolder = GetPackageFolder();
        if (HasMarker(
                packageFolder,
                ShellLifecycleTestPackageModule.InvokeRuntimeDuringNavigationMarkerFileName))
        {
            await InvokeRuntimePingAsync(cancellationToken);
        }
        if (
            HasMarker(
                packageFolder,
                ShellLifecycleTestPackageModule.WaitForAttachmentMarkerFileName
            )
        )
        {
            await _attachedOrLoaded.Task.WaitAsync(cancellationToken);
        }

        var gateDescriptor = packageFolder is null
            ? null
            : Path.Combine(
                packageFolder,
                ShellLifecycleTestPackageModule.NavigationGatePathFileName
            );
        if (gateDescriptor is not null && File.Exists(gateDescriptor))
        {
            var gatePath = File.ReadAllText(gateDescriptor);
            File.WriteAllText(gatePath + ".started", context.ViewId);
            while (!File.Exists(gatePath + ".release"))
            {
                await Task.Delay(10, cancellationToken);
            }
        }

        if (HasMarker(packageFolder, ShellLifecycleTestPackageModule.ThrowNavigationMarkerFileName))
        {
            throw new InvalidOperationException("Test package requested navigation failure.");
        }

        AppendNavigationActivity($"navigation-completed:{context.ViewId}");
    }

    public async Task InvokeRuntimePingAsync(CancellationToken cancellationToken)
    {
        var response = await _runtime.InvokeAsync<ShellLifecycleRuntimePingRequest, ShellLifecycleRuntimePingResponse>(
            RuntimePingEndpoint,
            "lifecycle",
            "ping",
            new ShellLifecycleRuntimePingRequest("ping"),
            cancellationToken: cancellationToken);
        if (!string.Equals(response.Value, "ok", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Runtime ping returned an unexpected response.");
        }
    }

    public void Dispose()
    {
        IsDisposed = true;
        DisposeThreadId = Environment.CurrentManagedThreadId;
    }

    private void RecordAttachment(string eventName)
    {
        AppendNavigationActivity(eventName);
        _attachedOrLoaded.TrySetResult();
    }

    private void AppendNavigationActivity(string activity)
    {
        var packageFolder = GetPackageFolder();
        var activityDescriptor = packageFolder is null
            ? null
            : Path.Combine(
                packageFolder,
                ShellLifecycleTestPackageModule.NavigationActivityPathFileName
            );
        if (activityDescriptor is null || !File.Exists(activityDescriptor))
        {
            return;
        }

        File.AppendAllLines(File.ReadAllText(activityDescriptor), [activity]);
    }

    private string? GetPackageFolder() =>
        Directory.GetParent(Path.GetDirectoryName(GetType().Assembly.Location)!)?.FullName;

    private static bool HasMarker(string? packageFolder, string markerFileName) =>
        packageFolder is not null && File.Exists(Path.Combine(packageFolder, markerFileName));
}

public sealed record ShellLifecycleRuntimePingRequest(string Value);

public sealed record ShellLifecycleRuntimePingResponse(string Value);
