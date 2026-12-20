using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Core.TestSupport;
using System.Collections.Specialized;
using System.Net;
using System.Reflection;
using Sunder.App.Services;
using Sunder.App.ViewModels;
using Sunder.App.Views.Controls;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Notifications;
using Sunder.Sdk.Stacks;
using Xunit;

namespace Sunder.App.Tests;

[Collection(HeadlessAppCollection.Name)]
public sealed partial class PackageViewHostServiceTests
{
    [Fact]
    public async Task MissingProcessPermitDoesNotLoadAPackageAssembly()
    {
        using var scope = Sunder.Core.TestSupport.TemporaryDirectoryScope.Create("sunder-app-permit");
        var package = CreateActivePackage("example.policy");
        var folder = CreateAppPackageSource(scope.RootPath, package.PackageId);
        var source = RuntimeContractTestData.Snapshot(package.PackageId, PackageSourceKind.Dev, folder);
        await using var host = new PackageViewHostService(new AppPackageViewRegistry(), [], [], [], scope.RootPath,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync, uiDispatcher: TestUiDispatcher);
        await host.ApplyPackageDeltaAsync([package], [source]);
        Assert.Equal(0, host.LoadContextCount);
        Assert.Equal(0, host.LoadedPackageCount);
    }

    [Theory]
    [InlineData("sdkVersion", "2.0.0", "supported SDK majors")]
    [InlineData("targetFramework", "net10.0", "Target framework")]
    [InlineData("targetFramework", "net12.0", "Target framework")]
    [InlineData("avaloniaVersion", "13.0.0", "Avalonia")]
    [InlineData("avaloniaVersion", "12.2.3", "Avalonia")]
    public async Task UnsupportedTargetIsRejectedBeforeLoadingItsAssembly(string field, string value, string diagnostic)
    {
        using var scope = TemporaryDirectoryScope.Create("sunder-app-admission");
        var package = CreateActivePackage("example.admission");
        var folder = CreateAppPackageSource(scope.RootPath, package.PackageId);
        var manifestPath = Path.Combine(folder, "manifest", "sunder-package.json");
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath))!;
        manifest["targets"]![0]![field] = value;
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        var source = RuntimeContractTestData.Snapshot(package.PackageId, PackageSourceKind.Dev, folder);
        await using var host = TestAppPackageHost.Create(new AppPackageViewRegistry(), [], [], [], scope.RootPath,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync, uiDispatcher: TestUiDispatcher);
        await host.ApplyPackageDeltaAsync([], []);
        var fault = await Assert.ThrowsAsync<InvalidOperationException>(() => host.ApplyPackageDeltaAsync([package], [source]));
        Assert.Contains(diagnostic, fault.Message, StringComparison.Ordinal);
        Assert.Equal(0, host.LoadContextCount);
        Assert.Equal(0, host.LoadedPackageCount);
    }

    [Fact]
    public async Task ApplyPackageDeltaAsync_RuntimeOnlyPackageDoesNotMaterializeOrCreateAppLoadContext()
    {
        var root = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var package = CreateActivePackage("runtime.only") with { HostRoles = PackageHostRoles.Runtime };
        var downloadCalled = false;
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(),
            [],
            [],
            [],
            sessionFolder: root,
            downloadPackageUiSnapshotAsync: (_, _, _) =>
            {
                downloadCalled = true;
                return Task.CompletedTask;
            },
            uiDispatcher: TestUiDispatcher);
        try
        {
            await hostService.ApplyPackageDeltaAsync([package], []);

            Assert.False(downloadCalled);
            Assert.Equal(0, hostService.LoadedPackageCount);
            Assert.Equal(0, hostService.LoadContextCount);
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(root);
        }
    }

    [Fact]
    public async Task InitialDevPackageGeneration_StaleRuntimeSnapshotFailsForStartupRetry()
    {
        var root = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var package = CreateActivePackage("stale.package");
        var source = RuntimeContractTestData.Snapshot(
            package.PackageId,
            PackageSourceKind.Dev,
            "stale-content");
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(),
            [],
            [],
            [],
            sessionFolder: root,
            downloadPackageUiSnapshotAsync: (_, _, _) => throw new RuntimeClientException(
                HttpStatusCode.NotFound,
                "Runtime resource not found",
                "Snapshot is stale.",
                "runtime.v1.not-found"),
            uiDispatcher: TestUiDispatcher);
        try
        {
            await Assert.ThrowsAsync<StalePackageUiSnapshotException>(
                () => hostService.ApplyPackageDeltaAsync([package], [source]));
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(root);
        }
    }

    private static readonly IUiDispatcher TestUiDispatcher = new ImmediateUiDispatcher();

    [Fact]
    public void AppSharedAssemblyRegistry_SharesBridgeButNotPackageSdkOrDi()
    {
        using var registry = new AppSharedAssemblyRegistry();
        var bridge = typeof(Sunder.App.Bridge.IAppPackageEntryPointV1).Assembly;
        Assert.Same(bridge, registry.ResolveSharedAssembly(bridge.GetName()));
        foreach (var assembly in new[] { typeof(IPackageStackExporter).Assembly, typeof(IPackageContext).Assembly,
                     typeof(Sunder.Sdk.Avalonia.Hosting.AppPackageRuntime).Assembly, typeof(IServiceCollection).Assembly,
                     typeof(Microsoft.Extensions.Logging.ILoggerFactory).Assembly })
            Assert.Null(registry.ResolveSharedAssembly(assembly.GetName()));
    }

    [Fact]
    public async Task DisablePackageAsync_PublishesSanitizedDeduplicatedNotification()
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rootPath);
        var notificationCenter = new NotificationCenterService(Path.Combine(rootPath, "notifications.json"));
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(),
            [],
            [],
            [],
            sessionFolder: null,
            notificationCenter: notificationCenter,
            uiDispatcher: TestUiDispatcher);

        try
        {
            await hostService.DisablePackageAsync("agent", "Hosted view failed.", PackageFailureOrigin.AppHostedView);
            await hostService.DisablePackageAsync("agent", "Secret duplicate details.", PackageFailureOrigin.AppHostedView);

            var notification = Assert.Single(notificationCenter.ListNotifications());
            Assert.Equal("sunder.app", notification.SourcePackageId);
            Assert.Equal("Sunder", notification.SourceDisplayName);
            Assert.Equal("agent App UI unavailable", notification.Title);
            Assert.DoesNotContain("agent", notification.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Hosted view failed.", notification.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("Secret duplicate details.", notification.Message, StringComparison.Ordinal);
            Assert.True(notification.Message.Length <= 160);
            Assert.Equal(PackageNotificationSeverity.Error, notification.Severity);
            Assert.True(notificationCenter.HasUnreadTrayNotifications());
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    }

    [Fact]
    public Task DisablePackageAsync_CancelsAndDrainsPackageViewOperationsBeforeDisposal()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var probe = new WarmupNavigationProbe();
        using var serviceProvider = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        var registry = new AppPackageViewRegistry();
        registry.RegisterPackageView<WarmupNavigationPackageView>(
            "agent",
            "agent.chat",
            serviceProvider);
        await using var hostService = TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null);
        var warmup = hostService.PreloadViewAsync(
            "agent.chat",
            hostService.CurrentGenerationId,
            CancellationToken.None);
        await probe.WarmupStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var disable = hostService.DisablePackageAsync(
            "agent",
            "Hosted view failed.",
            PackageFailureOrigin.AppHostedView);
        var duplicateDisable = hostService.DisablePackageAsync(
            "agent",
            "Duplicate hosted view failure.",
            PackageFailureOrigin.AppHostedView);
        await Eventually.AssertPendingAsync(disable, () => "Primary disable completed before warmup cleanup was released.");
        await Eventually.AssertPendingAsync(duplicateDisable, () => "Duplicate disable completed before warmup cleanup was released.");
        await Eventually.AssertPendingAsync(probe.DisposalObserved.Task, () => "Package view was disposed before its warmup drained.");
        Assert.False(disable.IsCompleted);
        Assert.False(duplicateDisable.IsCompleted);
        Assert.False(probe.DisposalObserved.Task.IsCompleted);

        probe.ReleaseWarmup.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => warmup.WaitAsync(TimeSpan.FromSeconds(2)));
        await disable.WaitAsync(TimeSpan.FromSeconds(2));
        await duplicateDisable.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(probe.DisposalObserved.Task.IsCompletedSuccessfully);
    });

    [Fact]
    public async Task DisablePackageAsync_WaitsForPackageScopedBackgroundTasksToStop()
    {
        var backgroundTasks = new BackgroundTaskQueueService(maxParallelism: 1);
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(),
            [],
            [],
            [],
            sessionFolder: null,
            backgroundTaskQueue: backgroundTasks,
            uiDispatcher: TestUiDispatcher);
        var packageQueue = new PackageScopedBackgroundTaskQueue(
            "agent",
            "Agent",
            backgroundTasks,
            hostService.CurrentGenerationId);
        var processStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        packageQueue.Enqueue(new BackgroundTaskRequest(
            "Agent background work",
            "work",
            BackgroundTaskIndicator.Settings,
            BackgroundTaskConcurrencyMode.SequentialWithinGroup,
            CanCancel: false,
            async context =>
            {
                processStarted.SetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(1), context.CancellationToken);
                }
                catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
                {
                    cancellationObserved.SetResult();
                    await allowCleanup.Task;
                }
            }));
        try
        {
            await processStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var disableTask = hostService.DisablePackageAsync("agent", "Activation failed.", PackageFailureOrigin.AppActivation);
            await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.False(disableTask.IsCompleted);

            allowCleanup.SetResult();
            await disableTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.All(backgroundTasks.ListTasks(), process => Assert.Equal(BackgroundTaskState.Cancelled, process.State));
        }
        finally
        {
            allowCleanup.TrySetResult();
            await packageQueue.DisposeAsync();
            await hostService.DisposeAsync();
            await backgroundTasks.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisposeAsync_LeavesSessionFolderForProcessLifetime()
    {
        var sessionFolder = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sessionFolder);
        try
        {
            var hostService = TestAppPackageHost.Create(
                new AppPackageViewRegistry(),
                [],
                [],
                [],
                sessionFolder,
                uiDispatcher: TestUiDispatcher);

            await hostService.DisposeAsync();

            Assert.True(Directory.Exists(sessionFolder));
        }
        finally
        {
            TryDeleteDirectory(sessionFolder);
        }
    }

    [Fact]
    public async Task AppPackageSourcePreparer_Prepare_WhenManifestIdMissing_DeletesShadowFolder()
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        var packageSourceFolder = Path.Combine(rootPath, "package-source");
        Directory.CreateDirectory(sessionFolder);
        Directory.CreateDirectory(packageSourceFolder);
        Directory.CreateDirectory(Path.Combine(packageSourceFolder, "manifest"));
        File.WriteAllText(Path.Combine(packageSourceFolder, "manifest", "sunder-package.json"), "{}");

        try
        {
            var preparer = new AppPackageSourcePreparer(sessionFolder);
            var preparedSource = await PrepareSnapshotAsync(preparer, "agent", packageSourceFolder);

            Assert.Null(preparedSource);
            Assert.Empty(Directory.EnumerateDirectories(sessionFolder));
        }
        finally
        {
            TryDeleteDirectory(rootPath);
        }
    }

    [Fact]
    public async Task AppPackageSourcePreparer_MaterializesIntoAppOwnedRootSeparateFromRuntimeRoot()
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var runtimeRoot = Path.Combine(rootPath, "runtime-root");
        var appRoot = Path.Combine(rootPath, "app-root");
        var runtimeSource = CreateAppPackageSource(runtimeRoot, "agent");
        var snapshot = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, runtimeSource);
        var preparer = new AppPackageSourcePreparer(appRoot);

        try
        {
            var prepared = await preparer.PrepareAsync(
                snapshot,
                RuntimeContractTestData.DownloadSnapshotAsync,
                CancellationToken.None);

            Assert.NotNull(prepared);
            Assert.StartsWith(Path.GetFullPath(appRoot), Path.GetFullPath(prepared.Folder), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Path.GetFullPath(runtimeRoot), Path.GetFullPath(prepared.Folder), StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(runtimeSource, "manifest", "sunder-package.json")));
            Assert.True(File.Exists(Path.Combine(prepared.Folder, "manifest", "sunder-package.json")));
        }
        finally
        {
            TryDeleteDirectoryBestEffort(rootPath);
        }
    }

    [Fact]
    public async Task DisposeAsync_RejectsPublicOperations()
    {
        var dispatcher = new TrackingUiDispatcher();
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(dispatcher),
            [],
            [],
            [],
            sessionFolder: null,
            uiDispatcher: dispatcher);

        await hostService.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => hostService.ApplyPackageDeltaAsync([], []));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => hostService.DisablePackageAsync("agent", "Failed.", PackageFailureOrigin.AppActivation));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await hostService.NotifyViewNavigatedAsync("agent.chat", null));
        Assert.Throws<ObjectDisposedException>(() => hostService.FilterEnabledPackages([CreateActiveAgentPackage()]));
        Assert.Throws<ObjectDisposedException>(() => hostService.TryHandleUnhandledException(new InvalidOperationException("boom")));
        Assert.Throws<ObjectDisposedException>(() => hostService.GetOrCreateView("agent.chat"));
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => hostService.ReloadViewAsync("agent.chat").AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => hostService.InvalidateViewAsync("agent.chat").AsTask());
        Assert.Throws<ObjectDisposedException>(() => hostService.HasSettingsView("agent"));
        Assert.Throws<ObjectDisposedException>(() => hostService.ListSettingsViewPackages());
        Assert.Throws<ObjectDisposedException>(() => hostService.GetOrCreateSettingsView("agent"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NotifyViewNavigatedAsync_AfterAsynchronousAttachmentBarrier_EntersTargetOnInjectedDispatcher(
        bool useDataContextTarget)
    {
        var dispatcher = new TrackingUiDispatcher();
        var probe = new NavigationDispatcherProbe(dispatcher);
        using var serviceProvider = new ServiceCollection()
            .AddSingleton<IUiDispatcher>(dispatcher)
            .AddSingleton(probe)
            .BuildServiceProvider();
        var registry = new AppPackageViewRegistry(dispatcher);
        if (useDataContextTarget)
        {
            registry.RegisterPackageView<DispatcherDataContextPackageView>("agent", "agent.chat", serviceProvider);
        }
        else
        {
            registry.RegisterPackageView<DispatcherControlPackageView>("agent", "agent.chat", serviceProvider);
        }
        var hostService = TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null,
            uiDispatcher: dispatcher);
        var attachmentBarrierReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAttachmentBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            Assert.Null(Application.Current);
            var navigation = Task.Run(async () =>
            {
                attachmentBarrierReached.SetResult();
                await releaseAttachmentBarrier.Task.ConfigureAwait(false);
                probe.WorkerContinuationHadDispatcherAccess = dispatcher.CheckAccess();
                await hostService.NotifyViewNavigatedAsync("agent.chat", parameters: null);
            });
            await attachmentBarrierReached.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(navigation.IsCompleted);

            releaseAttachmentBarrier.SetResult();
            await navigation.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.False(probe.WorkerContinuationHadDispatcherAccess);
            Assert.True(probe.ControlCreatedWithDispatcherAccess);
            Assert.True(probe.CallbackEnteredWithDispatcherAccess);
            Assert.Equal(1, probe.NavigationCount);
            Assert.True(dispatcher.InvocationCount > 0);
        }
        finally
        {
            releaseAttachmentBarrier.TrySetResult();
            await hostService.DisposeAsync();
        }
    }

    [Fact]
    public async Task WarmupViewAsync_SerializesPresentationAndNavigationForTheSameView()
    {
        var probe = new WarmupNavigationProbe();
        using var serviceProvider = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        var registry = new AppPackageViewRegistry();
        registry.RegisterPackageView<WarmupNavigationPackageView>(
            "agent",
            "agent.chat",
            serviceProvider);
        await using var hostService = TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null,
            uiDispatcher: TestUiDispatcher);

        var warmup = hostService.PreloadViewAsync(
            "agent.chat",
            hostService.CurrentGenerationId,
            CancellationToken.None);
        await probe.WarmupStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var presented = false;
        var presentation = hostService.PrepareViewForPresentationAsync(
            "agent.chat",
            hostService.CurrentGenerationId,
            _ => presented = true,
            CancellationToken.None);
        var navigation = hostService.NotifyViewNavigatedAsync(
            "agent.chat",
            parameters: null).AsTask();

        await Eventually.AssertPendingAsync(presentation, () => "Presentation crossed an active warmup barrier.");
        await Eventually.AssertPendingAsync(navigation, () => "Navigation crossed an active warmup barrier.");
        Assert.False(presented);
        Assert.False(probe.NavigationStarted.Task.IsCompleted);

        probe.ReleaseWarmup.TrySetResult();
        Assert.NotNull(await warmup.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(await presentation.WaitAsync(TimeSpan.FromSeconds(2)));
        await navigation.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(presented);
        Assert.True(probe.NavigationStarted.Task.IsCompleted);
    }

    [Fact]
    public async Task DisposeAsync_CancelsAndDrainsInFlightViewWarmup()
    {
        var probe = new WarmupNavigationProbe { WaitForCancellation = true };
        using var serviceProvider = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        var registry = new AppPackageViewRegistry();
        registry.RegisterPackageView<WarmupNavigationPackageView>(
            "agent",
            "agent.chat",
            serviceProvider);
        var hostService = TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null,
            uiDispatcher: TestUiDispatcher);
        var warmup = hostService.PreloadViewAsync(
            "agent.chat",
            hostService.CurrentGenerationId,
            CancellationToken.None);
        await probe.WarmupStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var disposal = hostService.DisposeAsync().AsTask();
        await probe.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(disposal.IsCompleted);

        probe.ReleaseCancellationCleanup.TrySetResult();
        await disposal.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => warmup.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task PresentationBeforePreload_SkipsLateWarmupForPresentedView()
    {
        var probe = new WarmupNavigationProbe();
        using var serviceProvider = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        var registry = new AppPackageViewRegistry();
        registry.RegisterPackageView<WarmupNavigationPackageView>(
            "agent",
            "agent.chat",
            serviceProvider);
        await using var hostService = TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null,
            uiDispatcher: TestUiDispatcher);

        var presentation = hostService.PrepareViewForPresentationAsync(
            "agent.chat",
            hostService.CurrentGenerationId,
            _ => true,
            CancellationToken.None);
        await probe.WarmupStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(presentation.IsCompleted);

        probe.ReleaseWarmup.TrySetResult();
        Assert.True(await presentation.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.NotNull(await hostService.PreloadViewAsync(
            "agent.chat",
            hostService.CurrentGenerationId,
            CancellationToken.None));

        Assert.Equal(1, probe.WarmupCount);
    }

    [Fact]
    public Task ReloadViewAsync_WaitsForInFlightWarmupBeforeReplacingControl()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var probe = new WarmupNavigationProbe();
        using var serviceProvider = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        var registry = new AppPackageViewRegistry();
        registry.RegisterPackageView<WarmupNavigationPackageView>(
            "agent",
            "agent.chat",
            serviceProvider);
        await using var hostService = TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null);
        var warmup = hostService.PreloadViewAsync(
            "agent.chat",
            hostService.CurrentGenerationId,
            CancellationToken.None);
        await probe.WarmupStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var reload = hostService.ReloadViewAsync("agent.chat").AsTask();
        var navigation = hostService.NotifyViewNavigatedAsync(
            "agent.chat",
            parameters: null,
            hostService.CurrentGenerationId,
            CancellationToken.None);
        await Eventually.AssertPendingAsync(reload, () => "Reload crossed an active warmup barrier.");
        await Eventually.AssertPendingAsync(navigation.AsTask(), () => "Navigation crossed an active warmup barrier.");
        Assert.False(reload.IsCompleted);
        Assert.False(navigation.IsCompleted);

        probe.ReleaseWarmup.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => warmup.WaitAsync(TimeSpan.FromSeconds(2)));
        var replacement = await reload.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotNull(replacement);
        Assert.True(await navigation.AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(probe.NavigationStarted.Task.IsCompletedSuccessfully);
    });

    [Fact]
    public async Task NavigationCallback_CanReenterSameViewPresentationWithoutDeadlock()
    {
        var probe = new ReentrantNavigationProbe();
        using var serviceProvider = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        var registry = new AppPackageViewRegistry();
        registry.RegisterPackageView<ReentrantNavigationPackageView>(
            "agent",
            "agent.chat",
            serviceProvider);
        await using var hostService = TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null,
            uiDispatcher: TestUiDispatcher);
        probe.OnNavigateAsync = async cancellationToken =>
        {
            await hostService.CancelViewNavigationAsync(
                "agent.chat",
                hostService.CurrentGenerationId);
            Assert.True(await hostService.PrepareViewForPresentationAsync(
                "agent.chat",
                hostService.CurrentGenerationId,
                _ => true,
                cancellationToken));
        };

        await hostService.NotifyViewNavigatedAsync("agent.chat", parameters: null)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, probe.NavigationCount);
    }

    [Fact]
    public async Task EscapedNavigationScope_DoesNotBypassActiveViewGate()
    {
        var probe = new ReentrantNavigationProbe();
        using var serviceProvider = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        var registry = new AppPackageViewRegistry();
        registry.RegisterPackageView<ReentrantNavigationPackageView>(
            "agent",
            "agent.chat",
            serviceProvider);
        await using var hostService = TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null,
            uiDispatcher: TestUiDispatcher);
        var releaseEscapedOperation = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondNavigationStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondNavigation = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool>? escapedOperation = null;
        probe.OnNavigateAsync = async cancellationToken =>
        {
            if (probe.NavigationCount == 1)
            {
                escapedOperation = Task.Run(async () =>
                {
                    await releaseEscapedOperation.Task;
                    return await hostService.PrepareViewForPresentationAsync(
                        "agent.chat",
                        hostService.CurrentGenerationId,
                        _ => true,
                        CancellationToken.None);
                });
                return;
            }

            secondNavigationStarted.TrySetResult();
            await releaseSecondNavigation.Task.WaitAsync(cancellationToken);
        };

        await hostService.NotifyViewNavigatedAsync("agent.chat", parameters: null);
        var secondNavigation = hostService.NotifyViewNavigatedAsync(
            "agent.chat",
            parameters: null).AsTask();
        await secondNavigationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        releaseEscapedOperation.TrySetResult();
        var pendingEscapedOperation = await Eventually.ObserveAsync(
            _ => ValueTask.FromResult(escapedOperation),
            static operation => operation is not null,
            TimeSpan.FromSeconds(2),
            describe: (operation, error) => $"escapedOperation={operation?.Status.ToString() ?? "<not-created>"}; error={error?.Message}");
        Assert.NotNull(pendingEscapedOperation);
        await Eventually.AssertPendingAsync(
            pendingEscapedOperation,
            () => "Escaped presentation bypassed the active navigation gate.");

        releaseSecondNavigation.TrySetResult();
        await secondNavigation.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(await pendingEscapedOperation.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task ReentrantNavigationCancellation_CancelsQueuedSuccessorWithoutDeadlock()
    {
        var probe = new ReentrantNavigationProbe();
        using var serviceProvider = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        var registry = new AppPackageViewRegistry();
        registry.RegisterPackageView<ReentrantNavigationPackageView>(
            "agent",
            "agent.chat",
            serviceProvider);
        await using var hostService = TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null,
            uiDispatcher: TestUiDispatcher);
        Task? successor = null;
        probe.OnNavigateAsync = async cancellationToken =>
        {
            if (probe.NavigationCount == 1)
            {
                successor = hostService.NotifyViewNavigatedAsync(
                    "agent.chat",
                    parameters: null).AsTask();
                await hostService.CancelViewNavigationAsync(
                    "agent.chat",
                    hostService.CurrentGenerationId);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => successor);
                return;
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            hostService.NotifyViewNavigatedAsync("agent.chat", parameters: null)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(2, probe.NavigationCount);
    }

    [Fact]
    public Task CanceledQueuedReset_PreservesPredecessorBarrierForLaterOperations()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var probe = new WarmupNavigationProbe();
        using var serviceProvider = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        var registry = new AppPackageViewRegistry();
        registry.RegisterPackageView<WarmupNavigationPackageView>(
            "agent",
            "agent.chat",
            serviceProvider);
        await using var hostService = TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null);
        var warmup = hostService.PreloadViewAsync(
            "agent.chat",
            hostService.CurrentGenerationId,
            CancellationToken.None);
        await probe.WarmupStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var firstReset = hostService.ReloadViewAsync("agent.chat").AsTask();
        using var resetCancellation = new CancellationTokenSource();
        var canceledReset = hostService.ReloadViewAsync(
            "agent.chat",
            resetCancellation.Token).AsTask();
        var presentation = hostService.PrepareViewForPresentationAsync(
            "agent.chat",
            hostService.CurrentGenerationId,
            _ => true,
            CancellationToken.None);

        resetCancellation.Cancel();
        await Eventually.AssertPendingAsync(canceledReset, () => "Canceled queued reset completed before its predecessor retired.");
        await Eventually.AssertPendingAsync(presentation, () => "Presentation crossed the predecessor reset barrier.");
        Assert.False(canceledReset.IsCompleted);
        Assert.False(presentation.IsCompleted);

        probe.ReleaseWarmup.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => warmup.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.NotNull(await firstReset.WaitAsync(TimeSpan.FromSeconds(2)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => canceledReset.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(await presentation.WaitAsync(TimeSpan.FromSeconds(2)));
    });

    [Fact]
    public async Task GenerationFencedNavigation_RevalidatesRequestBeforeCallbackStarts()
    {
        var probe = new ReentrantNavigationProbe();
        using var serviceProvider = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        var registry = new AppPackageViewRegistry();
        registry.RegisterPackageView<ReentrantNavigationPackageView>(
            "agent",
            "agent.chat",
            serviceProvider);
        await using var hostService = TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null,
            uiDispatcher: TestUiDispatcher);

        var notified = await hostService.NotifyViewNavigatedAsync(
            "agent.chat",
            parameters: null,
            hostService.CurrentGenerationId,
            CancellationToken.None,
            canStart: () => false);

        Assert.False(notified);
        Assert.Equal(0, probe.NavigationCount);
    }

    [Fact]
    public async Task GenerationFencedNavigation_RevalidatesRequestAfterWaitingForViewGate()
    {
        var probe = new WarmupNavigationProbe();
        using var serviceProvider = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        var registry = new AppPackageViewRegistry();
        registry.RegisterPackageView<WarmupNavigationPackageView>(
            "agent",
            "agent.chat",
            serviceProvider);
        await using var hostService = TestAppPackageHost.Create(
            registry,
            [],
            [serviceProvider],
            [],
            sessionFolder: null,
            uiDispatcher: TestUiDispatcher);
        var warmup = hostService.PreloadViewAsync(
            "agent.chat",
            hostService.CurrentGenerationId,
            CancellationToken.None);
        await probe.WarmupStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var canStart = true;
        var navigation = hostService.NotifyViewNavigatedAsync(
            "agent.chat",
            parameters: null,
            hostService.CurrentGenerationId,
            CancellationToken.None,
            () => canStart);

        canStart = false;
        probe.ReleaseWarmup.TrySetResult();

        Assert.NotNull(await warmup.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(await navigation.AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(probe.NavigationStarted.Task.IsCompleted);
    }

    [Fact]
    public void AppSharedAssemblyRegistry_WhenRequestedVersionIsOlderThanLoadedVersion_AllowsBinding()
    {
        var requested = new AssemblyName("Sunder.Package.Agent.Contracts, Version=1.0.2.0, Culture=neutral, PublicKeyToken=null");
        var loaded = new AssemblyName("Sunder.Package.Agent.Contracts, Version=1.0.3.0, Culture=neutral, PublicKeyToken=null");

        Assert.True(AppSharedAssemblyRegistry.IsSharedAssemblyReferenceSatisfiedBy(requested, loaded));
        Assert.False(AppSharedAssemblyRegistry.IsSharedAssemblyReferenceSatisfiedBy(loaded, requested));
    }

    [Fact]
    public void AppSharedAssemblyRegistry_RejectsHigherMajorAndDifferentContractIdentity()
    {
        var requested = new AssemblyName("Example.Contracts, Version=1.2.0.0, Culture=neutral, PublicKeyToken=0011223344556677");
        var higherMajor = new AssemblyName("Example.Contracts, Version=2.0.0.0, Culture=neutral, PublicKeyToken=0011223344556677");
        var unrelated = new AssemblyName("Example.Contracts, Version=1.3.0.0, Culture=neutral, PublicKeyToken=8899aabbccddeeff");

        Assert.False(AppSharedAssemblyRegistry.IsSharedAssemblyReferenceSatisfiedBy(requested, higherMajor));
        Assert.False(AppSharedAssemblyRegistry.IsSharedAssemblyReferenceSatisfiedBy(requested, unrelated));
    }

    [Fact]
    public void AppPackageAssemblyTracker_ResolvesPackageFromExceptionStackFrame()
    {
        var tracker = new AppPackageAssemblyTracker();
        tracker.RegisterPackageAssembly("agent", typeof(PackageStackFrame).Assembly);

        var exception = Assert.Throws<FormatException>(PackageStackFrame.ThrowFrameworkException);

        Assert.Equal("agent", tracker.ResolvePackageId(exception));
    }

    [Fact]
    public void CleanupStaleSessions_RemovesFoldersWithoutRunningOwner()
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var activeFolder = Path.Combine(rootPath, $"20260511190000-{Environment.ProcessId}-{Guid.NewGuid():N}");
        var staleFolder = Path.Combine(rootPath, $"20260511190001-{int.MaxValue}-{Guid.NewGuid():N}");
        var legacyFolder = Path.Combine(rootPath, $"20260511190002-{Guid.NewGuid():N}");
        Directory.CreateDirectory(activeFolder);
        Directory.CreateDirectory(staleFolder);
        Directory.CreateDirectory(legacyFolder);
        try
        {
            AppPackageSessionDirectories.CleanupStaleSessions(rootPath);

            Assert.True(Directory.Exists(activeFolder));
            Assert.False(Directory.Exists(staleFolder));
            Assert.False(Directory.Exists(legacyFolder));
        }
        finally
        {
            TryDeleteDirectory(rootPath);
        }
    }

    [Fact]
    public Task ApplyPackageGenerationAsync_WhenContentIsUnchanged_ReusesVerifiedSnapshotCache()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var source = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
        var downloadCount = 0;
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(),
            [],
            [],
            [],
            sessionFolder,
            downloadPackageUiSnapshotAsync: async (snapshot, destination, cancellationToken) =>
            {
                downloadCount++;
                await RuntimeContractTestData.DownloadSnapshotAsync(snapshot, destination, cancellationToken);
            });

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [source]);
            await hostService.ApplyPackageDeltaAsync([package], [source], ["agent"]);

            Assert.Equal(1, downloadCount);
            Assert.Equal(1, hostService.CachedSnapshotCount);
            Assert.NotNull(hostService.GetOrCreateView("agent.chat"));
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public Task ApplyPackageGenerationAsync_KeepsCandidateRegistrationsInvisibleUntilCommit()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        var gatePath = Path.Combine(rootPath, "activation-gate");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var firstSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(), [], [], [], sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync);

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [firstSource]);
            var currentView = hostService.GetOrCreateView("agent.chat");
            Assert.NotNull(currentView);
            File.WriteAllText(
                Path.Combine(packageSourceFolder, ShellLifecycleTestPackageModule.ActivationGatePathFileName),
                gatePath);
            var replacementSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);

            var replacement = hostService.ApplyPackageDeltaAsync([package], [replacementSource], ["agent"]);
            await WaitForFileAsync(gatePath + ".started");

            Assert.Equal(1, hostService.PendingQuarantineCandidateCount);
            Assert.Same(currentView, hostService.GetOrCreateView("agent.chat"));
            Assert.False(GetIsDisposed(currentView));

            File.WriteAllText(gatePath + ".release", string.Empty);
            await replacement.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, hostService.PendingQuarantineCandidateCount);
            Assert.NotSame(currentView, hostService.GetOrCreateView("agent.chat"));
        }
        finally
        {
            File.WriteAllText(gatePath + ".release", string.Empty);
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public Task InitialCandidateManagedFaultDuringStaging_IsAttributedAndRebuiltDisabled()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var source = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(), [], [], [], sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync);
        var initialGenerationId = hostService.CurrentGenerationId;
        Control? faultingCandidateView = null;
        var preparationCount = 0;
        var handled = false;

        try
        {
            var enabledPackages = await hostService.ApplyPackageGenerationAsync(
                CreateRuntimeSnapshot(package, source, generation: 1),
                [source],
                retryDisabledPackageIds: null,
                async (candidate, activePackages, cancellationToken) =>
                {
                    if (Interlocked.Increment(ref preparationCount) == 1)
                    {
                        Assert.Single(activePackages);
                        await candidate.StabilizeViewAsync(
                            "agent.chat",
                            stageView: view => faultingCandidateView = view,
                            cancellationToken: cancellationToken);
                        var fault = await Assert.ThrowsAsync<FormatException>(() =>
                            InvokePendingCandidateManagedFaultAsync(faultingCandidateView!));
                        handled = hostService.TryHandleUnhandledException(fault);
                    }
                    return null;
                },
                CancellationToken.None);
            await hostService.WaitForRetirementsAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(handled);
            Assert.Equal(2, preparationCount);
            Assert.Empty(enabledPackages);
            Assert.NotEqual(initialGenerationId, hostService.CurrentGenerationId);
            Assert.True(hostService.IsPackageAppUiQuarantined("agent"));
            Assert.Null(hostService.GetOrCreateView("agent.chat"));
            Assert.NotNull(faultingCandidateView);
            Assert.True(GetIsDisposed(faultingCandidateView));
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public Task ChangedContentCandidateManagedFaultDuringStaging_PreservesCurrentGeneration()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var currentSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(), [], [], [], sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync);
        Control? faultingCandidateView = null;
        WeakReference? candidateLoadContext = null;
        var handled = false;

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [currentSource]);
            var currentGenerationId = hostService.CurrentGenerationId;
            var currentView = Assert.IsAssignableFrom<Control>(
                hostService.GetOrCreateView("agent.chat"));
            File.WriteAllText(Path.Combine(packageSourceFolder, "replacement-content"), string.Empty);
            var replacementSource = RuntimeContractTestData.Snapshot(
                "agent",
                PackageSourceKind.Dev,
                packageSourceFolder);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                hostService.ApplyPackageGenerationAsync(
                    CreateRuntimeSnapshot(package, replacementSource, generation: 2),
                    [replacementSource],
                    retryDisabledPackageIds: null,
                    async (candidate, _, cancellationToken) =>
                    {
                        await candidate.StabilizeViewAsync(
                            "agent.chat",
                            stageView: view =>
                            {
                                faultingCandidateView = view;
                                candidateLoadContext = new WeakReference(
                                    System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(
                                        view.GetType().Assembly)!);
                            },
                            cancellationToken: cancellationToken);
                        var fault = await Assert.ThrowsAsync<FormatException>(() =>
                            InvokePendingCandidateManagedFaultAsync(faultingCandidateView!));
                        handled = hostService.TryHandleUnhandledException(fault);
                        return null;
                    },
                    CancellationToken.None));
            await hostService.WaitForRetirementsAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Contains("asynchronous managed fault", error.Message, StringComparison.Ordinal);
            Assert.True(handled);
            Assert.Equal(currentGenerationId, hostService.CurrentGenerationId);
            Assert.Same(currentView, hostService.GetOrCreateView("agent.chat"));
            Assert.False(GetIsDisposed(currentView));
            Assert.False(hostService.IsPackageAppUiQuarantined("agent"));
            Assert.Single(hostService.FilterEnabledPackages([package]));
            Assert.NotNull(faultingCandidateView);
            Assert.True(GetIsDisposed(faultingCandidateView));
            Assert.NotNull(candidateLoadContext);
            faultingCandidateView = null;
            await WaitForCollectionAsync(candidateLoadContext);
            Assert.False(candidateLoadContext.IsAlive);
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public Task RejectedCandidateLateFaultBeforeRetirementCompletes_RemainsContained()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var currentSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
        var rejectedRetirementStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRejectedRetirement = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var retirementCount = 0;

        async ValueTask RetireAsync(AppPackageGeneration generation)
        {
            if (Interlocked.Increment(ref retirementCount) == 2)
            {
                rejectedRetirementStarted.TrySetResult();
                await releaseRejectedRetirement.Task;
            }
            await generation.DisposeAsync();
        }

        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(), [], [], [], sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync,
            retireGenerationAsync: RetireAsync);
        Control? rejectedCandidateView = null;
        var firstFaultHandled = false;

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [currentSource]);
            await hostService.WaitForRetirementsAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var currentGenerationId = hostService.CurrentGenerationId;
            var currentView = Assert.IsAssignableFrom<Control>(
                hostService.GetOrCreateView("agent.chat"));
            File.WriteAllText(Path.Combine(packageSourceFolder, "replacement-content"), string.Empty);
            var replacementSource = RuntimeContractTestData.Snapshot(
                "agent",
                PackageSourceKind.Dev,
                packageSourceFolder);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                hostService.ApplyPackageGenerationAsync(
                    CreateRuntimeSnapshot(package, replacementSource, generation: 2),
                    [replacementSource],
                    retryDisabledPackageIds: null,
                    async (candidate, _, cancellationToken) =>
                    {
                        await candidate.StabilizeViewAsync(
                            "agent.chat",
                            stageView: view => rejectedCandidateView = view,
                            cancellationToken: cancellationToken);
                        var firstFault = await Assert.ThrowsAsync<FormatException>(() =>
                            InvokePendingCandidateManagedFaultAsync(rejectedCandidateView!));
                        firstFaultHandled = hostService.TryHandleUnhandledException(firstFault);
                        return null;
                    },
                    CancellationToken.None));
            await rejectedRetirementStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var lateFault = await Assert.ThrowsAsync<FormatException>(() =>
                InvokePendingCandidateManagedFaultAsync(rejectedCandidateView!));

            Assert.True(firstFaultHandled);
            Assert.Equal(1, hostService.PendingQuarantineCandidateCount);
            Assert.True(hostService.TryHandleUnhandledException(lateFault));
            Assert.Equal(currentGenerationId, hostService.CurrentGenerationId);
            Assert.Same(currentView, hostService.GetOrCreateView("agent.chat"));
            Assert.False(GetIsDisposed(currentView));
            Assert.False(hostService.IsPackageAppUiQuarantined("agent"));

            releaseRejectedRetirement.TrySetResult();
            await hostService.WaitForRetirementsAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(0, hostService.PendingQuarantineCandidateCount);
            Assert.False(hostService.TryHandleUnhandledException(lateFault));
            Assert.Equal(currentGenerationId, hostService.CurrentGenerationId);
        }
        finally
        {
            releaseRejectedRetirement.TrySetResult();
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public Task ChangedContentCandidateManagedFaultAcceptedAtCommit_RollsBackCandidate()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var currentSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(), [], [], [], sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync);
        Control? faultingCandidateView = null;
        var handled = false;

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [currentSource]);
            var currentGenerationId = hostService.CurrentGenerationId;
            var currentView = Assert.IsAssignableFrom<Control>(
                hostService.GetOrCreateView("agent.chat"));
            File.WriteAllText(Path.Combine(packageSourceFolder, "replacement-content"), string.Empty);
            var replacementSource = RuntimeContractTestData.Snapshot(
                "agent",
                PackageSourceKind.Dev,
                packageSourceFolder);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                hostService.ApplyPackageGenerationAsync(
                    [package],
                    [replacementSource],
                    retryDisabledPackageIds: null,
                    _ =>
                    {
                        faultingCandidateView = Assert.IsAssignableFrom<Control>(
                            hostService.GetOrCreateView("agent.chat"));
                        var fault = Assert.Throws<FormatException>(() =>
                            InvokePendingCandidateManagedFaultAsync(faultingCandidateView)
                                .GetAwaiter()
                                .GetResult());
                        handled = hostService.TryHandleUnhandledException(fault);
                    },
                    CancellationToken.None));
            await hostService.WaitForRetirementsAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Contains("asynchronous managed fault", error.Message, StringComparison.Ordinal);
            Assert.True(handled);
            Assert.Equal(currentGenerationId, hostService.CurrentGenerationId);
            Assert.Same(currentView, hostService.GetOrCreateView("agent.chat"));
            Assert.False(GetIsDisposed(currentView));
            Assert.False(hostService.IsPackageAppUiQuarantined("agent"));
            Assert.NotNull(faultingCandidateView);
            Assert.True(GetIsDisposed(faultingCandidateView));
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public Task ApplyPackageGenerationAsync_CommitsReplacementBeforeRetiringDetachedGeneration()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var firstSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
        var resourceAssemblies = new AppPackageResourceAssemblyRegistry();
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(), [], [], [], sessionFolder,
            resourceAssemblyRegistry: resourceAssemblies,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync);

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [firstSource]);
            var oldView = hostService.GetOrCreateView("agent.chat");
            Assert.NotNull(oldView);
            Assert.True(resourceAssemblies.TryGetAssembly(oldView.GetType().Assembly.GetName().Name!, out var oldResourceAssembly));
            Assert.Same(oldView.GetType().Assembly, oldResourceAssembly);
            File.WriteAllText(Path.Combine(packageSourceFolder, "replacement-content"), string.Empty);
            var replacementSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
            object? replacementView = null;

            await hostService.ApplyPackageGenerationAsync(
                [package],
                [replacementSource],
                ["agent"],
                activePackages =>
                {
                    Assert.Single(activePackages);
                    Assert.False(GetIsDisposed(oldView));
                    replacementView = hostService.GetOrCreateView("agent.chat");
                    Assert.NotNull(replacementView);
                    Assert.NotSame(oldView, replacementView);
                    Assert.Equal(1, hostService.LoadedPackageCount);
                    Assert.True(resourceAssemblies.TryGetAssembly(replacementView.GetType().Assembly.GetName().Name!, out var replacementResourceAssembly));
                    Assert.Same(replacementView.GetType().Assembly, replacementResourceAssembly);
                },
                CancellationToken.None);
            await hostService.WaitForRetirementsAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(GetIsDisposed(oldView));
            Assert.Equal(0, hostService.RetirementFailureCount);
            Assert.Same(replacementView, hostService.GetOrCreateView("agent.chat"));
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public Task ApplyPackageGenerationAsync_WhenRetiredGenerationCleanupFails_KeepsCommittedCandidateLive()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var retirementCount = 0;
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(), [], [], [], sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync,
            retireGenerationAsync: generation => ++retirementCount == 2
                ? ValueTask.FromException(new InvalidOperationException("retirement fault"))
                : generation.DisposeAsync());

        try
        {
            var firstSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
            await hostService.ApplyPackageDeltaAsync([package], [firstSource]);
            var retiredView = hostService.GetOrCreateView("agent.chat");
            Assert.NotNull(retiredView);
            File.WriteAllText(Path.Combine(packageSourceFolder, "replacement-content"), string.Empty);
            var replacementSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);

            await hostService.ApplyPackageDeltaAsync([package], [replacementSource], ["agent"]);
            await hostService.WaitForRetirementsAsync().WaitAsync(TimeSpan.FromSeconds(5));

            var committedView = hostService.GetOrCreateView("agent.chat");
            Assert.NotNull(committedView);
            Assert.NotSame(retiredView, committedView);
            Assert.False(GetIsDisposed(committedView));
            Assert.Equal(1, hostService.LoadedPackageCount);
            Assert.Equal(2, retirementCount);
            Assert.Equal(1, hostService.RetirementFailureCount);
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public Task ApplyPackageGenerationAsync_WhenRetirementHangs_ReturnsAfterCommitAndQuarantinesCleanup()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var retirementStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetirement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var quarantinedRetirementCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retirementCount = 0;

        async ValueTask RetireAsync(AppPackageGeneration generation)
        {
            if (Interlocked.Increment(ref retirementCount) == 1)
            {
                retirementStarted.SetResult();
                await releaseRetirement.Task;
                await generation.DisposeAsync();
                quarantinedRetirementCompleted.SetResult();
                return;
            }
            await generation.DisposeAsync();
        }

        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(), [], [], [], sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync,
            retireGenerationAsync: RetireAsync,
            retirementBudget: TimeSpan.FromMilliseconds(40),
            retirementDrainBudget: TimeSpan.FromMilliseconds(250));

        try
        {
            var source = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);

            await hostService.ApplyPackageDeltaAsync([package], [source]).WaitAsync(TimeSpan.FromSeconds(2));
            await retirementStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var firstView = hostService.GetOrCreateView("agent.chat");
            Assert.NotNull(firstView);
            File.WriteAllText(Path.Combine(packageSourceFolder, "replacement-content"), string.Empty);
            var replacementSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);

            await hostService.ApplyPackageDeltaAsync([package], [replacementSource], ["agent"])
                .WaitAsync(TimeSpan.FromSeconds(2));

            Assert.NotSame(firstView, hostService.GetOrCreateView("agent.chat"));
            await hostService.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(hostService.QuarantinedRetirementCount >= 1);
            Assert.True(hostService.RetirementFailureCount >= 1);
        }
        finally
        {
            releaseRetirement.TrySetResult();
            await quarantinedRetirementCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public Task ApplyPackageDeltaAsync_WhenActivationFails_RollsBackRegisteredViewsBeforeReload()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        File.WriteAllText(Path.Combine(packageSourceFolder, ShellLifecycleTestPackageModule.ThrowAfterViewMarkerFileName), string.Empty);
        var package = CreateActiveAgentPackage();
        var source = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
        var viewRegistry = new AppPackageViewRegistry();
        var notificationCenter = new NotificationCenterService(
            Path.Combine(rootPath, "notifications.json"));
        var hostService = TestAppPackageHost.Create(
            viewRegistry,
            [],
            [],
            [],
            sessionFolder,
            notificationCenter: notificationCenter,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync);

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [source]);

            Assert.Empty(viewRegistry.ListPackageViewIds("agent"));
            var activationNotification = Assert.Single(notificationCenter.ListNotifications());
            Assert.Equal("Agent App UI unavailable", activationNotification.Title);
            Assert.DoesNotContain(
                "Test package requested activation failure",
                activationNotification.Message,
                StringComparison.Ordinal);

            File.Delete(Path.Combine(packageSourceFolder, ShellLifecycleTestPackageModule.ThrowAfterViewMarkerFileName));
            File.WriteAllText(Path.Combine(packageSourceFolder, ShellLifecycleTestPackageModule.SkipViewMarkerFileName), string.Empty);
            var replacementSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
            await hostService.ApplyPackageDeltaAsync([package], [replacementSource], ["agent"]);

            Assert.Empty(viewRegistry.ListPackageViewIds("agent"));
            Assert.Null(hostService.GetOrCreateView("agent.chat"));
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public Task DisablePackageAsync_WhenPackageLoaded_UnloadsResourcesAndKeepsPackageDisabled()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var source = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(),
            [],
            [],
            [],
            sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync);

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [source]);
            var view = hostService.GetOrCreateView("agent.chat");
            Assert.NotNull(view);

            await hostService.DisablePackageAsync("agent", "Hosted view failed.", PackageFailureOrigin.AppHostedView);

            Assert.True(Assert.IsType<bool>(view.GetType().GetProperty(nameof(ShellLifecycleThreadAffinedPackageView.IsDisposed))?.GetValue(view)));
            Assert.Null(hostService.GetOrCreateView("agent.chat"));
            Assert.Empty(hostService.FilterEnabledPackages([package]));
            Assert.Equal(0, hostService.LoadedPackageCount);
            Assert.Equal(0, hostService.OwnedDisposableCount);
            Assert.Equal(0, hostService.LoadContextCount);
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public Task ApplyPackageDeltaAsync_WhenPackageDisabled_DoesNotReloadUntilForced()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var source = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(),
            [],
            [],
            [],
            sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync);

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [source]);
            await hostService.DisablePackageAsync("agent", "Hosted view failed.", PackageFailureOrigin.AppHostedView);

            await hostService.ApplyPackageDeltaAsync([package], [source]);

            Assert.Null(hostService.GetOrCreateView("agent.chat"));
            Assert.Empty(hostService.FilterEnabledPackages([package]));

            await hostService.ApplyPackageDeltaAsync([package], [source], ["agent"]);

            Assert.NotNull(hostService.GetOrCreateView("agent.chat"));
            Assert.NotEmpty(hostService.FilterEnabledPackages([package]));
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public Task AttributedPackageFault_AutomaticRecoveryIsFreshOnceAndReplacementFaultIsTerminal()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(
            Path.GetTempPath(),
            "sunder-app-tests",
            Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var source = RuntimeContractTestData.Snapshot(
            "agent",
            PackageSourceKind.Dev,
            packageSourceFolder);
        var rpcHandler = new TargetLifetimeRpcHandler();
        using var runtimeTransport = new RuntimeClientTransport(
            () => new RuntimeConnectionInfo(
                new Uri("http://127.0.0.1:5199"),
                "test-token"),
            rpcHandler);
        var notificationCenter = new NotificationCenterService(
            Path.Combine(rootPath, "notifications.json"));
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(),
            [],
            [],
            [],
            sessionFolder,
            notificationCenter: notificationCenter,
            getRuntimeConnectionInfo: runtimeTransport.GetConnectionInfo,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync);
        using var tasks = new OwnedTaskObserver(nameof(PackageViewHostServiceTests));
        var releaseRecovery = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var recoveryStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var recoveryCandidateReady = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRecoveryCandidate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var recoveryApplied = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRecoveryCompletion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var recoveryCount = 0;
        Control? originalView = null;
        var cleanupProvenBeforeRecovery = false;
        AppPackageUiRecoveryRequest? recoveryRequest = null;
        hostService.PackageUiRecoveryRequested += request => recoveryRequest ??= request;
        using var recoveryCoordinator = new AppPackageUiRecoveryCoordinator(
            hostService,
            async (_, _, cancellationToken) =>
            {
                Interlocked.Increment(ref recoveryCount);
                cleanupProvenBeforeRecovery = originalView is not null
                    && GetIsDisposed(originalView)
                    && rpcHandler.CloseCount == 1;
                recoveryStarted.TrySetResult();
                await releaseRecovery.Task.WaitAsync(cancellationToken);
                await hostService.ApplyPackageGenerationAsync(
                    CreateRuntimeSnapshot(package, source, generation: 1),
                    [source],
                    AppPackageQuarantineRetryIntent.ForAutomaticPackageRecovery("agent"),
                    async (_, _, prepareCancellationToken) =>
                    {
                        recoveryCandidateReady.TrySetResult();
                        await releaseRecoveryCandidate.Task.WaitAsync(
                            prepareCancellationToken);
                        return null;
                    },
                    cancellationToken);
                recoveryApplied.TrySetResult();
                await releaseRecoveryCompletion.Task.WaitAsync(cancellationToken);
                return AppPackageUiRecoveryPresentationOutcome.Applied;
            },
            tasks);

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [source]);
            var originalGenerationId = hostService.CurrentGenerationId;
            originalView = Assert.IsAssignableFrom<Control>(
                hostService.GetOrCreateView("agent.chat"));
            var originalProvider = originalView.GetType()
                .GetProperty(nameof(ShellLifecycleThreadAffinedPackageView.ServiceProvider))!
                .GetValue(originalView);
            var originalTargetLifetime = originalView.GetType()
                .GetProperty(nameof(ShellLifecycleThreadAffinedPackageView.RuntimeClient))!
                .GetValue(originalView);
            var originalLoadContext = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(
                originalView.GetType().Assembly);
            var fault = await Assert.ThrowsAsync<FormatException>(() =>
                InvokePendingCandidateManagedFaultAsync(originalView));

            Assert.False(hostService.TryHandleUnhandledException(
                new AggregateException(
                    fault,
                    new InvalidOperationException("unattributed branch"))));
            Assert.False(hostService.TryHandleUnhandledException(
                new AggregateException(fault, new OutOfMemoryException())));
            Assert.Equal(0, recoveryCoordinator.AttemptedRecoveryCount);
            Assert.True(hostService.TryHandleUnhandledException(fault));
            Assert.True(hostService.TryHandleUnobservedTaskException(
                new AggregateException(fault)));
            Assert.Equal(1, hostService.AcceptedPackageFaultCount);
            Assert.NotNull(recoveryRequest);
            Assert.Empty(notificationCenter.ListNotifications());
            Assert.Equal(
                AppPackageUiCleanupOutcome.Proven,
                await recoveryRequest.CleanupCompletion.WaitAsync(TimeSpan.FromSeconds(2)));
            await recoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.True(cleanupProvenBeforeRecovery);
            Assert.Equal(1, Volatile.Read(ref recoveryCount));
            Assert.Equal(1, recoveryCoordinator.AttemptedRecoveryCount);
            releaseRecovery.SetResult();
            await recoveryCandidateReady.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(hostService.TryHandleUnobservedTaskException(
                new AggregateException(fault)));
            releaseRecoveryCandidate.SetResult();
            await recoveryApplied.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Empty(notificationCenter.ListNotifications());
            Assert.NotEqual(originalGenerationId, hostService.CurrentGenerationId);
            Assert.False(hostService.IsPackageAppUiQuarantined("agent"));
            var replacementView = Assert.IsAssignableFrom<Control>(
                hostService.GetOrCreateView("agent.chat"));
            var replacementProvider = replacementView.GetType()
                .GetProperty(nameof(ShellLifecycleThreadAffinedPackageView.ServiceProvider))!
                .GetValue(replacementView);
            var replacementTargetLifetime = replacementView.GetType()
                .GetProperty(nameof(ShellLifecycleThreadAffinedPackageView.RuntimeClient))!
                .GetValue(replacementView);
            var replacementLoadContext = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(
                replacementView.GetType().Assembly);
            Assert.NotSame(originalView, replacementView);
            Assert.NotSame(originalProvider, replacementProvider);
            Assert.NotSame(originalTargetLifetime, replacementTargetLifetime);
            Assert.NotSame(originalLoadContext, replacementLoadContext);
            Assert.Equal(2, rpcHandler.OpenCount);
            Assert.Equal(1, rpcHandler.CloseCount);

            var replacementFault = await Assert.ThrowsAsync<FormatException>(() =>
                InvokePendingCandidateManagedFaultAsync(replacementView));
            Assert.True(hostService.TryHandleUnhandledException(replacementFault));
            await TestSupport.AsyncAssert.WaitForConditionAsync(
                () => hostService.IsPackageAppUiQuarantined("agent")
                    && GetIsDisposed(replacementView)
                    && notificationCenter.ListNotifications().Count == 1
                    && rpcHandler.CloseCount == 2);

            Assert.Equal(1, Volatile.Read(ref recoveryCount));
            Assert.Equal(1, recoveryCoordinator.AttemptedRecoveryCount);
            Assert.Equal(2, hostService.AcceptedPackageFaultCount);
            Assert.Empty(hostService.FilterEnabledPackages([package]));
            Assert.Equal(2, rpcHandler.CloseCount);
            Assert.Equal(
                "Agent App UI unavailable",
                Assert.Single(notificationCenter.ListNotifications()).Title);
            releaseRecoveryCompletion.SetResult();
            await recoveryCoordinator.WaitForRecoveryAsync("agent", source.ContentHash)
                .WaitAsync(TimeSpan.FromSeconds(5));
            await hostService.WaitForRetirementsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseRecovery.TrySetResult();
            releaseRecoveryCandidate.TrySetResult();
            releaseRecoveryCompletion.TrySetResult();
            recoveryCoordinator.Dispose();
            await tasks.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public Task AttributedPackageFault_WhenBoundaryDetachmentFails_DoesNotStartOverlappingRecovery()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(
            Path.GetTempPath(),
            "sunder-app-tests",
            Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var source = RuntimeContractTestData.Snapshot(
            "agent",
            PackageSourceKind.Dev,
            packageSourceFolder);
        var notificationCenter = new NotificationCenterService(
            Path.Combine(rootPath, "notifications.json"));
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(),
            [],
            [],
            [],
            sessionFolder,
            notificationCenter: notificationCenter,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync);
        using var tasks = new OwnedTaskObserver(nameof(PackageViewHostServiceTests));
        var recoveryCount = 0;
        AppPackageUiRecoveryRequest? recoveryRequest = null;
        hostService.PackageUiRecoveryRequested += request => recoveryRequest ??= request;
        using var recoveryCoordinator = new AppPackageUiRecoveryCoordinator(
            hostService,
            (_, _, _) =>
            {
                Interlocked.Increment(ref recoveryCount);
                return Task.FromResult(AppPackageUiRecoveryPresentationOutcome.Applied);
            },
            tasks);

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [source]);
            var view = Assert.IsAssignableFrom<Control>(
                hostService.GetOrCreateView("agent.chat"));
            var boundary = Assert.IsType<HostedPackageViewBoundary>(
                hostService.CreateHostedViewBoundary(
                    "agent",
                    "agent.chat",
                    view));
            boundary.Measure(new Size(100, 100));
            ((INotifyCollectionChanged)boundary.Children).CollectionChanged +=
                static (_, _) => throw new InvalidOperationException(
                    "boundary detach failed");
            var fault = await Assert.ThrowsAsync<FormatException>(() =>
                InvokePendingCandidateManagedFaultAsync(view));

            Assert.True(hostService.TryHandleUnhandledException(fault));
            Assert.NotNull(recoveryRequest);
            Assert.Equal(
                AppPackageUiCleanupOutcome.Unproven,
                await recoveryRequest.CleanupCompletion.WaitAsync(
                    TimeSpan.FromSeconds(2)));
            Assert.Equal(1, hostService.PackageQuarantineCount);
            await recoveryCoordinator.WaitForRecoveryAsync(
                    "agent",
                    source.ContentHash)
                .WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(0, Volatile.Read(ref recoveryCount));
            Assert.True(hostService.IsPackageAppUiQuarantined("agent"));
            Assert.Equal(
                "Agent App UI unavailable",
                Assert.Single(notificationCenter.ListNotifications()).Title);
        }
        finally
        {
            recoveryCoordinator.Dispose();
            await tasks.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public Task AutomaticPackageRecovery_SnapshotLifecyclePreservesKnownViewQuarantineWhileRestoringSiblings()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(
            Path.GetTempPath(),
            "sunder-app-tests",
            Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        File.WriteAllText(
            Path.Combine(
                packageSourceFolder,
                ShellLifecycleTestPackageModule.ThrowNavigationMarkerFileName),
            string.Empty);
        var package = CreateActiveAgentPackage();
        var source = RuntimeContractTestData.Snapshot(
            "agent",
            PackageSourceKind.Dev,
            packageSourceFolder);
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(),
            [],
            [],
            [],
            sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync);

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [source]);
            await hostService.NotifyViewNavigatedAsync("agent.chat", parameters: null);
            Assert.Null(hostService.GetOrCreateView("agent.chat"));
            Assert.NotNull(hostService.GetOrCreateView("agent.workspaces"));

            await hostService.DisablePackageAsync(
                "agent",
                "Package faulted.",
                PackageFailureOrigin.AppUnhandledUi);
            await new AppPackageLifecycleCoordinator(hostService).ApplyPackageSnapshotAsync(
                CreateRuntimeSnapshot(package, source, generation: 2),
                [source],
                AppPackageQuarantineRetryIntent.ForAutomaticPackageRecovery("agent"));

            Assert.False(hostService.IsPackageAppUiQuarantined("agent"));
            Assert.Null(hostService.GetOrCreateView("agent.chat"));
            Assert.NotNull(hostService.GetOrCreateView("agent.workspaces"));
            Assert.Single(hostService.FilterEnabledPackages([package]));
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public Task AutomaticPackageRecovery_RetainsOpenSettingsModelAndReplacesHostedSettingsView()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(
            Path.GetTempPath(),
            "sunder-app-tests",
            Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        File.WriteAllText(
            Path.Combine(
                packageSourceFolder,
                ShellLifecycleTestPackageModule.RegisterSettingsViewMarkerFileName),
            string.Empty);
        var package = CreateActiveAgentPackage();
        var source = RuntimeContractTestData.Snapshot(
            "agent",
            PackageSourceKind.Dev,
            packageSourceFolder);
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(),
            [],
            [],
            [],
            sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync);
        using var runtimeClient = new EmptyPackageSettingsClient();
        using var settings = new SettingsWindowViewModel(
            runtimeClient,
            hostService,
            new CliInstallationService());

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [source]);
            await settings.RefreshPackageSectionsAsync();
            Assert.True(await settings.SelectPackageSettingsAsync("agent"));
            var originalBoundary = Assert.IsType<HostedPackageViewBoundary>(
                settings.HostedSettingsView);
            var originalView = originalBoundary.HostedView;
            Assert.NotNull(originalView);

            await hostService.DisablePackageAsync(
                "agent",
                "Package faulted.",
                PackageFailureOrigin.AppUnhandledUi);
            settings.DetachHostedPackageSettingsView();
            await hostService.ApplyPackageDeltaAsync(
                [package],
                [source],
                AppPackageQuarantineRetryIntent.ForAutomaticPackageRecovery("agent"));
            await settings.RefreshPackageSectionsAsync();

            Assert.True(settings.IsPackageSelection);
            var replacementBoundary = Assert.IsType<HostedPackageViewBoundary>(
                settings.HostedSettingsView);
            Assert.NotSame(originalBoundary, replacementBoundary);
            Assert.NotSame(originalView, replacementBoundary.HostedView);
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public Task ApplyPackageGenerationAsync_PreservesVisibleFaultForSamePackageContent()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        File.WriteAllText(
            Path.Combine(packageSourceFolder, ShellLifecycleTestPackageModule.ThrowNavigationMarkerFileName),
            string.Empty);
        var package = CreateActiveAgentPackage();
        var source = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(), [], [], [], sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync);
        var candidateReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCandidate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var packageFaulted = new TaskCompletionSource<PackageViewHostFaultEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var stagedCandidateViews = 0;
        hostService.PackageFaulted += (_, fault) => packageFaulted.TrySetResult(fault);

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [source]);
            var apply = hostService.ApplyPackageGenerationAsync(
                CreateRuntimeSnapshot(package, source, generation: 2),
                [source],
                retryDisabledPackageIds: null,
                async (candidate, _, cancellationToken) =>
                {
                    candidateReady.TrySetResult();
                    await releaseCandidate.Task.WaitAsync(cancellationToken);
                    await candidate.StabilizeViewAsync(
                        "agent.chat",
                        stageView: _ => Interlocked.Increment(ref stagedCandidateViews),
                        cancellationToken: cancellationToken);
                    return null;
                },
                CancellationToken.None);
            await candidateReady.Task.WaitAsync(TimeSpan.FromSeconds(2));

            await hostService.NotifyViewNavigatedAsync("agent.chat", parameters: null);
            releaseCandidate.TrySetResult();
            await apply.WaitAsync(TimeSpan.FromSeconds(2));
            var fault = await packageFaulted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal("agent", fault.PackageId);
            Assert.Equal(PackageFailureOrigin.AppHostedView, fault.Origin);
            Assert.Single(hostService.FilterEnabledPackages([package]));
            Assert.Null(hostService.GetOrCreateView("agent.chat"));
            Assert.Equal(0, stagedCandidateViews);
        }
        finally
        {
            releaseCandidate.TrySetResult();
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public Task ApplyPackageGenerationAsync_WhenExplicitRetryIsRejected_PreservesViewQuarantineMemory()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        File.WriteAllText(
            Path.Combine(packageSourceFolder, ShellLifecycleTestPackageModule.ThrowNavigationMarkerFileName),
            string.Empty);
        var package = CreateActiveAgentPackage();
        var source = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(), [], [], [], sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync);

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [source]);
            await hostService.NotifyViewNavigatedAsync("agent.chat", parameters: null);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                hostService.ApplyPackageGenerationAsync(
                    CreateRuntimeSnapshot(package, source, generation: 2),
                    [source],
                    retryDisabledPackageIds: ["agent"],
                    (_, _, _) => throw new InvalidOperationException("presentation rejected"),
                    CancellationToken.None));

            var stagedCandidateViews = 0;
            await hostService.ApplyPackageGenerationAsync(
                CreateRuntimeSnapshot(package, source, generation: 3),
                [source],
                retryDisabledPackageIds: null,
                async (candidate, _, cancellationToken) =>
                {
                    await candidate.StabilizeViewAsync(
                        "agent.chat",
                        stageView: _ => Interlocked.Increment(ref stagedCandidateViews),
                        cancellationToken: cancellationToken);
                    return null;
                },
                CancellationToken.None);

            Assert.Equal(0, stagedCandidateViews);
            Assert.Null(hostService.GetOrCreateView("agent.chat"));
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public async Task ApplyPackageGenerationAsync_WhenCurrentPackageFaultsDuringPreparation_QuarantinesCandidate()
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var source = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(), [], [], [], sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync,
            uiDispatcher: TestUiDispatcher);
        var candidateReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCandidate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [source]);
            hostService.RegisterPackageAssemblyForFaultAttribution(
                "agent",
                typeof(PackageStackFrame).Assembly);
            var apply = hostService.ApplyPackageGenerationAsync(
                CreateRuntimeSnapshot(package, source, generation: 2),
                [source],
                retryDisabledPackageIds: null,
                async (_, _, cancellationToken) =>
                {
                    candidateReady.TrySetResult();
                    await releaseCandidate.Task.WaitAsync(cancellationToken);
                    return null;
                },
                CancellationToken.None);
            await candidateReady.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var attributed = Assert.Throws<FormatException>(
                PackageStackFrame.ThrowFrameworkException);
            Assert.True(hostService.TryHandleUnhandledException(attributed));
            releaseCandidate.TrySetResult();
            var enabledPackages = await apply.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Empty(enabledPackages);
            Assert.Equal(1, hostService.PackageQuarantineCount);
            Assert.True(hostService.IsPackageAppUiQuarantined("agent"));
            Assert.Null(hostService.GetOrCreateView("agent.chat"));
        }
        finally
        {
            releaseCandidate.TrySetResult();
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    }

    [Fact]
    public async Task ApplyPackageGenerationAsync_WhenCurrentPackageFaultsAtCommitFence_DoesNotPublishEnabledCandidate()
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var sideEffectPath = Path.Combine(rootPath, "candidate-side-effect");
        File.WriteAllText(
            Path.Combine(packageSourceFolder, ShellLifecycleTestPackageModule.StageSideEffectsPathFileName),
            sideEffectPath);
        var package = CreateActiveAgentPackage();
        var source = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
        var dispatcher = new GateNextUiDispatcher();
        var notificationCenter = new NotificationCenterService(
            Path.Combine(rootPath, "notifications.json"));
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(dispatcher), [], [], [], sessionFolder,
            notificationCenter: notificationCenter,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync,
            uiDispatcher: dispatcher);

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [source]);
            await WaitForFileAsync(sideEffectPath);
            File.Delete(sideEffectPath);
            notificationCenter.ClearAll();
            hostService.RegisterPackageAssemblyForFaultAttribution(
                "agent",
                typeof(PackageStackFrame).Assembly);
            dispatcher.BlockNextInvocation();
            var apply = hostService.ApplyPackageGenerationAsync(
                [package],
                [source],
                retryDisabledPackageIds: null,
                commitPresentation: null,
                CancellationToken.None);
            await dispatcher.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var attributed = Assert.Throws<FormatException>(
                PackageStackFrame.ThrowFrameworkException);
            Assert.True(hostService.TryHandleUnhandledException(attributed));
            dispatcher.Release();
            var enabledPackages = await apply.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Empty(enabledPackages);
            Assert.Equal(1, hostService.PackageQuarantineCount);
            Assert.True(hostService.IsPackageAppUiQuarantined("agent"));
            Assert.Null(hostService.GetOrCreateView("agent.chat"));
            Assert.False(File.Exists(sideEffectPath));
            Assert.DoesNotContain(
                notificationCenter.ListNotifications(),
                notification => string.Equals(
                    notification.SourcePackageId,
                    "agent",
                    StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            dispatcher.Release();
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    }

    [Fact]
    public Task ApplyPackageDeltaAsync_WhenQuarantinedPackageContentChanges_LoadsReplacement()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var source = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(), [], [], [], sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync);

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [source]);
            await hostService.DisablePackageAsync(
                "agent",
                "Hosted view failed.",
                PackageFailureOrigin.AppHostedView);
            Assert.Equal(1, hostService.PackageQuarantineCount);
            File.WriteAllText(Path.Combine(packageSourceFolder, "replacement-content"), string.Empty);
            var replacementSource = RuntimeContractTestData.Snapshot(
                "agent",
                PackageSourceKind.Dev,
                packageSourceFolder);

            await hostService.ApplyPackageDeltaAsync([package], [replacementSource]);

            Assert.Equal(0, hostService.PackageQuarantineCount);
            Assert.False(hostService.IsPackageAppUiQuarantined("agent"));
            Assert.NotNull(hostService.GetOrCreateView("agent.chat"));
            Assert.Single(hostService.FilterEnabledPackages([package]));
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task RetiredViewFault_TransfersOnlyToSameContent(bool sameContent)
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        File.WriteAllText(
            Path.Combine(packageSourceFolder, ShellLifecycleTestPackageModule.ThrowNavigationMarkerFileName),
            string.Empty);
        var package = CreateActiveAgentPackage();
        var source = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
        var oldRetirementStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOldRetirement = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var retirementCount = 0;

        async ValueTask RetireAsync(AppPackageGeneration generation)
        {
            if (Interlocked.Increment(ref retirementCount) == 2)
            {
                oldRetirementStarted.TrySetResult();
                await releaseOldRetirement.Task;
            }
            await generation.DisposeAsync();
        }

        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(), [], [], [], sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync,
            retireGenerationAsync: RetireAsync);

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [source]);
            await hostService.WaitForRetirementsAsync().WaitAsync(TimeSpan.FromSeconds(2));
            var retiredView = Assert.IsAssignableFrom<Control>(
                hostService.GetOrCreateView("agent.chat"));
            var retiredBoundary = Assert.IsType<HostedPackageViewBoundary>(
                hostService.CreateHostedViewBoundary("agent", "agent.chat", retiredView));
            var replacementSource = source;
            if (!sameContent)
            {
                File.Delete(Path.Combine(
                    packageSourceFolder,
                    ShellLifecycleTestPackageModule.ThrowNavigationMarkerFileName));
                File.WriteAllText(Path.Combine(packageSourceFolder, "replacement-content"), string.Empty);
                replacementSource = RuntimeContractTestData.Snapshot(
                    "agent",
                    PackageSourceKind.Dev,
                    packageSourceFolder);
            }

            await hostService.ApplyPackageDeltaAsync([package], [replacementSource]);
            await oldRetirementStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var lateNavigation = retiredBoundary.OnNavigatedToAsync(
                new PackageViewNavigationContext(
                    "agent.chat",
                    new Dictionary<string, string?>())).AsTask();
            if (sameContent)
            {
                await lateNavigation;
            }
            else
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => lateNavigation);
            }

            Assert.False(hostService.IsPackageAppUiQuarantined("agent"));
            Assert.Single(hostService.FilterEnabledPackages([package]));
            if (sameContent)
            {
                Assert.Null(hostService.GetOrCreateView("agent.chat"));
            }
            else
            {
                Assert.NotNull(hostService.GetOrCreateView("agent.chat"));
            }
            retiredBoundary.Dispose();
        }
        finally
        {
            releaseOldRetirement.TrySetResult();
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task RetiredPackageException_TransfersOnlyToSameContent(bool sameContent)
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        File.WriteAllText(
            Path.Combine(packageSourceFolder, ShellLifecycleTestPackageModule.ThrowNavigationMarkerFileName),
            string.Empty);
        var package = CreateActiveAgentPackage();
        var source = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
        var oldRetirementStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOldRetirement = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var retirementCount = 0;

        async ValueTask RetireAsync(AppPackageGeneration generation)
        {
            if (Interlocked.Increment(ref retirementCount) == 2)
            {
                oldRetirementStarted.TrySetResult();
                await releaseOldRetirement.Task;
            }
            await generation.DisposeAsync();
        }

        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(), [], [], [], sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync,
            retireGenerationAsync: RetireAsync);

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [source]);
            await hostService.WaitForRetirementsAsync().WaitAsync(TimeSpan.FromSeconds(2));
            var retiredView = hostService.GetOrCreateView("agent.chat");
            Assert.NotNull(retiredView);
            var replacementSource = source;
            if (!sameContent)
            {
                File.Delete(Path.Combine(
                    packageSourceFolder,
                    ShellLifecycleTestPackageModule.ThrowNavigationMarkerFileName));
                File.WriteAllText(Path.Combine(packageSourceFolder, "replacement-content"), string.Empty);
                replacementSource = RuntimeContractTestData.Snapshot(
                    "agent",
                    PackageSourceKind.Dev,
                    packageSourceFolder);
            }

            await hostService.ApplyPackageDeltaAsync([package], [replacementSource]);
            await oldRetirementStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                AppPackageViewNavigator.NotifyViewNavigatedAsync(retiredView, "agent.chat", null, default).AsTask());

            Assert.Equal(
                sameContent,
                hostService.TryHandleUnhandledException(exception));
            Assert.Equal(
                sameContent,
                hostService.IsPackageAppUiQuarantined("agent"));
            Assert.Equal(
                sameContent ? 0 : 1,
                hostService.FilterEnabledPackages([package]).Count);
        }
        finally
        {
            releaseOldRetirement.TrySetResult();
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public Task ApplyPackageGenerationAsync_WhenCandidateActivationFails_PreservesCurrentGeneration()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var source = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(),
            [],
            [],
            [],
            sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync);

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [source]);
            var liveView = hostService.GetOrCreateView("agent.chat");
            Assert.NotNull(liveView);

            File.WriteAllText(Path.Combine(packageSourceFolder, ShellLifecycleTestPackageModule.ThrowAfterViewMarkerFileName), string.Empty);
            var failingSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                hostService.ApplyPackageDeltaAsync([package], [failingSource], ["agent"]));

            Assert.Contains("candidate failed", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Same(liveView, hostService.GetOrCreateView("agent.chat"));
            Assert.False(GetIsDisposed(liveView));
            Assert.NotEmpty(hostService.FilterEnabledPackages([package]));
            Assert.Equal(1, hostService.LoadedPackageCount);
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public async Task ApplyPackageGenerationAsync_WhenRejected_DiscardsBufferedPackageSideEffects()
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        var notificationCenter = new NotificationCenterService(Path.Combine(rootPath, "notifications.json"));
        var backgroundTasks = new BackgroundTaskQueueService(maxParallelism: 1);
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(), [], [], [], sessionFolder,
            notificationCenter: notificationCenter,
            backgroundTaskQueue: backgroundTasks,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync,
            uiDispatcher: TestUiDispatcher);
        var sideEffectPath = Path.Combine(rootPath, "candidate-side-effect");

        try
        {
            var firstSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
            await hostService.ApplyPackageDeltaAsync([package], [firstSource]);
            File.WriteAllText(
                Path.Combine(packageSourceFolder, ShellLifecycleTestPackageModule.StageSideEffectsPathFileName),
                sideEffectPath);
            File.WriteAllText(
                Path.Combine(packageSourceFolder, ShellLifecycleTestPackageModule.ThrowAfterViewMarkerFileName),
                string.Empty);
            var rejectedSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                hostService.ApplyPackageDeltaAsync([package], [rejectedSource], ["agent"]));

            await Eventually.ObserveAsync(
                _ => ValueTask.FromResult(new
                {
                    Notifications = notificationCenter.ListNotifications().Count,
                    Processes = backgroundTasks.ListTasks().Count,
                    SideEffectExists = File.Exists(sideEffectPath),
                }),
                state => state.Notifications == 1 && state.Processes == 0 && !state.SideEffectExists,
                TimeSpan.FromSeconds(2),
                describe: (state, error) => $"state={state}; error={error?.Message}");
            var hostNotification = Assert.Single(notificationCenter.ListNotifications());
            Assert.Equal("Agent App UI update failed", hostNotification.Title);
            Assert.Empty(backgroundTasks.ListTasks());
            Assert.False(File.Exists(sideEffectPath));
        }
        finally
        {
            await hostService.DisposeAsync();
            await backgroundTasks.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    }

    [Fact]
    public async Task ApplyPackageGenerationAsync_WhenActivatedPackageIsQuarantined_RebuildPublishesOnlyHealthyPackageEffects()
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        var notificationCenter = new NotificationCenterService(Path.Combine(rootPath, "notifications.json"));
        var backgroundTasks = new BackgroundTaskQueueService(maxParallelism: 1);
        Directory.CreateDirectory(sessionFolder);
        var agentSourceFolder = CreateAppPackageSource(Path.Combine(rootPath, "agent"), "agent");
        var toolsSourceFolder = CreateAppPackageSource(Path.Combine(rootPath, "tools"), "tools");
        File.WriteAllText(
            Path.Combine(toolsSourceFolder, ShellLifecycleTestPackageModule.SkipViewMarkerFileName),
            string.Empty);
        var agentEffectPath = Path.Combine(rootPath, "agent-effect");
        var toolsEffectPath = Path.Combine(rootPath, "tools-effect");
        File.WriteAllText(
            Path.Combine(agentSourceFolder, ShellLifecycleTestPackageModule.StageSideEffectsPathFileName),
            agentEffectPath);
        File.WriteAllText(
            Path.Combine(toolsSourceFolder, ShellLifecycleTestPackageModule.StageSideEffectsPathFileName),
            toolsEffectPath);
        var agent = CreateActiveAgentPackage();
        var tools = CreateActivePackage("tools");
        var activePackages = new[] { agent, tools };
        var sources = new[]
        {
            RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, agentSourceFolder),
            RuntimeContractTestData.Snapshot("tools", PackageSourceKind.Dev, toolsSourceFolder),
        };
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(), [], [], [], sessionFolder,
            notificationCenter: notificationCenter,
            backgroundTaskQueue: backgroundTasks,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync,
            uiDispatcher: TestUiDispatcher);
        var preparation = new ObservableGate();
        var preparationCount = 0;

        try
        {
            await hostService.ApplyPackageDeltaAsync(activePackages, sources);
            await WaitForFileAsync(agentEffectPath);
            await WaitForFileAsync(toolsEffectPath);
            var initialProcessIds = backgroundTasks.ListTasks()
                .Select(static process => process.TaskId)
                .ToHashSet();
            notificationCenter.ClearAll();
            File.Delete(agentEffectPath);
            File.Delete(toolsEffectPath);
            hostService.RegisterPackageAssemblyForFaultAttribution(
                "agent",
                typeof(PackageStackFrame).Assembly);
            var snapshot = new RuntimePackageSnapshot(
                Guid.Parse("33333333-3333-3333-3333-333333333333"),
                2,
                2,
                RuntimeBootstrapState.Ready,
                activePackages,
                [],
                [],
                []);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var apply = hostService.ApplyPackageGenerationAsync(
                snapshot,
                sources,
                retryDisabledPackageIds: null,
                async (_, _, cancellationToken) =>
                {
                    if (Interlocked.Increment(ref preparationCount) == 1)
                    {
                        await preparation.EnterAndWaitAsync(cancellationToken);
                    }
                    return null;
                },
                deadline.Token);
            var first = await Task.WhenAny(preparation.Entered, apply).WaitAsync(deadline.Token);
            await first;
            Assert.Same(preparation.Entered, first);

            var attributed = Assert.Throws<FormatException>(
                PackageStackFrame.ThrowFrameworkException);
            Assert.True(hostService.TryHandleUnhandledException(attributed));
            preparation.Release();
            var enabledPackages = await apply.WaitAsync(deadline.Token);
            await WaitForFileAsync(toolsEffectPath);

            Assert.Equal(2, preparationCount);
            Assert.Equal("tools", Assert.Single(enabledPackages).PackageId);
            Assert.False(File.Exists(agentEffectPath));
            Assert.True(File.Exists(toolsEffectPath));
            var newProcesses = backgroundTasks.ListTasks()
                .Where(process => !initialProcessIds.Contains(process.TaskId))
                .ToArray();
            var healthyProcess = Assert.Single(newProcesses);
            Assert.True(PackageScopedBackgroundTaskMetadata.TryCreate(
                healthyProcess.Metadata,
                out var processMetadata));
            Assert.Equal("tools", processMetadata.PackageId);
            var notifications = notificationCenter.ListNotifications();
            Assert.DoesNotContain(notifications, notification =>
                string.Equals(notification.SourcePackageId, "agent", StringComparison.OrdinalIgnoreCase));
            Assert.Single(notifications, notification =>
                string.Equals(notification.SourcePackageId, "tools", StringComparison.OrdinalIgnoreCase)
                && string.Equals(notification.Title, "Candidate", StringComparison.Ordinal));
        }
        finally
        {
            preparation.Release();
            await hostService.DisposeAsync();
            await backgroundTasks.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    }

    [Fact]
    public Task ApplyPackageGenerationAsync_WhenPackageRegistersReservedCapability_RejectsCandidateClearly()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(), [], [], [], sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync);

        try
        {
            var firstSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
            await hostService.ApplyPackageDeltaAsync([package], [firstSource]);
            File.WriteAllText(
                Path.Combine(packageSourceFolder, ShellLifecycleTestPackageModule.RegisterReservedHostCapabilityMarkerFileName),
                string.Empty);
            var rejectedSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                hostService.ApplyPackageDeltaAsync([package], [rejectedSource], ["agent"]));

            Assert.Contains("App-owned capability", error.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Contains(typeof(IPackageContext).FullName!, error.ToString(), StringComparison.Ordinal);
            Assert.NotNull(hostService.GetOrCreateView("agent.chat"));
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public Task ApplyPackageGenerationAsync_WhenCandidateIsCancelled_PreservesCurrentGeneration()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var blockedHash = string.Empty;
        var downloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(), [], [], [], sessionFolder,
            downloadPackageUiSnapshotAsync: async (snapshot, destination, cancellationToken) =>
            {
                if (string.Equals(snapshot.ContentHash, blockedHash, StringComparison.OrdinalIgnoreCase))
                {
                    downloadStarted.SetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }

                await RuntimeContractTestData.DownloadSnapshotAsync(snapshot, destination, cancellationToken);
            });

        try
        {
            var firstSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
            await hostService.ApplyPackageDeltaAsync([package], [firstSource]);
            var liveView = hostService.GetOrCreateView("agent.chat");
            Assert.NotNull(liveView);
            File.WriteAllText(Path.Combine(packageSourceFolder, "cancelled-content"), string.Empty);
            var cancelledSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
            blockedHash = cancelledSource.ContentHash;
            using var cancellation = new CancellationTokenSource();

            var apply = hostService.ApplyPackageDeltaAsync([package], [cancelledSource], ["agent"], cancellation.Token);
            await downloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => apply);
            Assert.Same(liveView, hostService.GetOrCreateView("agent.chat"));
            Assert.False(GetIsDisposed(liveView));
            Assert.Equal(1, hostService.LoadedPackageCount);
            Assert.Equal(1, hostService.CachedSnapshotCount);
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public async Task ApplyPackageSnapshotAsync_PublishesReloadIconBeforePresentationAndReleasesRetiredImage()
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var images = new Queue<TrackedImage>([new TrackedImage(), new TrackedImage()]);
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(), [], [], [], sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync,
            loadPackageIconImageAsync: (_, _) =>
                Task.FromResult(PackageIconImageLoadResult.Success(images.Dequeue())),
            uiDispatcher: TestUiDispatcher);
        var coordinator = new AppPackageLifecycleCoordinator(hostService);

        try
        {
            var firstSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
            await hostService.ApplyPackageDeltaAsync([package], [firstSource]);
            var firstSnapshot = CreateRuntimeSnapshot(package, firstSource, generation: 1);
            var firstActivePackages = hostService.FilterEnabledPackages([package]);
            await hostService.PrewarmPackageIconsAsync(firstSnapshot, firstActivePackages, CancellationToken.None);
            var icon = Assert.Single(firstActivePackages).Views.Single(view => view.ViewId == "agent.chat").Icon;
            var firstImage = Assert.IsType<TrackedImage>(hostService.PackageIconCache.GetImage("agent", icon));
            File.WriteAllText(Path.Combine(packageSourceFolder, "replacement-content"), string.Empty);
            var replacementSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
            var replacementSnapshot = CreateRuntimeSnapshot(package, replacementSource, generation: 2);
            TrackedImage? replacementImage = null;

            await coordinator.ApplyPackageSnapshotAsync(
                replacementSnapshot,
                [replacementSource],
                ["agent"],
                activePackages =>
                {
                    var replacementIcon = Assert.Single(activePackages).Views.Single(view => view.ViewId == "agent.chat").Icon;
                    replacementImage = Assert.IsType<TrackedImage>(
                        hostService.PackageIconCache.GetImage("agent", replacementIcon));
                    Assert.NotSame(firstImage, replacementImage);
                    Assert.False(firstImage.IsDisposed);
                });
            await hostService.WaitForRetirementsAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.NotNull(replacementImage);
            Assert.True(firstImage.IsDisposed);
            Assert.False(replacementImage.IsDisposed);
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    }

    [Fact]
    public async Task ApplyPackageSnapshotAsync_WhenCandidateFails_PreservesPublishedIconGeneration()
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var loadCount = 0;
        var firstImage = new TrackedImage();
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(), [], [], [], sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync,
            loadPackageIconImageAsync: (_, _) =>
            {
                Interlocked.Increment(ref loadCount);
                return Task.FromResult(PackageIconImageLoadResult.Success(firstImage));
            },
            uiDispatcher: TestUiDispatcher);
        var coordinator = new AppPackageLifecycleCoordinator(hostService);

        try
        {
            var firstSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
            await hostService.ApplyPackageDeltaAsync([package], [firstSource]);
            var firstSnapshot = CreateRuntimeSnapshot(package, firstSource, generation: 1);
            var firstActivePackages = hostService.FilterEnabledPackages([package]);
            await hostService.PrewarmPackageIconsAsync(firstSnapshot, firstActivePackages, CancellationToken.None);
            var icon = Assert.Single(firstActivePackages).Views.Single(view => view.ViewId == "agent.chat").Icon;

            File.WriteAllText(Path.Combine(packageSourceFolder, ShellLifecycleTestPackageModule.ThrowAfterViewMarkerFileName), string.Empty);
            var failingSource = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
            var failingSnapshot = CreateRuntimeSnapshot(package, failingSource, generation: 2);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.ApplyPackageSnapshotAsync(failingSnapshot, [failingSource], ["agent"]));

            Assert.Same(firstImage, hostService.PackageIconCache.GetImage("agent", icon));
            Assert.False(firstImage.IsDisposed);
            Assert.Equal(1, loadCount);
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    }

    [Fact]
    public async Task DisposeAsync_UnloadsCurrentGenerationLoadContext()
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "sunder-app-tests", Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var package = CreateActiveAgentPackage();
        var source = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev, packageSourceFolder);
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(), [], [], [], sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync,
            uiDispatcher: TestUiDispatcher);

        await hostService.ApplyPackageDeltaAsync([package], [source]);
        var loadContext = Assert.Single(hostService.SnapshotLoadContextWeakReferences());

        await hostService.DisposeAsync();
        await WaitForCollectionAsync(loadContext);

        Assert.False(loadContext.IsAlive);
        TryDeleteDirectoryBestEffort(rootPath);
    }

    [Fact]
    public Task GenerationRetirement_WhenPackageServiceDisposalIsUnproven_QuarantinesGeneration()
        => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var rootPath = Path.Combine(
            Path.GetTempPath(),
            "sunder-app-tests",
            Guid.NewGuid().ToString("N"));
        var sessionFolder = Path.Combine(rootPath, "session");
        Directory.CreateDirectory(sessionFolder);
        var packageSourceFolder = CreateAppPackageSource(rootPath, "agent");
        var disposalMarker = Path.Combine(
            packageSourceFolder,
            ShellLifecycleTestPackageModule.ThrowServiceDisposalMarkerFileName);
        File.WriteAllText(disposalMarker, string.Empty);
        var package = CreateActiveAgentPackage();
        var source = RuntimeContractTestData.Snapshot(
            "agent",
            PackageSourceKind.Dev,
            packageSourceFolder);
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(),
            [],
            [],
            [],
            sessionFolder,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync);

        try
        {
            await hostService.ApplyPackageDeltaAsync([package], [source]);
            File.Delete(disposalMarker);
            var replacementSource = RuntimeContractTestData.Snapshot(
                "agent",
                PackageSourceKind.Dev,
                packageSourceFolder);

            await hostService.ApplyPackageDeltaAsync(
                [package],
                [replacementSource]);
            await hostService.WaitForRetirementsAsync()
                .WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, hostService.QuarantinedRetirementCount);
            Assert.Equal(1, hostService.RetirementFailureCount);
            Assert.Equal(1, hostService.LoadedPackageCount);
            Assert.NotNull(hostService.GetOrCreateView("agent.chat"));
        }
        finally
        {
            await hostService.DisposeAsync();
            TryDeleteDirectoryBestEffort(rootPath);
        }
    });

    [Fact]
    public async Task DisposeAsync_WhenRemainingResourceDisposalIsUnproven_QuarantinesGeneration()
    {
        var resource = new ThrowingOwnedResource();
        var hostService = TestAppPackageHost.Create(
            new AppPackageViewRegistry(),
            [],
            [resource],
            [],
            sessionFolder: null,
            uiDispatcher: TestUiDispatcher);

        await hostService.DisposeAsync();

        Assert.Equal(1, resource.DisposeCount);
        Assert.Equal(1, hostService.QuarantinedRetirementCount);
        Assert.Equal(1, hostService.RetirementFailureCount);
    }

    private static async Task<AppPreparedPackageSource?> PrepareSnapshotAsync(
        AppPackageSourcePreparer preparer,
        string packageId,
        string sourceFolder)
    {
        await using var archiveStream = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(archiveStream, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in Directory.EnumerateFiles(sourceFolder, "*", SearchOption.AllDirectories))
            {
                var entry = archive.CreateEntry(Path.GetRelativePath(sourceFolder, file).Replace('\\', '/'));
                await using var input = File.OpenRead(file);
                await using var output = entry.Open();
                await input.CopyToAsync(output);
            }
        }

        var bytes = archiveStream.ToArray();
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        var snapshot = new PackageUiSnapshotDescriptor(packageId, PackageSourceKind.Dev, 1, RuntimeContractTestData.AppTarget(), hash, "snapshot", "packages/ui-snapshots/snapshot");
        return await preparer.PrepareAsync(
            snapshot,
            async (_, destination, cancellationToken) => await destination.WriteAsync(bytes, cancellationToken),
            CancellationToken.None);
    }

    private static bool GetIsDisposed(object view)
        => Assert.IsType<bool>(view.GetType().GetProperty(nameof(ShellLifecycleThreadAffinedPackageView.IsDisposed))?.GetValue(view));

    private static async Task WaitForFileAsync(string path)
    {
        for (var attempt = 0; attempt < 200 && !File.Exists(path); attempt++)
        {
            await Task.Delay(10);
        }

        Assert.True(File.Exists(path), $"Timed out waiting for '{path}'.");
    }

    private static async Task WaitForCollectionAsync(WeakReference reference)
    {
        for (var attempt = 0; attempt < 20 && reference.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(25);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private static void TryDeleteDirectoryBestEffort(string path)
    {
        try
        {
            TryDeleteDirectory(path);
        }
        catch
        {
            // Loaded package shadows can remain locked until process exit.
        }
    }

    private static ActivePackageDescriptor CreateActiveAgentPackage()
        => new(
            "agent",
            "Agent",
            "1.0.0",
            PackageHostRoles.App | PackageHostRoles.Runtime,
            null,
            true,
            PackageReadinessState.Ready,
            [new PackageViewDescriptor("agent.chat", "agent", "Chat", null, "middle")]);

    private static ActivePackageDescriptor CreateActivePackage(string packageId)
        => new(
            packageId,
            packageId,
            "1.0.0",
            PackageHostRoles.App | PackageHostRoles.Runtime,
            null,
            true,
            PackageReadinessState.Ready,
            [new PackageViewDescriptor($"{packageId}.view", packageId, packageId, null, "middle")]);

    private static RuntimePackageSnapshot CreateRuntimeSnapshot(
        ActivePackageDescriptor package,
        PackageUiSnapshotDescriptor source,
        long generation)
        => new(
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            generation,
            generation,
            RuntimeBootstrapState.Ready,
            [package],
            [],
            [],
            []);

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
            File.Copy(depsPath, Path.Combine(libraryFolder, Path.GetFileName(depsPath)), overwrite: true);
        }

        return packageSourceFolder;
    }

    private static Task InvokePendingCandidateManagedFaultAsync(Control candidateView)
    {
        var moduleType = candidateView.GetType().Assembly.GetType(
            typeof(ShellLifecycleTestPackageModule).FullName!,
            throwOnError: true)!;
        var method = moduleType.GetMethod(
            nameof(ShellLifecycleTestPackageModule.ThrowManagedFaultAsync),
            BindingFlags.Public | BindingFlags.Static)!;
        return Assert.IsAssignableFrom<Task>(method.Invoke(null, parameters: null));
    }

    private static class PackageStackFrame
    {
        public static void ThrowFrameworkException()
            => int.Parse("not an integer");
    }

    private sealed class EmptyPackageSettingsClient : IRuntimePackageSettingsClient
    {
        public Task<IReadOnlyList<PackageSettingsSchemaDescriptor>> GetPackageSettingsSchemasAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PackageSettingsSchemaDescriptor>>([]);

        public Task<PackageSettingsValuesResponse?> GetPackageSettingsValuesAsync(
            string packageId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<PackageSettingsValuesResponse?>(null);

        public Task SavePackageSettingsValuesAsync(
            string packageId,
            IReadOnlyDictionary<string, string?> values,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public void Dispose()
        {
        }
    }

    private sealed class TargetLifetimeRpcHandler : HttpMessageHandler
    {
        private int _openCount;
        private int _closeCount;

        public int OpenCount => Volatile.Read(ref _openCount);

        public int CloseCount => Volatile.Read(ref _closeCount);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.RequestUri?.AbsolutePath == "/api/handshake")
            {
                return JsonResponse(
                    "{\"protocolIdentity\":\"dev.sunder.runtime\",\"protocolRevision\":1,\"minimumSupportedRevision\":1,\"maximumSupportedRevision\":1,\"runtimeInstanceId\":\"11111111-1111-1111-1111-111111111111\",\"supportedFeatures\":[\"api.v1\",\"official-runtime-downloads.v1\",\"app-web-rpc.v1\",\"schema-first-rpc.v1\"],\"product\":{\"productName\":\"Sunder.Runtime.Host\",\"productVersion\":\"Development\",\"informationalVersion\":\"Development\"}}");
            }
            if (request.RequestUri?.AbsolutePath == "/api/v1/rpc/app-sessions/open")
            {
                var session = Interlocked.Increment(ref _openCount);
                return JsonResponse($"{{\"sessionId\":\"test-app-session-{session}\"}}");
            }
            if (request.RequestUri?.AbsolutePath == "/api/v1/rpc/app-sessions/close")
            {
                Interlocked.Increment(ref _closeCount);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static Task<HttpResponseMessage> JsonResponse(string json)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    json,
                    System.Text.Encoding.UTF8,
                    "application/json"),
            });
    }

    private sealed class TrackedImage : IImage, IDisposable
    {
        public Size Size => new(1, 1);

        public bool IsDisposed { get; private set; }

        public void Draw(DrawingContext context, Rect sourceRect, Rect destRect)
        {
        }

        public void Dispose() => IsDisposed = true;
    }

    private sealed class DispatcherControlPackageView(
        NavigationDispatcherProbe probe,
        IUiDispatcher dispatcher) : Control, IPackageViewNavigationTarget
    {
        private readonly NavigationDispatcherProbe _probe = RecordCreation(probe, dispatcher);

        public ValueTask OnNavigatedToAsync(
            PackageViewNavigationContext context,
            CancellationToken cancellationToken = default)
            => _probe.OnNavigatedToAsync(context, cancellationToken);
    }

    private sealed class WarmupNavigationPackageView(WarmupNavigationProbe probe)
        : Control,
            IPackageViewWarmupTarget,
            IPackageViewNavigationTarget,
            IDisposable
    {
        public async ValueTask WarmupAsync(CancellationToken cancellationToken = default)
        {
            probe.WarmupCount++;
            probe.WarmupStarted.TrySetResult();
            if (!probe.WaitForCancellation)
            {
                await probe.ReleaseWarmup.Task;
                return;
            }

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                probe.CancellationObserved.TrySetResult();
                await probe.ReleaseCancellationCleanup.Task;
                throw;
            }
        }

        public ValueTask OnNavigatedToAsync(
            PackageViewNavigationContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            probe.NavigationStarted.TrySetResult();
            return ValueTask.CompletedTask;
        }

        public void Dispose() => probe.DisposalObserved.TrySetResult();
    }

    private sealed class ReentrantNavigationPackageView(ReentrantNavigationProbe probe)
        : Control,
            IPackageViewWarmupTarget,
            IPackageViewNavigationTarget
    {
        public ValueTask WarmupAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public async ValueTask OnNavigatedToAsync(
            PackageViewNavigationContext context,
            CancellationToken cancellationToken = default)
        {
            probe.NavigationCount++;
            if (probe.OnNavigateAsync is not null)
            {
                await probe.OnNavigateAsync(cancellationToken);
            }
        }
    }

    private sealed class ReentrantNavigationProbe
    {
        public int NavigationCount { get; set; }

        public Func<CancellationToken, Task>? OnNavigateAsync { get; set; }
    }

    private sealed class WarmupNavigationProbe
    {
        public int WarmupCount { get; set; }

        public bool WaitForCancellation { get; init; }

        public TaskCompletionSource WarmupStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseWarmup { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource NavigationStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource CancellationObserved { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseCancellationCleanup { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource DisposalObserved { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class DispatcherDataContextPackageView : Control
    {
        public DispatcherDataContextPackageView(
            NavigationDispatcherProbe probe,
            IUiDispatcher dispatcher)
        {
            RecordCreation(probe, dispatcher);
            DataContext = new DispatcherDataContextTarget(probe);
        }
    }

    private sealed class DispatcherDataContextTarget(NavigationDispatcherProbe probe) : IPackageViewNavigationTarget
    {
        public ValueTask OnNavigatedToAsync(
            PackageViewNavigationContext context,
            CancellationToken cancellationToken = default)
            => probe.OnNavigatedToAsync(context, cancellationToken);
    }

    private sealed class NavigationDispatcherProbe(IUiDispatcher dispatcher)
    {
        public bool WorkerContinuationHadDispatcherAccess { get; set; }

        public bool ControlCreatedWithDispatcherAccess { get; set; }

        public bool CallbackEnteredWithDispatcherAccess { get; private set; }

        public int NavigationCount { get; private set; }

        public ValueTask OnNavigatedToAsync(
            PackageViewNavigationContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallbackEnteredWithDispatcherAccess = dispatcher.CheckAccess();
            NavigationCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TrackingUiDispatcher : IUiDispatcher
    {
        private readonly AsyncLocal<int> _accessDepth = new();

        public int InvocationCount { get; private set; }

        public bool CheckAccess() => _accessDepth.Value > 0;

        public Task InvokeAsync(Action action)
            => InvokeAsync(() =>
            {
                action();
                return Task.CompletedTask;
            });

        public async Task InvokeAsync(Func<Task> action)
        {
            await Task.Yield();
            InvocationCount++;
            _accessDepth.Value++;
            try
            {
                await action();
            }
            finally
            {
                _accessDepth.Value--;
            }
        }

        public Task<T> InvokeAsync<T>(Func<T> action)
            => InvokeAsync(() => Task.FromResult(action()));

        public async Task<T> InvokeAsync<T>(Func<Task<T>> action)
        {
            await Task.Yield();
            InvocationCount++;
            _accessDepth.Value++;
            try
            {
                return await action();
            }
            finally
            {
                _accessDepth.Value--;
            }
        }
    }

    private sealed class GateNextUiDispatcher : IUiDispatcher
    {
        private TaskCompletionSource _blocked = CompletedSource();
        private TaskCompletionSource _release = CompletedSource();
        private int _blockNext;

        public TaskCompletionSource Blocked => _blocked;

        public bool CheckAccess() => false;

        public void BlockNextInvocation()
        {
            _blocked = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _release = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Exchange(ref _blockNext, 1);
        }

        public void Release() => _release.TrySetResult();

        public Task InvokeAsync(Action action)
            => InvokeAsync(() =>
            {
                action();
                return Task.CompletedTask;
            });

        public async Task InvokeAsync(Func<Task> action)
        {
            await WaitForGateAsync();
            await action();
        }

        public Task<T> InvokeAsync<T>(Func<T> action)
            => InvokeAsync(() => Task.FromResult(action()));

        public async Task<T> InvokeAsync<T>(Func<Task<T>> action)
        {
            await WaitForGateAsync();
            return await action();
        }

        private async Task WaitForGateAsync()
        {
            if (Interlocked.Exchange(ref _blockNext, 0) == 0)
            {
                return;
            }

            _blocked.TrySetResult();
            await _release.Task;
        }

        private static TaskCompletionSource CompletedSource()
        {
            var completion = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            completion.SetResult();
            return completion;
        }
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

    private sealed class ThrowingOwnedResource : IDisposable
    {
        public int DisposeCount { get; private set; }

        public void Dispose()
        {
            DisposeCount++;
            throw new InvalidOperationException("Remaining resource disposal failed.");
        }
    }

    private static NavigationDispatcherProbe RecordCreation(
        NavigationDispatcherProbe probe,
        IUiDispatcher dispatcher)
    {
        probe.ControlCreatedWithDispatcherAccess = dispatcher.CheckAccess();
        return probe;
    }
}
