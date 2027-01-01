using Sunder.App.Models;
using Sunder.App.Services;
using Sunder.App.ViewModels;
using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Notifications;
using static Sunder.App.Tests.TestSupport.AsyncAssert;
using static Sunder.App.Tests.TestSupport.TestPaths;
using Xunit;

namespace Sunder.App.Tests;

public sealed partial class PackagesWindowViewModelTests
{
    [Fact]
    public async Task EnableSelectedPackageCommand_UsesExplicitOperationExecutor()
    {
        var runtimeClient = new FakeRuntimeApiClient([CreateInstalledPackage("agent", isEnabled: false)]);
        var executor = new FakePackageOperationExecutor();
        using var viewModel = CreateViewModel(runtimeClient, operationExecutor: executor);

        await viewModel.InitializeAsync();
        await viewModel.EnableSelectedPackageCommand.ExecuteAsync(null);

        Assert.Equal(["agent"], executor.EnabledPackageIds);
        Assert.Equal("Queued enable for agent.", viewModel.Operations.StatusText);
        Assert.False(viewModel.Operations.ShowStatusError);
    }

    [Fact]
    public async Task UninstallSelectedPackageCommand_WhenPreviewFails_ShowsErrorAndAllowsRetry()
    {
        var runtimeClient = new FakeRuntimeApiClient([CreateInstalledPackage("agent", isEnabled: true)]);
        var executor = new FakePackageOperationExecutor { UninstallPreviewError = new HttpRequestException("Runtime unavailable.") };
        using var viewModel = CreateViewModel(runtimeClient, operationExecutor: executor);
        await viewModel.InitializeAsync();
        await viewModel.UninstallSelectedPackageCommand.ExecuteAsync(null);

        Assert.Equal("Could not queue uninstall for Agent: Runtime unavailable.", viewModel.Operations.StatusText);
        Assert.True(viewModel.Operations.ShowStatusError);
        Assert.True(viewModel.UninstallSelectedPackageCommand.CanExecute(null));
    }

    [Fact]
    public async Task UnknownProvenancePackage_OffersExplicitRegistrySourceAdoption()
    {
        var package = CreateInstalledPackage("younics.ai.agent", isEnabled: false);
        var runtimeClient = new FakeRuntimeApiClient([package]);
        var executor = new FakePackageOperationExecutor();
        using var viewModel = CreateViewModel(runtimeClient, operationExecutor: executor);
        viewModel.RegistryUrlText = "https://registry.example/";

        await viewModel.InitializeAsync();

        Assert.True(viewModel.ShowAdoptSelectedInstalledPackageSource);
        Assert.True(viewModel.AdoptSelectedInstalledPackageSourceCommand.CanExecute(null));
        Assert.True(viewModel.EnableSelectedPackageCommand.CanExecute(null));

        await viewModel.AdoptSelectedInstalledPackageSourceCommand.ExecuteAsync(null);

        Assert.Equal("younics.ai.agent", executor.AdoptedPackageId);
        Assert.Equal(new Uri("https://registry.example/"), executor.AdoptionRegistryUrl);
        Assert.Equal(
            "Queued Registry source adoption for younics.ai.agent.",
            viewModel.Operations.StatusText);
    }

    [Fact]
    public async Task EnableSelectedPackageCommand_WhenOperationServicePresent_QueuesBackgroundOperation()
    {
        var runtimeClient = new FakeRuntimeApiClient(
            [CreateInstalledPackage("agent", isEnabled: false)]
        );
        var queue = new BackgroundTaskQueueService(maxParallelism: 1);
        var notificationCenter = CreateNotificationCenter();
        var lifecycleApplications = new List<RuntimePackageStamp>();
        using var operationService = new PackageOperationService(
            queue,
            new FakeRuntimeApiClientFactory(runtimeClient),
            (stamp, _) =>
            {
                lifecycleApplications.Add(stamp);
                return Task.CompletedTask;
            },
            notificationCenter);
        using var viewModel = new PackagesWindowViewModel(
            runtimeClient,
            new FakePackageArchivePicker(),
            operationService,
            backgroundTaskQueue: queue,
            registryClientFactory: null)
        {
            Mode = PackageWindowMode.Installed,
            RegistryUrlText = string.Empty,
        };

        await viewModel.InitializeAsync();
        await viewModel.EnableSelectedPackageCommand.ExecuteAsync(null);
        await WaitForConditionAsync(() => queue.ListTasks().Any(IsCompletedEnableOperation));

        Assert.Equal(["agent"], runtimeClient.EnabledPackageIds);
        Assert.Single(lifecycleApplications);
    }

    [Fact]
    public async Task InstalledPackageCommands_CanExecuteReflectsSelectionAndBusyState()
    {
        var runtimeClient = new FakeRuntimeApiClient(
            [CreateInstalledPackage("agent", isEnabled: false)]
        );
        using var viewModel = CreateViewModel(runtimeClient);

        await viewModel.InitializeAsync();

        Assert.True(viewModel.RefreshCommand.CanExecute(null));
        Assert.True(viewModel.InstallPackageCommand.CanExecute(null));
        Assert.True(viewModel.EnableSelectedPackageCommand.CanExecute(null));
        Assert.False(viewModel.DisableSelectedPackageCommand.CanExecute(null));
        Assert.True(viewModel.UninstallSelectedPackageCommand.CanExecute(null));
        Assert.False(viewModel.UpdateSelectedInstalledPackageCommand.CanExecute(null));

        viewModel.Operations.IsBusy = true;

        Assert.False(viewModel.RefreshCommand.CanExecute(null));
        Assert.False(viewModel.InstallPackageCommand.CanExecute(null));
        Assert.False(viewModel.EnableSelectedPackageCommand.CanExecute(null));
        Assert.False(viewModel.DisableSelectedPackageCommand.CanExecute(null));
        Assert.False(viewModel.UninstallSelectedPackageCommand.CanExecute(null));
        Assert.False(viewModel.UpdateSelectedInstalledPackageCommand.CanExecute(null));
    }

    [Fact]
    public void OperationPresentation_BusyLeaseDoesNotClearAnotherActiveOperation()
    {
        var presentation = new PackageOperationPresentationViewModel(new FakePackageOperationExecutor());
        var first = presentation.EnterBusy();
        var second = presentation.EnterBusy();

        first.Dispose();

        Assert.True(presentation.IsBusy);

        second.Dispose();

        Assert.False(presentation.IsBusy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FooterCountsOnlyFollowersAndIndividualUpdatesPreserveTracking(bool pinned)
    {
        var detailRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDetails = new TaskCompletionSource<RegistryPackageDetails?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdDetails = false;
        var registryClient = new FakeRegistryApiClient
        {
            Updates = [
                CreateUpdate("younics.ai.agent", "1.0.0", "1.1.0"),
                CreateUpdate("younics.sunder.package.maker", "1.0.0", "1.1.0"),
            ],
            SearchResults = _ => [CreateRegistryPackage("younics.ai.agent", "1.1.0")],
            PackageDetails = (id, token) =>
            {
                if (!holdDetails) return Task.FromResult<RegistryPackageDetails?>(CreateRegistryPackageDetails(id, "1.1.0"));
                detailRequested.TrySetResult();
                return releaseDetails.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            },
        };
        var package = CreateInstalledPackage("younics.ai.agent", true, isRegistryManaged: true);
        if (pinned) package = Pin(package);
        var maker = CreateInstalledPackage("younics.sunder.package.maker", true, isRegistryManaged: true);
        var runtime = new FakeRuntimeApiClient([package, maker]) { RegistryUpdates = registryClient.Updates };
        await using var queue = new BackgroundTaskQueueService();
        var checks = new PackageUpdateStartupCheckService(queue, new FakeRuntimeApiClientFactory(runtime),
            new AppPackageNotificationService(CreateNotificationCenter(), "sunder.app", "Sunder"), origin =>
            {
                Assert.Equal(package.Provenance.RegistryOrigin, origin.AbsoluteUri);
                return registryClient;
            });
        var check = checks.EnqueueStartupCheck();
        await WaitForConditionAsync(() => queue.GetTask(check.TaskId)?.IsTerminal == true);
        var executor = new FakePackageOperationExecutor();
        using var viewModel = CreateViewModel(runtime, _ => registryClient, operationExecutor: executor, updateChecks: checks);
        viewModel.RegistryUrlText = "https://registry.example/";

        await viewModel.InitializeAsync();

        Assert.Equal(2, viewModel.AvailableUpdateCount);
        Assert.Equal(pinned ? 1 : 2, viewModel.BulkUpdateCount);
        Assert.Equal(!pinned, viewModel.ShowUpdateAllPackages);
        Assert.True(viewModel.ShowUpdateSelectedInstalledPackage);
        await viewModel.UpdateSelectedInstalledPackageCommand.ExecuteAsync(null);
        await viewModel.UpdateAllPackagesCommand.ExecuteAsync(null);
        if (pinned)
        {
            Assert.Equal(package.PackageId, executor.MarketplaceInstallPackageId);
            Assert.Equal(new Uri(package.Provenance.RegistryOrigin!), executor.InstallOrigin);
            Assert.Null(executor.MarketplaceInstallTag);
            Assert.Equal("1.1.0", executor.MarketplaceInstallVersion);
        }
        else Assert.Equal(package.PackageId, executor.RecordedUpdatePackageId);
        Assert.Equal(!pinned, executor.BulkUpdateQueued);

        holdDetails = true;
        var opening = viewModel.ShowMarketplaceCommand.ExecuteAsync(null);
        await detailRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.False(viewModel.ShowMarketplacePackageDetailsContent);
            Assert.True(viewModel.ShowMarketplaceUpdateButton);
            Assert.Equal("Update available: 1.0.0 → 1.1.0", viewModel.SelectedMarketplaceUpdateText);
            await viewModel.UpdateSelectedMarketplacePackageCommand.ExecuteAsync(null);
            Assert.Equal(pinned ? 0 : 2, executor.ReviewedUpdates);
            Assert.Equal(pinned ? 2 : 0, executor.MarketplaceInstalls);
            Assert.Equal("1.1.0", executor.DisplayedVersion);
        }
        finally
        {
            releaseDetails.TrySetResult(CreateRegistryPackageDetails(package.PackageId, "1.1.0"));
            await opening;
        }

        Assert.Equal(!pinned, viewModel.ShowUpdateAllPackages);
        Assert.Equal("Update 1.1.0", Assert.Single(viewModel.Marketplace.Packages).ActionText);
        Assert.Equal("Update", viewModel.SelectedReleaseActionText);
        Assert.True(viewModel.CanUpdateSelectedMarketplacePackage);
        Assert.Equal(pinned ? package.PackageId : null, executor.MarketplaceInstallPackageId);
        Assert.Equal(pinned ? null : package.PackageId, executor.RecordedUpdatePackageId);
        Assert.Equal(pinned ? 2 : 1, runtime.PlanCalls); // Older Registry: one joint plan per tracking policy.

        static InstalledPackageDescriptor Pin(InstalledPackageDescriptor installed) => installed with
        {
            Provenance = installed.Provenance with
            {
                VersionPolicy = InstalledPackageVersionPolicy.ExplicitVersion,
                RequestedVersion = installed.Version,
                RequestedTag = null,
            },
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OpenRefreshRefreshUpdateAll_BatchesTwelvePackagesAndSurvivesFailedPreviews(bool fromDesktop) => HeadlessAppCollection.DispatchAsync(async () =>
    {
        var inventory = Enumerable.Range(0, 12).Select(index =>
        {
            var package = CreateInstalledPackage($"example.package{index}", true, isRegistryManaged: true);
            return index < 3 ? package : package with { Provenance = package.Provenance with
                { VersionPolicy = InstalledPackageVersionPolicy.ExplicitVersion, RequestedVersion = package.Version, RequestedTag = null } };
        }).ToArray();
        var followers = inventory.Take(3).Select(package => package.PackageId).ToArray();
        var registryRequests = new List<RegistryDiscoverPackageUpdatesRequest>();
        var registry = new FakeRegistryApiClient
        {
            SearchResults = _ => [CreateRegistryPackage(followers[0], "1.1.0")],
            Discovery = request =>
            {
                registryRequests.Add(request);
                return request.Selection.Packages.Select(change => new RegistryPackageUpdateObservation(change.PackageId, "1.0.0", "1.1.0", null,
                    !request.PinnedPackageIds.Contains(change.PackageId))).ToArray();
            },
        };
        var preview = new TestSupport.RegistryInstallationTestClient { PackageIds = followers, PackageVersion = "1.1.0", RuntimeReady = true };
        var runtime = new FakeRuntimeApiClient(inventory) { Update = preview.UpdateRegistryPackagesAsync };
        await using var queue = new BackgroundTaskQueueService();
        var factory = new FakeRuntimeApiClientFactory(runtime);
        var notifications = CreateNotificationCenter();
        var checks = new PackageUpdateStartupCheckService(queue, factory, new AppPackageNotificationService(notifications, "sunder.app", "Sunder"), _ => registry);
        var reviews = 0;
        using var review = new RegistryPackageInstallService((plan, _) =>
        {
            Assert.Equal(followers, plan.Plan.Items.Select(item => item.PackageId));
            reviews++;
            return Task.FromResult(false);
        }, queue);
        using var operations = new PackageOperationService(queue, factory, (_, _) => Task.CompletedTask, notifications, review);
        using var view = CreateViewModel(runtime, _ => registry, operationExecutor: operations, updateChecks: checks);
        view.Mode = PackageWindowMode.Marketplace;
        view.RegistryUrlText = registry.RegistryUrl.AbsoluteUri;
        if (fromDesktop)
        {
            view.StartWithInstalledPackages();
            await view.InitializeAsync();
            Assert.True(view.IsInstalledMode);
            Assert.Equal(12, view.InstalledPackageCount);
            Assert.Empty(queue.ListTasks(PackageUpdateStartupCheckService.GroupKey));
            Assert.Empty(registry.SearchQueries);
            await view.ShowMarketplaceCommand.ExecuteAsync(null);
        }
        else await view.InitializeAsync();
        await WaitForConditionAsync(() => view.AvailableUpdateCount == 12);
        await view.RefreshCommand.ExecuteAsync(null);
        await view.RefreshCommand.ExecuteAsync(null);
        var bulk = Assert.Single(registryRequests);
        Assert.Equal(12, bulk.Selection.Packages.Count);
        Assert.Equal(inventory.Skip(3).Select(package => package.PackageId), bulk.PinnedPackageIds);
        Assert.Equal(0, runtime.PlanCalls);
        Assert.Equal(3, view.BulkUpdateCount);
        await view.UpdateAllPackagesCommand.ExecuteAsync(null);
        Assert.Equal(1, reviews);
        foreach (var failure in new[] { "Registry rate limit exceeded.", "Registry rate limit exceeded.", "Registry offline." })
        {
            runtime.Update = (_, _) => failure.Contains("offline", StringComparison.Ordinal)
                ? throw new HttpRequestException(failure)
                : Task.FromResult(new RuntimeRegistryPackageChangeResult(false, RuntimeRegistryErrorCode.RegistryUnavailable, failure,
                    false, false, [], [failure], [], []));
            await view.UpdateAllPackagesCommand.ExecuteAsync(null);
            Assert.True(view.Operations.ShowStatusError);
            Assert.Equal(failure, view.Operations.StatusText);
            Assert.True(view.UpdateAllPackagesCommand.CanExecute(null));
        }
        Assert.Equal(1, reviews);
        runtime.Update = preview.UpdateRegistryPackagesAsync;
        await view.UpdateAllPackagesCommand.ExecuteAsync(null);
        Assert.Equal(2, reviews);
        Assert.Empty(preview.Updates);
        runtime.Update = async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Unreachable");
        };
        var pending = view.UpdateAllPackagesCommand.ExecuteAsync(null);
        view.Dispose();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Package change cancelled.", view.Operations.StatusText);
        Assert.Empty(queue.ListTasks(PackageOperationService.PackageStoreGroupKey));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IndividualUpdateAndAdoption_FailedOrCancelledPreviewDoesNotQueue(bool adoption)
    {
        var package = CreateInstalledPackage("test.package", true, isRegistryManaged: !adoption);
        var runtime = new FakeRuntimeApiClient([package]);
        var registry = new FakeRegistryApiClient { Discovery = _ => [new(package.PackageId, package.Version, "1.1.0", null, true)] };
        await using var queue = new BackgroundTaskQueueService();
        var factory = new FakeRuntimeApiClientFactory(runtime);
        var notifications = CreateNotificationCenter();
        var checks = new PackageUpdateStartupCheckService(queue, factory, new AppPackageNotificationService(notifications, "sunder.app", "Sunder"), _ => registry);
        using var reviews = new RegistryPackageInstallService((_, _) => throw new InvalidOperationException("Unexpected review"), queue);
        using var operations = new PackageOperationService(queue, factory, (_, _) => Task.CompletedTask, notifications, reviews);
        using var view = CreateViewModel(runtime, _ => registry, operationExecutor: operations, updateChecks: checks);
        view.RegistryUrlText = registry.RegistryUrl.AbsoluteUri;
        var observation = checks.EnqueueStartupCheck();
        await WaitForConditionAsync(() => queue.GetTask(observation.TaskId)?.IsTerminal == true);
        await view.InitializeAsync();
        var command = adoption ? view.AdoptSelectedInstalledPackageSourceCommand : view.UpdateSelectedInstalledPackageCommand;
        await WaitForConditionAsync(() => command.CanExecute(null));
        foreach (var error in new[] { "Rate limit exceeded. Retry after 60 seconds.", "Rate limit exceeded. Retry after 60 seconds.", "Registry offline." })
        {
            runtime.Update = (_, _) => throw new HttpRequestException(error);
            runtime.Adopt = (_, _) => throw new HttpRequestException(error);
            await command.ExecuteAsync(null);
            Assert.True(view.Operations.ShowStatusError);
            Assert.Equal(error, view.Operations.StatusText);
            Assert.True(command.CanExecute(null));
        }
        runtime.Update = (_, token) => WaitForStop(token);
        runtime.Adopt = (_, token) => WaitForStop(token);
        var pending = command.ExecuteAsync(null);
        view.Dispose();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Package change cancelled.", view.Operations.StatusText);
        Assert.Empty(queue.ListTasks(PackageOperationService.PackageStoreGroupKey));
        Assert.Equal(package, Assert.Single(await runtime.GetInstalledPackagesAsync(default)));

        static async Task<RuntimeRegistryPackageChangeResult> WaitForStop(CancellationToken token)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Unreachable");
        }
    }

    [Fact]
    public async Task InstalledPackages_UsePackageIconAssetUriWhenAvailable()
    {
        var runtimeClient = new FakeRuntimeApiClient(
            [
                CreateInstalledPackage(
                    "agent",
                    isEnabled: true,
                    new PackageIconDescriptor(null, "assets/icons/agent.svg")
                ),
            ]
        );
        var viewModel = CreateViewModel(runtimeClient);

        await viewModel.InitializeAsync();

        var package = Assert.Single(viewModel.Installed.Packages);
        Assert.Equal(
            new Uri("file:///packages/agent/assets/assets/icons/agent.svg"),
            package.IconUri
        );
        Assert.Equal("A", package.Glyph);
        Assert.True(package.ShowGlyphFallback);
        Assert.True(viewModel.ShowSelectedPackageIcon);
        Assert.Equal("A", viewModel.SelectedPackageGlyph);
        Assert.True(viewModel.SelectedPackageShowGlyphFallback);
    }

    [Fact]
    public async Task InstalledPackageDetails_LoadSourceBoundInformation()
    {
        var runtimeClient = new FakeRuntimeApiClient(
        [
            CreateInstalledPackage(
                "agent",
                isEnabled: true,
                rpcContractUses:
                [
                    new PackageRpcContractUseDescriptor(
                        SunderPackageFormat.RuntimeHostRole,
                        "dev.sunder.execution",
                        "1.4.2+desktop",
                        new string('a', 64),
                        Required: true,
                        Actions: ["invoke", "discover"]),
                ]),
        ]);
        runtimeClient.Information = (_, _) => Task.FromResult<PackageInformationDescriptor?>(InformationFor("agent", "runtime", "dev.sunder.execution", "1.4.2+desktop"));
        using var viewModel = CreateViewModel(runtimeClient);

        await viewModel.InitializeAsync();
        await WaitForConditionAsync(() => viewModel.Information.IsLoaded);

        var access = Assert.Single(viewModel.Information.ServiceAccess);
        Assert.Equal("Background worker", access.Scope);
        Assert.Equal("dev.sunder.execution", access.ContractId);
        Assert.Equal("1.4.2+desktop", access.Version);
        Assert.Equal("Required for service readiness", access.Requirement);
        Assert.Equal("Find services · Call services", access.Actions);
        var unchanged = viewModel.Information;
        viewModel.SearchText = "agent";
        Assert.Same(unchanged, viewModel.Information);
    }

    [Fact]
    public async Task Information_LateOrMismatchedSourceCannotReplaceCurrentSelection()
    {
        var late = new TaskCompletionSource<PackageInformationDescriptor?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new FakeRuntimeApiClient([CreateInstalledPackage("alpha", true), CreateInstalledPackage("beta", true)]);
        var first = true;
        runtime.Information = (id, _) =>
        {
            if (id == "alpha" && first)
            {
                first = false;
                started.TrySetResult();
                return late.Task; // deliberately ignores cancellation
            }
            var info = InformationFor(id, "runtime", "example." + id, "1.0.0") with
            { DeclaredTargets = [new("runtime", "linux-x64"), new("runtime", "osx-arm64")] };
            return Task.FromResult<PackageInformationDescriptor?>(info);
        };
        using var vm = CreateViewModel(runtime);
        await vm.InitializeAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        vm.SelectedInstalledPackage = vm.Installed.Packages.Single(value => value.PackageId == "beta");
        await WaitForConditionAsync(() => vm.Information.IsLoaded);
        late.SetResult(InformationFor("alpha", "runtime", "example.stale", "1.0.0"));
        await Task.Yield();
        Assert.Equal("example.beta", Assert.Single(vm.Information.ServiceAccess).ContractId);
        Assert.Contains("Linux x64", vm.Platforms.Summary, StringComparison.Ordinal);

        runtime.Information = (id, _) => Task.FromResult<PackageInformationDescriptor?>(InformationFor(id, "runtime", "example." + id, "1.0.0") with { Version = "9.0.0" });
        vm.SelectedInstalledPackage = vm.Installed.Packages.Single(value => value.PackageId == "alpha");
        await WaitForConditionAsync(() => vm.Information.HasStatus && !vm.Information.Status.StartsWith("Loading", StringComparison.Ordinal));
        Assert.False(vm.Information.HasNoPublicBindings);
        Assert.Empty(vm.Information.ServiceAccess);
        Assert.Null(vm.Platforms.SupportsCurrentPlatform);
    }

    [Fact]
    public async Task DependencyNavigationReturnsToTheOriginalFilteredPackage()
    {
        var runtime = new FakeRuntimeApiClient([CreateInstalledPackage("alpha", true), CreateInstalledPackage("beta", true)]);
        runtime.Information = (id, _) => Task.FromResult<PackageInformationDescriptor?>(new(id, "1.0.0", new('a', 64), PackageSourceKind.Installed,
            [new("runtime", AppPackageTargetEnvironment.CurrentRid, "core.v1")],
            id == "alpha" ? [new("beta", ">=1.0.0", "optional", [])] : [], [], []));
        using var vm = CreateViewModel(runtime);
        await vm.InitializeAsync();
        vm.SearchText = "alpha";
        await WaitForConditionAsync(() => vm.Information.Dependencies.Count == 1);
        Assert.Single(vm.Installed.Packages);
        vm.Information.Dependencies[0].NavigateCommand!.Execute(null);
        await WaitForConditionAsync(() => vm.SelectedInstalledPackage?.PackageId == "beta");
        Assert.True(vm.CanGoBackInPackageDetails);
        await vm.GoBackInPackageDetailsCommand.ExecuteAsync(null);
        Assert.Equal("alpha", vm.SearchText);
        Assert.Equal("alpha", vm.SelectedInstalledPackage!.PackageId);
        Assert.False(vm.CanGoBackInPackageDetails);
    }

    [Fact]
    public async Task InstalledPackageDetails_ProjectExecutionRuntimeCompatibilityAndMissingWarnings()
    {
        var healthyBinding = CreateExecutionRuntimeBinding("dotnet", "8.0.1", "linux-x64");
        var missingBinding = CreateExecutionRuntimeBinding("node", "22.1.0", "linux-x64");
        var runtimeClient = new FakeRuntimeApiClient([
            CreateInstalledPackage(
                "agent",
                isEnabled: true,
                executionRuntimeBindings: [healthyBinding, missingBinding]),
        ])
        {
            ExecutionRuntimes = [CreateExecutionRuntimeSummary(healthyBinding, healthy: true)],
        };
        using var viewModel = CreateViewModel(runtimeClient);

        viewModel.Mode = PackageWindowMode.Marketplace;
        await viewModel.InitializeAsync();
        viewModel.Mode = PackageWindowMode.Installed;
        Assert.Equal(2, viewModel.SelectedPackageExecutionRuntimes.Count);
        Assert.All(viewModel.SelectedPackageExecutionRuntimes, status => Assert.False(status.CanRepair));
        Assert.Contains("not been checked", viewModel.SelectedPackageExecutionRuntimeSummary);
        await viewModel.InitializeAsync();

        Assert.True(viewModel.HasSelectedPackageExecutionRuntimes);
        Assert.Equal(2, viewModel.SelectedPackageExecutionRuntimes.Count);
        Assert.Contains("1 of 2", viewModel.SelectedPackageExecutionRuntimeSummary, StringComparison.Ordinal);
        var healthy = Assert.Single(viewModel.SelectedPackageExecutionRuntimes, runtime => runtime.Title.StartsWith("dotnet", StringComparison.Ordinal));
        var missing = Assert.Single(viewModel.SelectedPackageExecutionRuntimes, runtime => runtime.Title.StartsWith("node", StringComparison.Ordinal));
        Assert.Equal("Compatible", healthy.StatusText);
        Assert.False(healthy.ShowWarning);
        Assert.Equal("Missing", missing.StatusText);
        Assert.True(missing.ShowWarning);
        Assert.True(missing.CanRepair);
        Assert.Equal("Restore", missing.ActionText);
    }

    [Fact]
    public async Task InstalledPackageDetails_HealthyRetiredWorkerNeedsAPackageUpdate()
    {
        const string id = "agent";
        var runtime = TestSupport.RuntimeManagementTestClient.Installed();
        var identity = runtime.Identity with { Rid = AppPackageTargetEnvironment.CurrentRid, VendorVersion = "10.0.12" };
        var binding = new PackageTargetExecutionRuntimeBinding(SunderPackageFormat.RuntimeHostRole, identity.Rid,
            TestSupport.RuntimeManagementTestClient.Requirement with { VersionRange = ">=10.0.0 <11.0.0" },
            identity, runtime.InstalledArtifact, runtime.InstalledAtUtc);
        var client = new FakeRuntimeApiClient([CreateInstalledPackage(id, true, executionRuntimeBindings: [binding])])
        {
            SessionPackages = [CreateSessionPackage(id, PackageReadinessState.Failed) with
            {
                IsEnabled = false, FailureOrigin = PackageFailureOrigin.RuntimeActivation, LastError = "Worker could not start.",
            }],
            ExecutionRuntimes = [runtime with { Identity = identity, Support = runtime.Support with { SupportLine = "10.0 LTS" } }],
        };
        using var viewModel = CreateViewModel(client);
        await viewModel.InitializeAsync();

        var status = Assert.Single(viewModel.SelectedPackageExecutionRuntimes);
        Assert.Equal("Package update required", status.StatusText);
        Assert.True(viewModel.SelectedPackageExecutionRuntimeNeedsAttention);
        Assert.Equal("1 runtime binding requires attention", viewModel.SelectedPackageExecutionRuntimeSummary);
        Assert.False(status.CanRepair);
        Assert.Contains(".NET 11", viewModel.SelectedPackageOperationHint);
        Assert.DoesNotContain("uninstall", viewModel.SelectedPackageOperationHint);
        Assert.Equal("Worker could not start.", viewModel.SelectedPackageError);
        Assert.False(viewModel.ShowUpdateSelectedInstalledPackage);
    }

    [Fact]
    public async Task RepairExecutionRuntimeCommand_DelegatesExactIdentityAndRefreshesCompatibility()
    {
        var binding = CreateExecutionRuntimeBinding("dotnet", "8.0.1", "linux-x64");
        RuntimeExecutionRuntimeIdentity? repairedIdentity = null;
        var runtimeClient = new FakeRuntimeApiClient([
            CreateInstalledPackage(
                "agent",
                isEnabled: true,
                executionRuntimeBindings: [binding]),
        ])
        {
            ExecutionRuntimes = [CreateExecutionRuntimeSummary(binding, healthy: false)],
        };
        runtimeClient.RepairRuntime = (identity, _) =>
        {
            repairedIdentity = identity;
            var healthy = CreateExecutionRuntimeSummary(binding, healthy: true);
            runtimeClient.ExecutionRuntimes = [healthy];
            return Task.FromResult(new RuntimeExecutionRuntimeOperationResult(
                true,
                null,
                "Execution runtime repaired.",
                RuntimeExecutionRuntimeOperationActions.Repair,
                healthy,
                AlreadyPresent: false));
        };
        using var viewModel = CreateViewModel(runtimeClient);
        await viewModel.InitializeAsync();
        var runtime = Assert.Single(viewModel.SelectedPackageExecutionRuntimes);
        Assert.True(runtime.CanRepair);
        Assert.True(viewModel.RepairExecutionRuntimeCommand.CanExecute(runtime));

        await viewModel.RepairExecutionRuntimeCommand.ExecuteAsync(runtime);

        Assert.Equal(binding.Runtime, repairedIdentity);
        Assert.Same(runtimeClient.RuntimeImpact, runtimeClient.LastRepairImpact);
        Assert.Equal("Compatible", Assert.Single(viewModel.SelectedPackageExecutionRuntimes).StatusText);
        Assert.Equal("Execution runtime repaired.", viewModel.Operations.StatusText);
    }

    [Fact]
    public async Task RepairExecutionRuntimeCommand_RestoredRuntimeRefreshesAfterReloadFailure()
    {
        var binding = CreateExecutionRuntimeBinding("dotnet", "8.0.1", "linux-x64");
        var runtimeClient = new FakeRuntimeApiClient([
            CreateInstalledPackage(
                "agent",
                isEnabled: true,
                executionRuntimeBindings: [binding]),
        ]);
        runtimeClient.RepairRuntime = (_, _) =>
        {
            var healthy = CreateExecutionRuntimeSummary(binding, healthy: true);
            runtimeClient.ExecutionRuntimes = [healthy];
            return Task.FromResult(new RuntimeExecutionRuntimeOperationResult(
                false,
                ExecutionRuntimeErrorCodes.InstallFailed,
                "Runtime restored, but package reload failed.",
                RuntimeExecutionRuntimeOperationActions.Repair,
                healthy,
                AlreadyPresent: false,
                runtimeClient.RuntimeImpact));
        };
        using var viewModel = CreateViewModel(runtimeClient);
        await viewModel.InitializeAsync();
        var missing = Assert.Single(viewModel.SelectedPackageExecutionRuntimes);
        Assert.Equal("Missing", missing.StatusText);

        await viewModel.RepairExecutionRuntimeCommand.ExecuteAsync(missing);

        Assert.Equal("Compatible", Assert.Single(viewModel.SelectedPackageExecutionRuntimes).StatusText);
        Assert.Equal("Runtime restored, but package reload failed.", viewModel.Operations.StatusText);
    }

    [Fact]
    public async Task RepairExecutionRuntimeCommand_RequiresConfirmationForSharedImpact()
    {
        var binding = CreateExecutionRuntimeBinding("dotnet", "8.0.1", "linux-x64");
        var impact = new RuntimeExecutionRuntimeImpact(
            2,
            ["agent", "tools"],
            new string('e', 64));
        var runtimeClient = new FakeRuntimeApiClient([
            CreateInstalledPackage(
                "agent",
                isEnabled: true,
                executionRuntimeBindings: [binding]),
        ])
        {
            ExecutionRuntimes = [CreateExecutionRuntimeSummary(binding, healthy: false)],
            RuntimeImpact = impact,
            RepairRuntime = (_, _) => throw new InvalidOperationException("Repair must not run without confirmation."),
        };
        RuntimeExecutionRuntimeImpact? confirmedImpact = null;
        using var viewModel = CreateViewModel(
            runtimeClient,
            confirmSharedRuntimeRepair: (runtime, candidate, _) =>
            {
                Assert.Equal(binding.Runtime, runtime.Identity);
                confirmedImpact = candidate;
                return Task.FromResult(false);
            });
        await viewModel.InitializeAsync();

        await viewModel.RepairExecutionRuntimeCommand.ExecuteAsync(
            Assert.Single(viewModel.SelectedPackageExecutionRuntimes));

        Assert.Same(impact, confirmedImpact);
        Assert.Null(runtimeClient.LastRepairImpact);
        Assert.Equal("Execution runtime repair cancelled.", viewModel.Operations.StatusText);
    }

    [Fact]
    public async Task RefreshInstalledPackages_PreservesUnchangedRowsAndReplacesChangedRows()
    {
        var runtimeClient = new FakeRuntimeApiClient(
            [
                CreateInstalledPackage("agent", isEnabled: true),
                CreateInstalledPackage(
                    "tools",
                    isEnabled: true,
                    rpcContractUses:
                    [
                        new PackageRpcContractUseDescriptor(
                            SunderPackageFormat.AppHostRole,
                            "dev.sunder.tools",
                            "1.0.0",
                            new string('b', 64),
                            Required: true,
                            Actions: ["invoke"]),
                    ]),
            ]
        );
        using var viewModel = CreateViewModel(runtimeClient);
        await viewModel.InitializeAsync();
        var originalAgent = Assert.Single(viewModel.Installed.Packages, package => package.PackageId == "agent");
        var originalTools = Assert.Single(viewModel.Installed.Packages, package => package.PackageId == "tools");

        runtimeClient.AddInstalledPackage(CreateInstalledPackage("agent", isEnabled: false));
        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.NotSame(originalAgent, Assert.Single(viewModel.Installed.Packages, package => package.PackageId == "agent"));
        Assert.Same(originalTools, Assert.Single(viewModel.Installed.Packages, package => package.PackageId == "tools"));
    }

    [Fact]
    public async Task PackageSnapshotReadiness_RemainsCurrentAfterOlderCatalogRefresh()
    {
        var ready = CreateSessionPackage("agent", PackageReadinessState.Ready);
        var runtimeClient = new FakeRuntimeApiClient([
            CreateInstalledPackage("agent", isEnabled: true),
        ])
        {
            SessionPackages = [ready],
        };
        using var viewModel = CreateViewModel(runtimeClient);
        await viewModel.InitializeAsync();
        var snapshot = new RuntimePackageSnapshot(
            Guid.NewGuid(),
            SessionGeneration: 1,
            EventSequence: 2,
            RuntimeBootstrapState.Ready,
            ActivePackages: [],
            SessionPackages: [ready with { Readiness = PackageReadinessState.Degraded }],
            Warnings: [],
            Errors: []);

        await viewModel.ApplyPackageSnapshotAsync(snapshot, CancellationToken.None);
        Assert.Equal(
            "Degraded",
            Assert.Single(viewModel.Installed.Packages, package => package.PackageId == "agent").StatusText);

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(
            "Degraded",
            Assert.Single(viewModel.Installed.Packages, package => package.PackageId == "agent").StatusText);
    }

    [Fact]
    public async Task UninstallSnapshot_DropsRemovedSelectionBeforeLoadingDetailsAndKeepsInstalledOnlyRows()
    {
        var runtimeClient = new FakeRuntimeApiClient([
            CreateInstalledPackage("agent", isEnabled: true),
            CreateInstalledPackage("tools", isEnabled: false),
        ]) { SessionPackages = [CreateSessionPackage("agent", PackageReadinessState.Ready)] };
        using var viewModel = CreateViewModel(runtimeClient);
        await viewModel.InitializeAsync();
        Assert.Equal("agent", viewModel.Installed.SelectedPackage?.PackageId);
        runtimeClient.RemoveInstalledPackage("agent");
        var detailReads = new List<string>();
        runtimeClient.Information = (id, _) =>
        {
            detailReads.Add(id);
            return Task.FromResult<PackageInformationDescriptor?>(null);
        };
        var snapshot = new RuntimePackageSnapshot(Guid.NewGuid(), 2, 3, RuntimeBootstrapState.Ready, [], [], [], []);

        await viewModel.ApplyPackageSnapshotAsync(snapshot, CancellationToken.None);
        Assert.Equal("tools", Assert.Single(viewModel.Installed.Packages).PackageId);
        Assert.Equal("tools", viewModel.Installed.SelectedPackage?.PackageId);
        Assert.DoesNotContain("agent", detailReads);
        var catalogReads = runtimeClient.GetInstalledPackagesCallCount;
        await viewModel.ApplyPackageSnapshotAsync(snapshot with { EventSequence = 4 }, CancellationToken.None);
        Assert.Equal(catalogReads, runtimeClient.GetInstalledPackagesCallCount);
    }

    [Fact]
    public async Task DevOverlayDetails_UseActiveSourceInformationInsteadOfInstalledDeclarations()
    {
        var runtimeClient = new FakeRuntimeApiClient(
        [
            CreateInstalledPackage(
                "agent",
                isEnabled: true,
                rpcContractUses:
                [
                    new PackageRpcContractUseDescriptor(
                        SunderPackageFormat.RuntimeHostRole,
                        "example.installed",
                        "1.0.0",
                        new string('c', 64),
                        Required: true,
                        Actions: ["invoke"]),
                ]),
        ])
        {
            SessionPackages =
            [
                new SessionPackageDescriptor(
                    "agent",
                    "Agent",
                    "1.0.0",
                    PackageHostRoles.Runtime,
                    null,
                    IsEnabled: true,
                    PackageReadinessState.Ready,
                    Views: [],
                    FailureOrigin: null,
                    LastError: null,
                    LastFailureAtUtc: null,
                    FailureCount: 0,
                    RpcContractUses:
                    [
                        new PackageRpcContractUseDescriptor(
                            SunderPackageFormat.AppHostRole,
                            "example.development",
                            "2.0.0",
                            new string('d', 64),
                            Required: true,
                            Actions: ["discover", "invoke"]),
                    ]),
            ],
        };
        runtimeClient.Information = (_, _) => Task.FromResult<PackageInformationDescriptor?>(InformationFor("agent", "app", "example.development", "2.0.0") with { SourceKind = PackageSourceKind.Dev, Summary = "Development overlay summary" });
        using var viewModel = CreateViewModel(runtimeClient);

        await viewModel.InitializeAsync();
        await WaitForConditionAsync(() => viewModel.Information.IsLoaded);

        var access = Assert.Single(viewModel.Information.ServiceAccess);
        Assert.Equal("Desktop UI", access.Scope);
        Assert.Equal("example.development", access.ContractId);
        Assert.Equal("Development overlay summary", viewModel.SelectedPackageSummary);
        Assert.Equal("2.0.0", access.Version);
        Assert.Equal("Find services · Call services", access.Actions);
    }

    [Fact]
    public void MarketplacePackages_UseRegistryIconUrlWhenAvailable()
    {
        var iconUri = new Uri(
            "http://127.0.0.1:1/api/v1/packages/younics.ai.agent/versions/1.0.0/icon"
        );
        using var package = new RegistryPackageSearchItemViewModel(
            new RegistryPackageSummary(
                "younics.ai.agent",
                "AI Agent",
                "Adds local agents.",
                "1.0.0",
                iconUri.ToString(),
                IsYanked: false,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow
            ),
            installedVersion: null,
            update: null,
            _ => Task.CompletedTask,
            loadIcon: false
        );

        Assert.Equal(iconUri, package.IconUri);
        Assert.Equal("A", package.Glyph);
        Assert.True(package.ShowGlyphFallback);
    }

    [Fact]
    public async Task SearchText_WhenMarketplaceMode_SearchesRegistryAfterThrottle()
    {
        var registryClient = new FakeRegistryApiClient
        {
            SearchResults = _ => [CreateRegistryPackage("younics.ai.agent")],
        };
        var runtimeClient = new FakeRuntimeApiClient([]);
        using var viewModel = CreateViewModel(
            runtimeClient,
            _ => registryClient,
            TimeSpan.FromMilliseconds(40)
        );
        viewModel.Mode = PackageWindowMode.Marketplace;
        viewModel.RegistryUrlText = "https://registry.example/";

        viewModel.SearchText = " agent ";

        await WaitForConditionAsync(() => registryClient.SearchQueries.Count == 1);

        Assert.Collection(registryClient.SearchQueries, query => Assert.Equal("agent", query));
        Assert.Collection(
            viewModel.Marketplace.Packages,
            package => Assert.Equal("younics.ai.agent", package.PackageId)
        );
        Assert.True(viewModel.HasSearchText);
    }

    [Fact]
    public async Task MarketplaceSortOption_WhenChanged_SearchesWithSelectedSort()
    {
        var registryClient = new FakeRegistryApiClient
        {
            SearchResults = _ => [CreateRegistryPackage("younics.ai.agent")],
        };
        using var viewModel = CreateViewModel(
            new FakeRuntimeApiClient([]),
            _ => registryClient,
            TimeSpan.FromMilliseconds(40));
        viewModel.Mode = PackageWindowMode.Marketplace;
        viewModel.RegistryUrlText = "https://registry.example/";

        await viewModel.SearchMarketplaceCommand.ExecuteAsync(null);
        viewModel.SelectedMarketplaceSortOption = viewModel.MarketplaceSortOptions.Single(option => option.Sort == RegistrySearchSort.Stars);

        await WaitForConditionAsync(() => registryClient.SearchSorts.Count == 2);

        Assert.Collection(
            registryClient.SearchSorts,
            sort => Assert.Equal(RegistrySearchSort.Downloads, sort),
            sort => Assert.Equal(RegistrySearchSort.Stars, sort));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyLaunchRequestAsync_WhenPackageDetailsLink_SelectsExactMarketplacePackageWithoutInstalling(bool pastFirstPage)
    {
        const string id = "younics.ai.agent";
        var higherRanked = Enumerable.Range(0, pastFirstPage ? PackagesMarketplaceCatalog.PageSize : 1)
            .Select(index => CreateRegistryPackage($"{id}.extension{index}"));
        var registryClient = new FakeRegistryApiClient
        {
            SearchResults = query => query == id
                ? [.. higherRanked, CreateRegistryPackage(id)]
                : [],
            Overview = pastFirstPage ? (packageId, _, _, _) => Task.FromResult<RegistryPackageDetails?>(
                CreateRegistryPackageDetails(packageId, "1.0.0") with { DeviceCompatibility = new(null, "1.0.0") }) : null,
        };
        using var viewModel = CreateViewModel(
            new FakeRuntimeApiClient([]),
            _ => registryClient,
            TimeSpan.FromMilliseconds(40),
            marketplaceDetailSpinnerDelay: TimeSpan.FromMilliseconds(40));

        await viewModel.ApplyLaunchRequestAsync(new AppLaunchRequest(
            AppLaunchRequestKind.PackageDetails,
            PackageId: "younics.ai.agent",
            RegistryUrl: new Uri("https://registry.example/")));

        Assert.Equal(PackageWindowMode.Marketplace, viewModel.Mode);
        Assert.Equal("younics.ai.agent", viewModel.SearchText);
        Assert.Equal("younics.ai.agent", viewModel.SelectedMarketplacePackage?.PackageId);
        Assert.Collection(viewModel.Marketplace.Packages, package => Assert.Equal("younics.ai.agent", package.PackageId));
        Assert.True(viewModel.ShowMarketplaceInstallButton);
        Assert.Equal(pastFirstPage, viewModel.SelectedMarketplacePackage!.HasNoCompatibleVersion);
        Assert.Equal(!pastFirstPage, viewModel.CanInstallSelectedMarketplacePackage);
        Assert.Contains("Loaded younics.ai.agent", viewModel.Operations.StatusText, StringComparison.OrdinalIgnoreCase);
        Assert.Collection(registryClient.SearchQueries, query => Assert.Equal("younics.ai.agent", query));
        Assert.Equal(1, registryClient.OverviewCalls);
    }

    [Fact]
    public async Task InstallLink_ReviewsExactHistoricalVersionAndHub_AndRejectsMissingVersion()
    {
        const string package = "example.package";
        var origin = new Uri("https://registry.example/");
        var executor = new FakePackageOperationExecutor();
        var olderRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateRelease = new TaskCompletionSource<RegistryPackageVersionDetails?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new FakeRegistryApiClient
        {
            SearchResults = _ => [CreateRegistryPackage(package)],
            VersionDetails = (id, version, _) =>
            {
                if (version == "0.7.0")
                {
                    olderRequestStarted.SetResult();
                    return lateRelease.Task; // The Hub can respond after selection has changed.
                }
                return Task.FromResult<RegistryPackageVersionDetails?>(
                    version is "0.9.0" or "1.0.0" ? CreateRegistryPackageVersionDetails(id, version) : null);
            },
        };
        using var view = CreateViewModel(new FakeRuntimeApiClient([]), _ => registry, operationExecutor: executor);
        var request = new AppLaunchRequest(AppLaunchRequestKind.PackageInstall, PackageId: package, RegistryUrl: origin, PackageVersion: "0.8.0");
        await view.ApplyLaunchRequestAsync(request);
        Assert.Null(executor.MarketplaceInstallPackageId);
        await view.ApplyLaunchRequestAsync(request with { PackageVersion = "0.9.0" });
        Assert.Equal(package, executor.MarketplaceInstallPackageId);
        Assert.Equal("0.9.0", executor.MarketplaceInstallVersion);
        Assert.Equal(origin, executor.InstallOrigin);
        await view.ApplyLaunchRequestAsync(request with { PackageVersion = "1.0.0" });
        Assert.Equal("latest", executor.MarketplaceInstallTag);
        Assert.Null(executor.MarketplaceInstallVersion);
        Assert.Equal("1.0.0", executor.DisplayedVersion);
        using var installedView = CreateViewModel(new FakeRuntimeApiClient([CreateInstalledPackage(package, true, isRegistryManaged: true)]),
            _ => registry, operationExecutor: executor);
        await installedView.ApplyLaunchRequestAsync(request with { PackageVersion = "0.9.0" });
        Assert.True(installedView.CanUpdateSelectedMarketplacePackage);
        Assert.Equal("Downgrade", installedView.SelectedReleaseActionText);
        Assert.True(executor.AllowDowngrade);
        Assert.Null(executor.MarketplaceInstallTag);
        var superseded = installedView.ApplyLaunchRequestAsync(request with { PackageVersion = "0.7.0" });
        await olderRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(installedView.CanUpdateSelectedMarketplacePackage);
        await installedView.ApplyLaunchRequestAsync(request with { PackageVersion = "1.0.0" });
        lateRelease.SetResult(CreateRegistryPackageVersionDetails(package, "0.7.0"));
        await superseded;
        Assert.Equal("1.0.0", installedView.Marketplace.Release?.Version);
        Assert.True(installedView.ShowMarketplaceUninstallButton);
        Assert.False(installedView.ShowMarketplaceUpdateButton);
        Assert.False(installedView.ShowMarketplaceInstallButton);
        Assert.Equal("0.9.0", executor.DisplayedVersion); // Matching version and tracking: no operation.
    }

    [Fact]
    public async Task SearchText_WhenChangedBeforeThrottleElapsed_SearchesOnlyLatestText()
    {
        var registryClient = new FakeRegistryApiClient
        {
            SearchResults = _ => [CreateRegistryPackage("younics.ai.agent")],
        };
        using var viewModel = CreateViewModel(
            new FakeRuntimeApiClient([]),
            _ => registryClient,
            TimeSpan.FromMilliseconds(50)
        );
        viewModel.Mode = PackageWindowMode.Marketplace;
        viewModel.RegistryUrlText = "https://registry.example/";

        viewModel.SearchText = "a";
        viewModel.SearchText = "agent";

        await WaitForConditionAsync(() => registryClient.SearchQueries.Count == 1);

        Assert.Collection(registryClient.SearchQueries, query => Assert.Equal("agent", query));
    }

    [Fact]
    public async Task ClearSearchCommand_WhenMarketplaceMode_ClearsTextAndRefreshesResults()
    {
        var registryClient = new FakeRegistryApiClient
        {
            SearchResults = query =>
                query is null
                    ? [CreateRegistryPackage("sunder.package.tools")]
                    : [CreateRegistryPackage("younics.ai.agent")],
        };
        using var viewModel = CreateViewModel(
            new FakeRuntimeApiClient([]),
            _ => registryClient,
            TimeSpan.FromMilliseconds(40)
        );
        viewModel.Mode = PackageWindowMode.Marketplace;
        viewModel.RegistryUrlText = "https://registry.example/";
        viewModel.SearchText = "agent";
        await WaitForConditionAsync(() => registryClient.SearchQueries.Count == 1);

        viewModel.ClearSearchCommand.Execute(null);

        await WaitForConditionAsync(() => registryClient.SearchQueries.Count == 2);

        Assert.Equal(string.Empty, viewModel.SearchText);
        Assert.False(viewModel.HasSearchText);
        Assert.Collection(
            registryClient.SearchQueries,
            query => Assert.Equal("agent", query),
            Assert.Null
        );
        Assert.Collection(
            viewModel.Marketplace.Packages,
            package => Assert.Equal("sunder.package.tools", package.PackageId)
        );
    }

    [Fact]
    public async Task MarketplaceSelection_WhenEarlierDetailsCompleteLater_DoesNotOverwriteCurrentDetails()
    {
        var agentDetailsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agentDetailsCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAgentDetails = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registryClient = new FakeRegistryApiClient
        {
            SearchResults = _ =>
            [
                CreateRegistryPackage("younics.ai.agent", "9.0.0"),
                CreateRegistryPackage("sunder.package.tools", "2.0.0"),
            ],
            PackageDetails = async (packageId, cancellationToken) =>
            {
                if (string.Equals(packageId, "younics.ai.agent", StringComparison.OrdinalIgnoreCase))
                {
                    agentDetailsStarted.SetResult();
                    try
                    {
                        await releaseAgentDetails.Task.WaitAsync(cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        agentDetailsCancelled.SetResult();
                        throw;
                    }

                    return CreateRegistryPackageDetails(packageId, "9.0.0");
                }

                return CreateRegistryPackageDetails(packageId, "2.0.0");
            },
        };
        using var viewModel = CreateViewModel(
            new FakeRuntimeApiClient([]),
            _ => registryClient,
            TimeSpan.FromMilliseconds(40)
        );
        viewModel.RegistryUrlText = "https://registry.example/";

        var searchTask = viewModel.SearchMarketplaceCommand.ExecuteAsync(null);
        await agentDetailsStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await viewModel.Marketplace.Packages[1].SelectCommand.ExecuteAsync(null);
        await agentDetailsCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal("Sunder.package.tools", viewModel.SelectedPackageTitle);
        Assert.Collection(viewModel.Marketplace.Versions, version => Assert.Equal("2.0.0", version.Version));

        releaseAgentDetails.SetResult();
        await searchTask;

        Assert.Equal("Sunder.package.tools", viewModel.SelectedPackageTitle);
        Assert.Collection(viewModel.Marketplace.Versions, version => Assert.Equal("2.0.0", version.Version));
    }

    [Fact]
    public async Task MarketplaceSelection_WhenDetailsAreLoading_ClearsStaleDetailContent()
    {
        var toolsDetailsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseToolsDetails = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registryClient = new FakeRegistryApiClient
        {
            SearchResults = _ =>
            [
                CreateRegistryPackage("younics.ai.agent", "9.0.0"),
                CreateRegistryPackage("sunder.package.tools", "2.0.0"),
            ],
            PackageDetails = async (packageId, cancellationToken) =>
            {
                if (string.Equals(packageId, "sunder.package.tools", StringComparison.OrdinalIgnoreCase))
                {
                    toolsDetailsStarted.SetResult();
                    await releaseToolsDetails.Task.WaitAsync(cancellationToken);
                }

                return CreateRegistryPackageDetails(packageId, packageId.EndsWith("tools", StringComparison.OrdinalIgnoreCase) ? "2.0.0" : "9.0.0");
            },
        };
        using var viewModel = CreateViewModel(
            new FakeRuntimeApiClient([]),
            _ => registryClient,
            TimeSpan.FromMilliseconds(40));
        viewModel.RegistryUrlText = "https://registry.example/";
        await viewModel.SearchMarketplaceCommand.ExecuteAsync(null);
        Assert.True(viewModel.MarketplacePackageDetailsLoaded);
        Assert.Collection(viewModel.Marketplace.Versions, version => Assert.Equal("9.0.0", version.Version));

        var selectTask = viewModel.Marketplace.Packages[1].SelectCommand.ExecuteAsync(null);
        await toolsDetailsStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(viewModel.IsMarketplacePackageDetailsLoading);
        Assert.False(viewModel.MarketplacePackageDetailsLoaded);
        Assert.False(viewModel.ShowMarketplacePackageDetailsLoading);
        Assert.False(viewModel.ShowMarketplacePackageDetailsContent);
        Assert.Equal(string.Empty, viewModel.SelectedPackageSummary);
        Assert.Empty(viewModel.Marketplace.Versions);
        Assert.False(viewModel.ShowNoMarketplaceVersions);
        Assert.False(viewModel.CanInstallSelectedMarketplacePackage);

        await WaitForConditionAsync(() => viewModel.ShowMarketplacePackageDetailsLoading);

        releaseToolsDetails.SetResult();
        await selectTask;

        Assert.False(viewModel.IsMarketplacePackageDetailsLoading);
        Assert.True(viewModel.MarketplacePackageDetailsLoaded);
        Assert.True(viewModel.ShowMarketplacePackageDetailsContent);
        Assert.Collection(viewModel.Marketplace.Versions, version => Assert.Equal("2.0.0", version.Version));
    }

    [Fact]
    public async Task MarketplaceSelection_WhenDetailsLoadBeforeDelay_DoesNotShowLoadingSpinner()
    {
        var registryClient = new FakeRegistryApiClient
        {
            SearchResults = _ => [CreateRegistryPackage("younics.ai.agent")],
        };
        using var viewModel = CreateViewModel(
            new FakeRuntimeApiClient([]),
            _ => registryClient,
            TimeSpan.FromMilliseconds(40),
            marketplaceDetailSpinnerDelay: TimeSpan.FromMilliseconds(40));
        viewModel.RegistryUrlText = "https://registry.example/";

        await viewModel.SearchMarketplaceCommand.ExecuteAsync(null);
        await Task.Delay(80);

        Assert.True(viewModel.MarketplacePackageDetailsLoaded);
        Assert.False(viewModel.IsMarketplacePackageDetailsLoading);
        Assert.False(viewModel.ShowMarketplacePackageDetailsLoading);
    }

    [Fact]
    public async Task MarketplaceVersionSelection_LoadsDeclaredPublicInformation()
    {
        var registryClient = new FakeRegistryApiClient
        {
            SearchResults = _ => [CreateRegistryPackage("younics.ai.agent")],
            VersionDetails = (packageId, version, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult<RegistryPackageVersionDetails?>(CreateRegistryPackageVersionDetails(
                    packageId,
                    version,
                    [
                        new RegistryPackageContractUse(
                            SunderPackageFormat.AppHostRole,
                            "dev.sunder.execution",
                            "1.7.3",
                            new string('e', 64),
                            Required: true,
                            Actions: ["invoke", "discover"]),
                    ], targets: [new("app", AppPackageTargetEnvironment.CurrentRid, "avalonia", "lib/App.dll", "net11.0", "1.1.0", [])]));
            },
        };
        using var viewModel = CreateViewModel(
            new FakeRuntimeApiClient([]),
            _ => registryClient,
            TimeSpan.FromMilliseconds(40));
        viewModel.RegistryUrlText = "https://registry.example/";

        await viewModel.SearchMarketplaceCommand.ExecuteAsync(null);
        await WaitForConditionAsync(() => viewModel.Information.ServiceAccess.Count == 1);

        var access = Assert.Single(viewModel.Information.ServiceAccess);
        Assert.Equal("Desktop UI", access.Scope);
        Assert.Equal("dev.sunder.execution", access.ContractId);
        Assert.Equal("1.7.3", access.Version);
        Assert.Equal("Find services · Call services", access.Actions);
    }

    [Fact]
    public async Task MarketplaceDeviceCompatibility_DefaultFollowsLatestAndExplicitFallbackPinsTheReviewedVersion()
    {
        const string id = "example.worker";
        var executor = new FakePackageOperationExecutor();
        var now = DateTimeOffset.UtcNow;
        var compatibility = new RegistryPackageDeviceCompatibility("1.0.0", "2.0.0");
        var registry = new FakeRegistryApiClient
        {
            SearchResults = _ => [CreateRegistryPackage(id, "2.0.0") with { DeviceCompatibility = compatibility }],
            Overview = (_, version, rid, _) => Task.FromResult<RegistryPackageDetails?>(CreateRegistryPackageDetails(id, "2.0.0") with
            {
                DeviceCompatibility = compatibility,
                Versions = [new("2.0.0", false, null, now) { DeviceCompatibility = new(false, "Requires Worker V1.") },
                    new("1.0.0", false, null, now) { DeviceCompatibility = new(true) }],
                SelectedRelease = RegistryPackageDeviceRelease.From(CreateRegistryPackageVersionDetails(id, version ?? "1.0.0"), rid),
            }),
        };
        using var view = CreateViewModel(new FakeRuntimeApiClient([]), _ => registry, operationExecutor: executor);
        view.RegistryUrlText = registry.RegistryUrl.AbsoluteUri;
        await view.SearchMarketplaceCommand.ExecuteAsync(null);
        Assert.False(view.SelectedMarketplacePackage!.HasNoCompatibleVersion);
        Assert.Equal("1.0.0", view.SelectedMarketplacePackage.RowStatus);
        Assert.False(view.SelectedMarketplaceVersion!.IsLatest);
        Assert.Null(view.SelectedMarketplaceVersion.CompatibilityNote);
        await view.InstallSelectedMarketplacePackageCommand.ExecuteAsync(null);
        Assert.Null(executor.MarketplaceInstallVersion);
        Assert.Equal("latest", executor.MarketplaceInstallTag);
        Assert.Equal("1.0.0", executor.DisplayedVersion);

        var tagged = view.Marketplace.Versions.Single(row => row.IsLatest);
        compatibility = compatibility with { LatestTagVersion = null };
        view.SelectedMarketplaceVersion = tagged;
        Assert.Same(tagged, view.SelectedMarketplaceVersion);
        Assert.False(tagged.IsLatest);
        Assert.Equal("Requires Worker V1.", tagged.CompatibilityNote);
        Assert.False(view.InstallSelectedMarketplacePackageCommand.CanExecute(null));
        Assert.False(view.UpdateSelectedMarketplacePackageCommand.CanExecute(null));
        Assert.Equal("2.0.0", view.Marketplace.Release?.Version);
        Assert.Equal(2, registry.OverviewCalls);
        view.SelectedMarketplaceVersion = view.Marketplace.Versions.Single(row => row.Version == "1.0.0");
        Assert.DoesNotContain(view.Marketplace.Versions, row => row.IsLatest);
        Assert.True(view.CanInstallSelectedMarketplacePackage);
        await view.InstallSelectedMarketplacePackageCommand.ExecuteAsync(null);
        Assert.Equal("1.0.0", executor.MarketplaceInstallVersion);
        Assert.Null(executor.MarketplaceInstallTag);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task MarketplaceWithoutAConfirmedCompatibleVersion_ShowsHistoryWithoutEnablingInstall(bool assessed, bool hasOverview)
    {
        const string id = "example.history";
        var device = assessed ? new RegistryPackageDeviceCompatibility(null, "2.0.0") : null;
        var registry = new FakeRegistryApiClient
        {
            SearchResults = _ => [CreateRegistryPackage(id, "2.0.0") with { DeviceCompatibility = device }],
            PackageDetails = (_, _) => Task.FromResult<RegistryPackageDetails?>(CreateRegistryPackageDetails(id, "2.0.0")),
            Overview = (_, _, rid, _) => Task.FromResult<RegistryPackageDetails?>(!hasOverview ? null : CreateRegistryPackageDetails(id, "2.0.0") with
            {
                DeviceCompatibility = device,
                Versions = [new("2.0.0", false, null, DateTimeOffset.UtcNow) { DeviceCompatibility = assessed ? new(false, "Requires Worker V1.") : null }],
                SelectedRelease = assessed ? null : RegistryPackageDeviceRelease.From(CreateRegistryPackageVersionDetails(id, "2.0.0"), rid),
            }),
            VersionDetails = (_, _, _) => throw new InvalidOperationException("Incompatible history must not trigger an exact download lookup."),
        };
        using var view = CreateViewModel(new FakeRuntimeApiClient([]), _ => registry);
        view.RegistryUrlText = registry.RegistryUrl.AbsoluteUri;
        await view.SearchMarketplaceCommand.ExecuteAsync(null);
        Assert.True(view.ShowMarketplacePackageDetailsContent);
        Assert.False(view.HasMarketplacePackageDetailsError);
        Assert.Equal(assessed, view.SelectedMarketplacePackage!.HasNoCompatibleVersion);
        Assert.False(view.CanInstallSelectedMarketplacePackage);
        view.SelectedMarketplaceVersion = Assert.Single(view.Marketplace.Versions);
        Assert.NotEmpty(view.SelectedMarketplaceVersion.CompatibilityNote!);
        Assert.False(view.CanInstallSelectedMarketplacePackage);
    }

    [Fact]
    public async Task MarketplaceVersionSelection_UsesOneDeviceOverviewAndDefersHostReadinessUntilReview()
    {
        var rid = AppPackageTargetEnvironment.CurrentRid;
        var requirement = new RegistryExecutionRuntimeRequirement(
            "sunder.runtime.dotnet",
            ">=11.0.0 <12.0.0",
            "sunder.dotnet-worker-module.v1");
        var registryClient = new FakeRegistryApiClient
        {
            SearchResults = _ => [CreateRegistryPackage("younics.ai.agent") with { DeviceCompatibility = new("1.0.0", "1.0.0") }],
            Overview = (packageId, version, device, _) => Task.FromResult<RegistryPackageDetails?>(
                CreateRegistryPackageDetails(packageId, "1.0.0") with {
                    DeviceCompatibility = new("1.0.0", "1.0.0"),
                    Versions = [new("2.0.0", false, null, DateTimeOffset.UtcNow)],
                    SelectedRelease = RegistryPackageDeviceRelease.From(CreateRegistryPackageVersionDetails(
                    packageId, version ?? "1.0.0",
                    targets: [new RegistryPackageTarget(
                        SunderPackageFormat.RuntimeHostRole,
                        rid,
                        SunderPackageFormat.WorkerTargetKind,
                        "lib/Agent.dll",
                        "net11.0",
                        "1.1.0",
                        ["execution-runtime.v1", "rpc.v1", "worker-protocol.v2"],
                        ExecutionRuntime: requirement)]) with
                    {
                        ManifestFormatVersion = 3,
                        Information = new(new string('a', 64), [new("runtime", rid, "core.v1"),
                            new("ui", "browser-wasm", "views.v1"), new("ui", "browser-wasm", "settings.v1")], [], [], []),
                    }, device) }),
            VersionDetails = (_, _, _) => throw new InvalidOperationException("An overview already contains the selected release."),
        };
        var runtimeArtifact = CreateResolvedRuntimeArtifact(rid, RuntimeExecutionRuntimeSupportState.Supported);
        var runtimeClient = new FakeRuntimeApiClient([])
        {
            RegistryPlanResult = CreateRuntimePlan(requirement, runtimeArtifact),
            ExecutionRuntimes = [CreateInstalledRuntime(runtimeArtifact)],
        };
        using var viewModel = CreateViewModel(
            runtimeClient,
            _ => registryClient,
            TimeSpan.FromMilliseconds(40));
        viewModel.RegistryUrlText = "https://registry.example/";

        await viewModel.SearchMarketplaceCommand.ExecuteAsync(null);
        Assert.Equal(rid, viewModel.Marketplace.Release!.Rid);
        Assert.Equal("1.0.0", viewModel.SelectedMarketplaceVersion!.Version);
        Assert.Equal(["2.0.0", "1.0.0"], viewModel.Marketplace.Versions.Select(item => item.Version));
        Assert.Equal(requirement, Assert.Single(viewModel.Marketplace.Release.RuntimeRequirements));
        Assert.True(viewModel.Marketplace.Release.Information!.HasPortableUi);
        Assert.Equal("Background worker + Desktop and Browser UI", viewModel.Platforms.DeviceComponents);
        Assert.Contains(viewModel.Information.Features, feature =>
            feature.Identifiers == "settings.v1" && feature.Scope.Contains("Desktop and Browser UI", StringComparison.Ordinal));
        await viewModel.SearchMarketplaceCommand.ExecuteAsync(null);
        await viewModel.InitializeAsync();
        Assert.Equal(1, registryClient.OverviewCalls);
        Assert.Equal(0, runtimeClient.PlanCalls);
        Assert.True(viewModel.CanInstallSelectedMarketplacePackage);
        var review = new PackageCapabilityConsentViewModel(RegistryPackageChangePreflight.Create(runtimeClient.RegistryPlanResult!, []));
        Assert.Equal("8 MB", review.PackageDownloadText);
        Assert.Equal("0 bytes", review.SharedRuntimeDownloadText);
        Assert.Contains("Already installed", Assert.Single(review.ExecutionRuntimes).DownloadText, StringComparison.Ordinal);
        Assert.Contains(runtimeArtifact.Identity.VendorChecksumDigest, review.ReviewDetails, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MarketplaceVersionAccess_WhileLoadingOrUnavailable_DisablesInstallWithoutClaimingNoAccess()
    {
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registryClient = new FakeRegistryApiClient
        {
            SearchResults = _ => [CreateRegistryPackage("younics.ai.agent")],
            VersionDetails = async (packageId, version, cancellationToken) =>
            {
                requestStarted.TrySetResult();
                await releaseRequest.Task.WaitAsync(cancellationToken);
                return null;
            },
        };
        using var viewModel = CreateViewModel(
            new FakeRuntimeApiClient([]),
            _ => registryClient,
            TimeSpan.FromMilliseconds(40));
        viewModel.RegistryUrlText = "https://registry.example/";

        var search = viewModel.SearchMarketplaceCommand.ExecuteAsync(null);
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(viewModel.Marketplace.VersionDetailsLoaded);
        Assert.False(viewModel.Information.IsLoaded);
        Assert.False(viewModel.CanInstallSelectedMarketplacePackage);
        Assert.Contains("Loading", viewModel.Information.Status, StringComparison.Ordinal);

        releaseRequest.SetResult();
        await search;
        Assert.True(viewModel.HasMarketplacePackageDetailsError);

        Assert.False(viewModel.Marketplace.VersionDetailsLoaded);
        Assert.False(viewModel.Information.HasNoPublicBindings);
        Assert.False(viewModel.CanInstallSelectedMarketplacePackage);
        Assert.Contains("unavailable", viewModel.Information.Status, StringComparison.Ordinal);
        Assert.Null(viewModel.Platforms.SupportsCurrentPlatform);
    }

    [Fact]
    public async Task MarketplaceVersionSwitch_ClearsPlatformsAndBlocksAnUnsupportedUiOnlyVersion()
    {
        var rid = AppPackageTargetEnvironment.CurrentRid;
        var alternate = SunderPackageFormat.SupportedRuntimeIdentifiers.First(value => value != rid);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new FakeRegistryApiClient
        {
            SearchResults = _ => [CreateRegistryPackage("test.platforms")],
            PackageDetails = (id, _) => Task.FromResult<RegistryPackageDetails?>(CreateRegistryPackageDetails(id, "1.0.0") with
            { Versions = [new("1.0.0", false, null, DateTimeOffset.UtcNow), new("2.0.0", false, null, DateTimeOffset.UtcNow)] }),
            VersionDetails = async (id, version, token) =>
            {
                if (version == "2.0.0") await release.Task.WaitAsync(token);
                return CreateRegistryPackageVersionDetails(id, version,
                    targets: [new("app", version == "1.0.0" ? rid : alternate, "avalonia", "lib/App.dll", "net11.0", "1.1.0", [])]);
            },
        };
        using var view = CreateViewModel(new FakeRuntimeApiClient([]), _ => registry, TimeSpan.FromMilliseconds(40));
        view.RegistryUrlText = "https://registry.example/";
        await view.SearchMarketplaceCommand.ExecuteAsync(null);
        Assert.True(view.Marketplace.VersionDetailsLoaded);
        Assert.True(view.CanInstallSelectedMarketplacePackage);
        Assert.True(view.Platforms.SupportsCurrentPlatform);

        view.SelectedMarketplaceVersion = view.Marketplace.Versions.Single(version => version.Version == "2.0.0");
        Assert.Null(view.Platforms.SupportsCurrentPlatform);
        Assert.False(view.CanInstallSelectedMarketplacePackage);
        release.SetResult();
        await WaitForConditionAsync(() => view.Marketplace.VersionDetailsLoaded);
        Assert.True(view.Platforms.IsUnsupported);
        Assert.Equal("For version 2.0.0", view.Platforms.VersionText);
        Assert.False(view.CanInstallSelectedMarketplacePackage);
    }

    [Fact]
    public async Task YankedOnlyOverviewHasNoInstallableReleaseEvenWhenTheRequestedReleaseIsReturned()
    {
        const string id = "test.yanked";
        var executor = new FakePackageOperationExecutor();
        var registry = new FakeRegistryApiClient
        {
            SearchResults = _ => [CreateRegistryPackage(id)],
            PackageDetails = (package, _) => Task.FromResult<RegistryPackageDetails?>(CreateRegistryPackageDetails(package, "1.0.0") with
                { Versions = [new("0.9.0", true, null, DateTimeOffset.UtcNow)] }),
            VersionDetails = (package, version, _) => Task.FromResult<RegistryPackageVersionDetails?>(
                CreateRegistryPackageVersionDetails(package, version) with { IsYanked = true }),
        };
        using var view = CreateViewModel(new FakeRuntimeApiClient([]), _ => registry, operationExecutor: executor);
        await view.ApplyLaunchRequestAsync(new(AppLaunchRequestKind.PackageInstall, PackageId: id,
            RegistryUrl: registry.RegistryUrl, PackageVersion: "1.0.0"));
        Assert.Empty(view.Marketplace.Versions);
        Assert.Null(view.SelectedMarketplaceVersion);
        Assert.False(view.CanInstallSelectedMarketplacePackage);
        Assert.Null(executor.MarketplaceInstallPackageId);
    }

    [Fact]
    public async Task MarketplaceCompatibility_PreservesTheAffectedDependencyConflictMessage()
    {
        const string message = "Package 'test.dependency' 1.0.0 does not provide required exact target 'runtime/osx-arm64'.";
        var runtime = new FakeRuntimeApiClient([])
        {
            RegistryPlanResult = new(false, [], [], [], [new("test.dependency", null, ">=1.0.0", "test.root",
                RegistryV1ErrorCodes.PackageTargetUnavailable, message)], []),
        };
        var registry = new FakeRegistryApiClient { SearchResults = _ => [CreateRegistryPackage("test.root")] };
        using var view = CreateViewModel(runtime, _ => registry, TimeSpan.FromMilliseconds(40));
        view.RegistryUrlText = "https://registry.example/";
        await view.SearchMarketplaceCommand.ExecuteAsync(null);
        Assert.True(view.CanInstallSelectedMarketplacePackage);
        Assert.Equal(0, runtime.PlanCalls);
        using var service = new RegistryPackageInstallService();
        var result = await service.InstallPackageAsync("test.root", "1.0.0", null, false, false, registry, runtime);
        Assert.False(result.Success);
        Assert.Equal(message, result.Message);
    }

    [Fact]
    public async Task MarketplaceMissingRuntimeKeepsInstallEntryPointAvailableForPrerequisiteConsent()
    {
        var rid = AppPackageTargetEnvironment.CurrentRid;
        var requirement = new RegistryExecutionRuntimeRequirement("sunder.runtime.dotnet", ">=11.0.0 <12.0.0", "sunder.dotnet-worker-module.v1");
        var artifact = CreateResolvedRuntimeArtifact(rid, RuntimeExecutionRuntimeSupportState.Supported);
        var installation = new RuntimeExecutionRuntimeInstallPlan(true, null, "Install runtime first", TestSupport.RuntimeManagementTestClient.Plan(),
            new(new(requirement.RuntimeId, requirement.VersionRange, requirement.ModuleAbi), artifact,
                new('f', 64), DateTimeOffset.UtcNow.AddMinutes(5), false, artifact.Distribution.DownloadSize), true);
        var plan = CreateRuntimePlan(requirement, artifact) with
        {
            Success = false,
            RuntimePrerequisites = new(true, false, "execution-runtime.missing", "Runtime required", new('a', 64), rid,
                [new(new("younics.ai.agent", "1.0.0", new('a', 64), "runtime", rid), new('a', 64),
                    new(requirement.RuntimeId, requirement.VersionRange, requirement.ModuleAbi), false, "execution-runtime.missing", null, installation)], []),
        };
        var registry = new FakeRegistryApiClient
        {
            SearchResults = _ => [CreateRegistryPackage("younics.ai.agent")],
            VersionDetails = (id, version, _) => Task.FromResult<RegistryPackageVersionDetails?>(CreateRegistryPackageVersionDetails(id, version,
                targets: [new("runtime", rid, "worker", "lib/Agent.dll", "net11.0", "1.1.0", [], ExecutionRuntime: requirement)])),
        };
        using var viewModel = CreateViewModel(new FakeRuntimeApiClient([]) { RegistryPlanResult = plan }, _ => registry, TimeSpan.FromMilliseconds(40));
        viewModel.RegistryUrlText = "https://registry.example/";
        await viewModel.SearchMarketplaceCommand.ExecuteAsync(null);
        Assert.True(viewModel.CanInstallSelectedMarketplacePackage);
        var review = new PackageCapabilityConsentViewModel(RegistryPackageChangePreflight.Create(plan, []));
        Assert.Contains("install first", review.SharedRuntimeReuseText);
        Assert.Contains("download", Assert.Single(review.ExecutionRuntimes).DownloadText);
    }

    [Fact]
    public void MarketplaceInstallReviewHidesRoutineNoticesAndKeepsWarnings()
    {
        const string packageId = "test.root";
        const string origin = "https://hub.sunderapp.io/";
        const string additionalOrigin = "https://downloads.example/";
        const string warning = "The selected package is deprecated.";
        const string disableImpact = "test.root: disable test.dependent 1.0.0.";
        const string trackingImpact = "test.root: change tracking from pin to 1.0.0 to follow latest.";
        const string catalogWarning = "Platform catalog sunder.core 1.1.0. A required platform contract is missing.";
        var additionalDownload = $"Allow package downloads from {additionalOrigin}.";
        RuntimeRegistryReviewImpact[] routineImpacts =
        [
            new(packageId, $"{packageId}: follow latest at {origin}", new('a', 64)),
            new("sunder.core", "Platform catalog sunder.core 1.1.0.", new('b', 64)),
            new(origin, $"Allow package downloads from {origin}.", new('c', 64)),
        ];
        var queueReview = new RuntimeRegistryQueueReview(
            [new(packageId, origin, Requested: true, Enabled: true, AcquisitionFingerprint: new('d', 64))],
            routineImpacts);
        var plan = new RuntimeRegistryResolveInstallPlanResponse(true,
            [new(packageId, null, "2.0.0", new('e', 64), RegistryPackageActionKinds.PackageInstall, null, [], [], [])],
            [], [], [], [origin]) { QueueReview = queueReview };
        RuntimeRegistryPackagePlanExpectation[] sources = [new(origin, false, new('f', 64))];

        var review = new PackageCapabilityConsentViewModel(RegistryPackageChangePreflight.Create(plan, [], sources));

        Assert.False(review.HasWarnings);
        Assert.Equal(origin, Assert.Single(review.RegistryPlans).RegistryOrigin);

        var planWithWarnings = plan with
        {
            Warnings = [warning],
            TrustedArtifactOrigins = [origin, additionalOrigin],
            QueueReview = queueReview with
            {
                Impacts =
                [
                    .. routineImpacts,
                    new(packageId, disableImpact, new('1', 64)),
                    new(packageId, trackingImpact, new('2', 64)),
                    new(origin, additionalDownload, new('3', 64)),
                    new("sunder.core", catalogWarning, new('4', 64)),
                ],
            },
        };
        var reviewWithWarnings = new PackageCapabilityConsentViewModel(
            RegistryPackageChangePreflight.Create(planWithWarnings, [], sources));

        Assert.Equal([warning, disableImpact, trackingImpact, additionalDownload, catalogWarning], reviewWithWarnings.Warnings);

        var noDisplayedRegistry = new PackageCapabilityConsentViewModel(RegistryPackageChangePreflight.Create(plan, []));
        Assert.Equal([routineImpacts[0].Description, routineImpacts[2].Description], noDisplayedRegistry.Warnings);
    }

    [Fact]
    public async Task MarketplaceSelection_WhenDetailsContainProfile_PopulatesProfileSections()
    {
        var profile = new RegistryPackageProfile(
            "younics.ai.agent",
            "Detailed local agent package.",
            "# AI Agent",
            "https://example.test/agent",
            "https://example.test/source",
            "https://example.test/issues",
            " MIT ",
            ["agent", " local ", "agent", ""],
            [],
            DateTimeOffset.UtcNow);
        var registryClient = new FakeRegistryApiClient
        {
            SearchResults = _ => [CreateRegistryPackage("younics.ai.agent")],
            PackageDetails = (packageId, _) => Task.FromResult<RegistryPackageDetails?>(
                CreateRegistryPackageDetails(packageId, "1.0.0", profile)),
        };
        using var viewModel = CreateViewModel(
            new FakeRuntimeApiClient([]),
            _ => registryClient,
            TimeSpan.FromMilliseconds(40));
        viewModel.RegistryUrlText = "https://registry.example/";

        await viewModel.SearchMarketplaceCommand.ExecuteAsync(null);

        Assert.Equal("Detailed local agent package.", viewModel.SelectedPackageSummary);
        Assert.True(viewModel.HasMarketplaceReadme);
        Assert.True(viewModel.HasMarketplaceProfile);
        Assert.False(viewModel.HasMarketplaceProfileMedia);
        Assert.Collection(
            viewModel.Marketplace.ProfileLinks,
            link =>
            {
                Assert.Equal("Website", link.Label);
                Assert.Equal(new Uri("https://example.test/agent"), link.NavigateUri);
            },
            link =>
            {
                Assert.Equal("Source", link.Label);
                Assert.Equal(new Uri("https://example.test/source"), link.NavigateUri);
            },
            link =>
            {
                Assert.Equal("Issues", link.Label);
                Assert.Equal(new Uri("https://example.test/issues"), link.NavigateUri);
            });
        Assert.Collection(
            viewModel.Marketplace.ProfileMetadata,
            item =>
            {
                Assert.Equal("License", item.Label);
                Assert.Equal("MIT", item.Value);
            });
        Assert.Collection(
            viewModel.Marketplace.ProfileTags,
            tag => Assert.Equal("agent", tag),
            tag => Assert.Equal("local", tag));
    }

    [Fact]
    public async Task MarketplacePackage_CanToggleStar()
    {
        var registryClient = new FakeRegistryApiClient
        {
            SearchResults = _ => [CreateRegistryPackage("younics.ai.agent")],
            PackageDetails = (packageId, _) => Task.FromResult<RegistryPackageDetails?>(new RegistryPackageDetails(
                packageId,
                ToDisplayName(packageId),
                null,
                "1.0.0",
                null,
                [new RegistryPackageVersionSummary("1.0.0", false, null, DateTimeOffset.UtcNow)],
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                Stats: new RegistryPackageStats(4, 0, 0, [], Stars: 1, IsStarred: false))),
            StarPackageResponse = new RegistryPackageStarResponse(true, "Starred package.", new RegistryPackageStats(4, 0, 0, [], Stars: 2, IsStarred: true), []),
        };
        var runtimeClient = new FakeRuntimeApiClient([]);
        using var viewModel = CreateViewModel(
            runtimeClient,
            _ => registryClient,
            TimeSpan.FromMilliseconds(40),
            registryUrl => new object());
        viewModel.RegistryUrlText = "https://registry.example/";

        await viewModel.SearchMarketplaceCommand.ExecuteAsync(null);
        await viewModel.ToggleSelectedMarketplacePackageStarCommand.ExecuteAsync(null);

        Assert.Equal("Starred package.", viewModel.Operations.StatusText);
        Assert.Equal(4, viewModel.SelectedMarketplacePackage!.Stats!.TotalDownloads);
        Assert.Equal(2, viewModel.SelectedMarketplacePackage.Stats.Stars);
        Assert.Equal("Unstar package", viewModel.MarketplacePackageStarActionText);
        Assert.True(viewModel.SelectedMarketplacePackageIsStarred);
        Assert.Equal("younics.ai.agent", runtimeClient.LastRegistryStarRequest?.ResourceId);
    }

    [Fact]
    public async Task InstallSelectedMarketplacePackageCommand_InstallsSelectedVersion()
    {
        var registryClient = new FakeRegistryApiClient
        {
            SearchResults = _ => [CreateRegistryPackage("younics.ai.agent", "2.0.0")],
            PackageDetails = (packageId, _) => Task.FromResult<RegistryPackageDetails?>(new RegistryPackageDetails(
                packageId,
                ToDisplayName(packageId),
                null,
                "2.0.0",
                null,
                [
                    new RegistryPackageVersionSummary("2.0.0", false, null, DateTimeOffset.UtcNow),
                     new RegistryPackageVersionSummary("1.5.0", false, null, DateTimeOffset.UtcNow.AddDays(-1)),
                     new RegistryPackageVersionSummary("1.6.0", true, null, DateTimeOffset.UtcNow.AddDays(-1)),
                ],
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                Profile: null)),
            InstallPlan = new RegistryResolveInstallPlanResponse(
                true,
                [CreatePlanItem("younics.ai.agent", "1.5.0")],
                [],
                [],
                [],
                []),
        };
        var runtimeClient = new FakeRuntimeApiClient([]);
        var operationExecutor = new FakePackageOperationExecutor();
        using var viewModel = CreateViewModel(
            runtimeClient,
            _ => registryClient,
            TimeSpan.FromMilliseconds(40),
            operationExecutor: operationExecutor);
        viewModel.RegistryUrlText = "https://registry.example/";

        await viewModel.SearchMarketplaceCommand.ExecuteAsync(null);
        await viewModel.InstallSelectedMarketplacePackageCommand.ExecuteAsync(null);
        Assert.Equal("latest", operationExecutor.MarketplaceInstallTag);
        Assert.Null(operationExecutor.MarketplaceInstallVersion);
        viewModel.Marketplace.Versions.Single(version => version.Version == "1.5.0").SelectCommand.Execute(null);
        await viewModel.InstallSelectedMarketplacePackageCommand.ExecuteAsync(null);

        Assert.Equal("younics.ai.agent", operationExecutor.MarketplaceInstallPackageId);
        Assert.Equal("1.5.0", operationExecutor.MarketplaceInstallVersion);
        Assert.Null(operationExecutor.MarketplaceInstallTag);
        Assert.DoesNotContain(viewModel.Marketplace.Versions, row => row.Version == "1.6.0");
        viewModel.Marketplace.Versions.Single(row => row.Version == "2.0.0").SelectCommand.Execute(null);
        await viewModel.InstallSelectedMarketplacePackageCommand.ExecuteAsync(null);
        Assert.Equal("latest", operationExecutor.MarketplaceInstallTag);
        Assert.Null(operationExecutor.MarketplaceInstallVersion);
    }

    [Fact]
    public async Task SearchText_WhenSwitchingModes_RestoresModeSpecificSearch()
    {
        var registryClient = new FakeRegistryApiClient
        {
            SearchResults = _ => [CreateRegistryPackage("sunder.package.tools")],
        };
        using var viewModel = CreateViewModel(
            new FakeRuntimeApiClient(
            [
                CreateInstalledPackage("younics.ai.agent", isEnabled: true),
                CreateInstalledPackage("sunder.package.tools", isEnabled: true),
            ]),
            _ => registryClient,
            TimeSpan.FromMilliseconds(40)
        );
        viewModel.RegistryUrlText = "https://registry.example/";
        await viewModel.InitializeAsync();
        viewModel.SearchText = "agent";
        Assert.Collection(viewModel.Installed.Packages, package => Assert.Equal("younics.ai.agent", package.PackageId));

        await viewModel.ShowMarketplaceCommand.ExecuteAsync(null);

        Assert.Equal(string.Empty, viewModel.SearchText);
        viewModel.SearchText = "tools";
        await WaitForConditionAsync(() => registryClient.SearchQueries.Count > 0);

        await viewModel.ShowInstalledCommand.ExecuteAsync(null);

        Assert.Equal("agent", viewModel.SearchText);
        Assert.Collection(viewModel.Installed.Packages, package => Assert.Equal("younics.ai.agent", package.PackageId));
    }

    [Fact]
    public async Task PackageOperationCompletion_RebuildsInstalledPackagesWhileMarketplaceTabIsActive()
    {
        var registryClient = new FakeRegistryApiClient
        {
            SearchResults = _ => [CreateRegistryPackage("younics.ai.agent")],
        };
        var runtimeClient = new FakeRuntimeApiClient([CreateInstalledPackage("sunder.package.tools", isEnabled: true)]);
        using var viewModel = new PackagesWindowViewModel(
            runtimeClient,
            new FakePackageArchivePicker(),
            new FakePackageOperationExecutor(),
            registryClientFactory: _ => registryClient,
            marketplaceSearchThrottleDelay: TimeSpan.FromMilliseconds(40))
        {
            RegistryUrlText = "https://registry.example/",
        };

        await viewModel.InitializeAsync();
        Assert.Equal(PackageWindowMode.Marketplace, viewModel.Mode);
        Assert.DoesNotContain(viewModel.Installed.Packages, package => package.PackageId == "younics.ai.agent");
        runtimeClient.AddInstalledPackage(CreateInstalledPackage("younics.ai.agent", isEnabled: true));

        await InvokeRefreshAfterPackageOperationAsync(
            viewModel,
            new PackageOperationMetadata("younics.ai.agent", PackageOperationKind.InstallMarketplace, "AI Agent"));

        Assert.Equal(PackageWindowMode.Marketplace, viewModel.Mode);
        Assert.Contains(viewModel.Installed.Packages, package => package.PackageId == "younics.ai.agent");
    }

    private static async Task InvokeRefreshAfterPackageOperationAsync(
        PackagesWindowViewModel viewModel,
        PackageOperationMetadata metadata)
    {
        var method = typeof(PackagesWindowViewModel).GetMethod(
            "RefreshAfterPackageOperationAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(method);
        var snapshot = new BackgroundTaskSnapshot(
            Guid.NewGuid(),
            "Install AI Agent",
            PackageOperationService.PackageStoreGroupKey,
            BackgroundTaskIndicator.Packages,
            BackgroundTaskConcurrencyMode.SequentialWithinGroup,
            BackgroundTaskState.Completed,
            "Completed",
            100,
            true,
            metadata.ToMetadata(),
            null,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        await (Task)method.Invoke(viewModel, [snapshot])!;
    }

    private static PackagesWindowViewModel CreateViewModel(
        FakeRuntimeApiClient runtimeClient,
        Func<Uri, IRegistryPackageBrowseClient>? registryClientFactory = null,
        TimeSpan? marketplaceSearchThrottleDelay = null,
        Func<Uri, object?>? tokenProvider = null,
        TimeSpan? marketplaceDetailSpinnerDelay = null,
        IPackageOperationExecutor? operationExecutor = null,
        Func<PackageExecutionRuntimeStatusViewModel, RuntimeExecutionRuntimeImpact, CancellationToken, Task<bool>>? confirmSharedRuntimeRepair = null,
        PackageUpdateStartupCheckService? updateChecks = null
    )
    {
        var viewModel = new PackagesWindowViewModel(
            runtimeClient,
            new FakePackageArchivePicker(),
            operationExecutor ?? new FakePackageOperationExecutor(),
            registryClientFactory: registryClientFactory,
            marketplaceSearchThrottleDelay: marketplaceSearchThrottleDelay,
            marketplaceDetailSpinnerDelay: marketplaceDetailSpinnerDelay,
            confirmSharedRuntimeRepair: confirmSharedRuntimeRepair, updateChecks: updateChecks
        )
        {
            Mode = PackageWindowMode.Installed,
            RegistryUrlText = string.Empty,
        };

        return viewModel;
    }

    private static NotificationCenterService CreateNotificationCenter() =>
        new(Path.Combine(CreateTempDirectory(), "notifications.json"));

    private static InstalledPackageDescriptor CreateInstalledPackage(
        string packageId,
        bool isEnabled,
        PackageIconDescriptor? icon = null,
        IReadOnlyList<PackageRpcContractUseDescriptor>? rpcContractUses = null,
        bool isRegistryManaged = false,
        IReadOnlyList<PackageTargetExecutionRuntimeBinding>? executionRuntimeBindings = null
    ) =>
        new(
            packageId,
            ToDisplayName(packageId),
            "1.0.0",
            PackageHostRoles.App | PackageHostRoles.Runtime,
            Summary: null,
            Icon: icon,
            isEnabled,
            DependsOn: [],
            DateTimeOffset.UtcNow,
            StatusMessage: isEnabled ? null : "Disabled",
            RpcContractUses: rpcContractUses,
            Provenance: isRegistryManaged
                ? new InstalledPackageProvenance(
                    InstalledPackageSourceKind.Registry,
                    InstalledPackageVersionPolicy.FollowTag,
                    "https://registry.example/",
                    packageId,
                    RequestedTag: "latest",
                    SourceIdentity: new string('a', 64))
                : null
            ,
            ExecutionRuntimeBindings: executionRuntimeBindings
        );

    private static PackageTargetExecutionRuntimeBinding CreateExecutionRuntimeBinding(
        string runtimeId,
        string version,
        string rid)
    {
        var now = DateTimeOffset.UtcNow;
        var moduleAbi = runtimeId == "node" ? "node-worker-v1" : "dotnet-worker-v1";
        return new PackageTargetExecutionRuntimeBinding(
            SunderPackageFormat.RuntimeHostRole,
            rid,
            new RuntimeExecutionRuntimeRequirement(runtimeId, $"[{version},{version}]", moduleAbi),
            new RuntimeExecutionRuntimeIdentity(
                runtimeId == "node" ? ConfiguredOfficialSourceId.Node : ConfiguredOfficialSourceId.DotNet, runtimeId, version, rid, moduleAbi,
                runtimeId == "node" ? RuntimeExecutionRuntimeChecksumAlgorithm.Sha256 : RuntimeExecutionRuntimeChecksumAlgorithm.Sha512,
                new('a', runtimeId == "node" ? 64 : 128)),
            TestSupport.RuntimeManagementTestClient.InstalledArtifact(),
            now);
    }

    private static InstalledExecutionRuntimeSummary CreateExecutionRuntimeSummary(
        PackageTargetExecutionRuntimeBinding binding,
        bool healthy)
    {
        var now = DateTimeOffset.UtcNow;
        return new InstalledExecutionRuntimeSummary(
            binding.Runtime,
            healthy ? RuntimeExecutionRuntimeStatuses.Ready : RuntimeExecutionRuntimeStatuses.Unhealthy,
            binding.InstalledArtifact.ArchiveSize,
            1,
            binding.InstalledArtifact,
            new RuntimeExecutionRuntimeHealth(
                healthy ? RuntimeExecutionRuntimeStatuses.Ready : RuntimeExecutionRuntimeStatuses.Unhealthy,
                now,
                RepairRecommended: !healthy,
                healthy ? null : "Integrity verification failed."),
            TestSupport.RuntimeManagementTestClient.Support(),
            now);
    }

    private static SessionPackageDescriptor CreateSessionPackage(
        string packageId,
        PackageReadinessState readiness)
        => new(
            packageId,
            ToDisplayName(packageId),
            "1.0.0",
            PackageHostRoles.App | PackageHostRoles.Runtime,
            Icon: null,
            IsEnabled: true,
            readiness,
            Views: [],
            FailureOrigin: null,
            LastError: null,
            LastFailureAtUtc: null,
            FailureCount: 0,
            RpcContractUses: []);

    private static RegistryPackageSummary CreateRegistryPackage(string packageId, string latestVersion = "1.0.0") =>
        new(
            packageId,
            ToDisplayName(packageId),
            null,
            latestVersion,
            null,
            false,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow
        );

    private static RegistryPackageDetails CreateRegistryPackageDetails(
        string packageId,
        string version,
        RegistryPackageProfile? profile = null) =>
        new(
            packageId,
            ToDisplayName(packageId),
            null,
            version,
            null,
            [new RegistryPackageVersionSummary(version, false, null, DateTimeOffset.UtcNow)],
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            profile
        );

    private static RegistryPackageVersionDetails CreateRegistryPackageVersionDetails(
        string packageId,
        string version,
        IReadOnlyList<RegistryPackageContractUse>? usesContracts = null,
        IReadOnlyList<RegistryPackageTarget>? targets = null)
        => new(
            PackageId: packageId,
            Name: ToDisplayName(packageId),
            Summary: null,
            Version: version,
            Icon: null,
            IsYanked: false,
            DeprecatedMessage: null,
            DependsOn: [],
            CanonicalArtifact: new RegistryPackageCanonicalArtifact("", 8L * 1024L * 1024L, ""),
            Targets: targets ?? [],
            Projections: [],
            ContractBundles: [],
            UsesContracts: usesContracts ?? [],
            Providers: [],
            ManifestFormatVersion: SunderPackageFormat.CurrentManifestVersion,
            ArchiveFormatVersion: SunderPackageFormat.CurrentArchiveFormatVersion,
            PublishedAtUtc: DateTimeOffset.UtcNow,
            TrustedArtifactOrigins: [])
        {
            Information = new RegistryPackageInformation(new('a', 64),
                [new("app", AppPackageTargetEnvironment.CurrentRid, "core.v1"), new("runtime", AppPackageTargetEnvironment.CurrentRid, "core.v1")], [], [],
                (usesContracts ?? []).Select(use => new RegistryPackagePublicUse(use.Role, use.ContractId, use.ContractVersion, use.Required, use.Actions)).ToArray()),
        };

    private static PackageInformationDescriptor InformationFor(string id, string role, string contract, string version)
        => new(id, "1.0.0", new('a', 64), PackageSourceKind.Installed,
            [new(role, AppPackageTargetEnvironment.CurrentRid, "core.v1")], [], [], [new(role, contract, version, true, ["discover", "invoke"])]);

    private static RuntimeRegistryResolveInstallPlanResponse CreateRuntimePlan(
        RegistryExecutionRuntimeRequirement requirement,
        RuntimeExecutionRuntimeVendorArtifact runtimeArtifact)
    {
        var runtimeRequirement = new RuntimeRegistryExecutionRuntimeRequirement(
            requirement.RuntimeId,
            requirement.VersionRange,
            requirement.ModuleAbi);
        return new RuntimeRegistryResolveInstallPlanResponse(
            true,
            [new RuntimeRegistryPackageInstallPlanItem(
                "younics.ai.agent",
                null,
                "1.0.0",
                new string('a', 64),
                RegistryPackageActionKinds.PackageInstall,
                null,
                [],
                [new RuntimeRegistryPackageTarget(
                    SunderPackageFormat.RuntimeHostRole,
                    runtimeArtifact.Identity.Rid,
                    SunderPackageFormat.WorkerTargetKind,
                    "lib/Agent.dll",
                    "net11.0",
                    "1.1.0",
                    ["execution-runtime.v1"],
                    ExecutionRuntime: runtimeRequirement)],
                [new RuntimeRegistryPackageProjectionArtifact(
                    "runtime",
                    runtimeArtifact.Identity.Rid,
                    new string('b', 64),
                    8L * 1024L * 1024L,
                    "/package",
                    new string('c', 64),
                    new string('d', 64),
                    new string('e', 64),
                    1)])],
            [],
            [],
            [],
            [])
        { RuntimePrerequisites = new(true, true, null, "Ready", new('a', 64), runtimeArtifact.Identity.Rid,
            [new(new("younics.ai.agent", "1.0.0", new('a', 64), "runtime", runtimeArtifact.Identity.Rid), new('a', 64),
                new(requirement.RuntimeId, requirement.VersionRange, requirement.ModuleAbi), true, null, runtimeArtifact.Identity, null)], []) };
    }

    private static RuntimeExecutionRuntimeVendorArtifact CreateResolvedRuntimeArtifact(
        string rid,
        RuntimeExecutionRuntimeSupportState state)
        => new(TestSupport.RuntimeManagementTestClient.Identity with { Rid = rid },
            TestSupport.RuntimeManagementTestClient.Distribution() with { DownloadSize = 50L * 1024L * 1024L },
            TestSupport.RuntimeManagementTestClient.Support() with { State = state });

    private static InstalledExecutionRuntimeSummary CreateInstalledRuntime(
        RuntimeExecutionRuntimeVendorArtifact artifact)
        => TestSupport.RuntimeManagementTestClient.Installed() with { Identity = artifact.Identity, Support = artifact.Support };

    private static RegistryPackageInstallPlanItem CreatePlanItem(string packageId, string version)
        => new(
             packageId,
             CurrentVersion: null,
             version,
             PackageContentIdentity: new string('a', 64),
             ActionKind: RegistryPackageActionKinds.PackageInstall,
            DeprecatedMessage: null,
            DependsOn: [],
            Targets: [],
            Artifacts: [CreateProjectionArtifact($"download/{packageId}/{version}")]);

    private static RegistryPackageUpdate CreateUpdate(string packageId, string currentVersion, string availableVersion)
        => new(
            packageId,
            currentVersion,
            availableVersion,
            DeprecatedMessage: null,
            Artifacts: [CreateProjectionArtifact($"download/{packageId}/{availableVersion}")]);

    private static RegistryPackageProjectionArtifact CreateProjectionArtifact(string downloadUrl)
        => new("shared", null, "", 0, downloadUrl, "", "", "", 1);

    private static string ToDisplayName(string packageId) =>
        string.Concat(packageId[..1].ToUpperInvariant(), packageId[1..]);

    private static bool IsCompletedEnableOperation(BackgroundTaskSnapshot snapshot)
        => snapshot.State == BackgroundTaskState.Completed
           && PackageOperationMetadata.TryCreate(snapshot.Metadata, out var metadata)
           && metadata.Kind == PackageOperationKind.Enable
           && string.Equals(metadata.PackageId, "agent", StringComparison.OrdinalIgnoreCase);

    private sealed class FakePackageArchivePicker : IPackageArchivePicker
    {
        public Task<PackageArchiveSelection?> PickPackageAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<PackageArchiveSelection?>(null);
    }

    private sealed class FakePackageOperationExecutor : IPackageOperationExecutor
    {
        public string? RecordedUpdatePackageId { get; private set; }
        public int ReviewedUpdates { get; private set; }
        public int MarketplaceInstalls { get; private set; }
        public string? DisplayedVersion { get; private set; }
        public bool BulkUpdateQueued { get; private set; }
        public event EventHandler<PackageOperationChangedEventArgs>? OperationChanged
        {
            add { }
            remove { }
        }

        public List<string> EnabledPackageIds { get; } = [];

        public string? MarketplaceInstallPackageId { get; private set; }

        public string? MarketplaceInstallVersion { get; private set; }
        public string? MarketplaceInstallTag { get; private set; }
        public Uri? InstallOrigin { get; private set; }
        public bool AllowDowngrade { get; private set; }

        public string? AdoptedPackageId { get; private set; }

        public Uri? AdoptionRegistryUrl { get; private set; }

        public Exception? UninstallPreviewError { get; init; }

        public BackgroundTaskSnapshot? GetActiveOperationForPackage(string packageId) => null;

        public BackgroundTaskSnapshot? GetActivePackageStoreOperation() => null;

        public bool CancelActiveOperationForPackage(string packageId) => false;

        public Task<BackgroundTaskSnapshot?> EnqueueMarketplaceInstallAsync(
            string packageId,
            string displayName,
            Uri registryUrl,
            string? version = null,
            string? tag = "latest", CancellationToken cancellationToken = default, string? displayedVersion = null,
            bool allowDowngrade = false, InstalledPackageDescriptor? current = null)
        {
            MarketplaceInstalls++;
            MarketplaceInstallPackageId = packageId;
            DisplayedVersion = displayedVersion;
            MarketplaceInstallVersion = version;
            MarketplaceInstallTag = tag;
            InstallOrigin = registryUrl;
            AllowDowngrade = allowDowngrade;
            return Task.FromResult<BackgroundTaskSnapshot?>(CreateSnapshot(packageId, PackageOperationKind.InstallMarketplace, displayName));
        }

        public Task<BackgroundTaskSnapshot?> EnqueueMarketplaceUpdateAsync(
            string packageId,
            string displayName,
            string version, CancellationToken cancellationToken = default)
        {
            ReviewedUpdates++;
            RecordedUpdatePackageId = packageId;
            DisplayedVersion = version;
            return Task.FromResult<BackgroundTaskSnapshot?>(CreateSnapshot(packageId, PackageOperationKind.UpdateMarketplace, displayName));
        }

        public Task<BackgroundTaskSnapshot?> EnqueueRegistrySourceAdoptionAsync(
            string packageId,
            string displayName,
            Uri registryUrl, CancellationToken cancellationToken = default)
        {
            AdoptedPackageId = packageId;
            AdoptionRegistryUrl = registryUrl;
            return Task.FromResult<BackgroundTaskSnapshot?>(CreateSnapshot(packageId, PackageOperationKind.AdoptRegistrySource, displayName));
        }

        public Task<BackgroundTaskSnapshot?> EnqueueUpdateAllAsync(CancellationToken cancellationToken = default)
        {
            BulkUpdateQueued = true;
            return Task.FromResult<BackgroundTaskSnapshot?>(CreateSnapshot(null, PackageOperationKind.UpdateAll, "All packages"));
        }

        public Task<BackgroundTaskSnapshot?> EnqueueLocalInstallAsync(PackageArchiveSelection selection, CancellationToken cancellationToken = default)
            => Task.FromResult<BackgroundTaskSnapshot?>(CreateSnapshot(null, PackageOperationKind.InstallLocal, Path.GetFileName(selection.PackagePath)));

        public BackgroundTaskSnapshot EnqueueEnable(string packageId, string displayName)
        {
            EnabledPackageIds.Add(packageId);
            return CreateSnapshot(packageId, PackageOperationKind.Enable, displayName);
        }

        public BackgroundTaskSnapshot EnqueueDisable(string packageId, string displayName)
            => CreateSnapshot(packageId, PackageOperationKind.Disable, displayName);

        public Task<BackgroundTaskSnapshot?> EnqueueUninstallAsync(string packageId, string displayName, CancellationToken cancellationToken = default)
            => UninstallPreviewError is { } error
                ? Task.FromException<BackgroundTaskSnapshot?>(error)
                : Task.FromResult<BackgroundTaskSnapshot?>(CreateSnapshot(packageId, PackageOperationKind.Uninstall, displayName));

        private static BackgroundTaskSnapshot CreateSnapshot(
            string? packageId,
            PackageOperationKind kind,
            string displayName)
            => new(
                Guid.NewGuid(),
                displayName,
                PackageOperationService.PackageStoreGroupKey,
                BackgroundTaskIndicator.Packages,
                BackgroundTaskConcurrencyMode.SequentialWithinGroup,
                BackgroundTaskState.Queued,
                "Queued",
                null,
                true,
                new PackageOperationMetadata(packageId, kind, displayName).ToMetadata(),
                null,
                DateTimeOffset.UtcNow,
                null,
                null);
    }

    private sealed class FakeRuntimeApiClientFactory(FakeRuntimeApiClient runtimeApiClient) : IRuntimeApiClientFactory
    {
        public TClient CreateClient<TClient>() where TClient : class, IRuntimeClient
            => (TClient)(object)runtimeApiClient;
    }

    private sealed class FakeRegistryApiClient : IRegistryPackageBrowseClient
    {
        public Func<RegistryDiscoverPackageUpdatesRequest, IReadOnlyList<RegistryPackageUpdateObservation>>? Discovery { get; init; }
        public Task<IReadOnlyList<RegistryPackageUpdateObservation>?> DiscoverUpdatesAsync(RegistryDiscoverPackageUpdatesRequest request, CancellationToken token)
            => Task.FromResult(Discovery?.Invoke(request));
        private readonly object _gate = new();
        private readonly List<string?> _searchQueries = [];
        private readonly List<RegistrySearchSort> _searchSorts = [];

        public Uri RegistryUrl { get; } = new("https://registry.example/");

        public IReadOnlyList<string?> SearchQueries
        {
            get
            {
                lock (_gate)
                {
                    return _searchQueries.ToArray();
                }
            }
        }

        public IReadOnlyList<RegistrySearchSort> SearchSorts
        {
            get
            {
                lock (_gate)
                {
                    return _searchSorts.ToArray();
                }
            }
        }

        public Func<string?, IReadOnlyList<RegistryPackageSummary>> SearchResults { get; init; } = _ => [];

        public Func<string, CancellationToken, Task<RegistryPackageDetails?>> PackageDetails { get; init; } =
            (packageId, _) => Task.FromResult<RegistryPackageDetails?>(CreateRegistryPackageDetails(packageId, "1.0.0"));

        public Func<string, string, CancellationToken, Task<RegistryPackageVersionDetails?>> VersionDetails { get; init; } =
            (packageId, version, _) => Task.FromResult<RegistryPackageVersionDetails?>(
                CreateRegistryPackageVersionDetails(packageId, version));

        public Func<string, string?, string, CancellationToken, Task<RegistryPackageDetails?>>? Overview { get; init; }
        public int OverviewCalls { get; private set; }
        public async Task<RegistryPackageDetails?> GetPackageOverviewAsync(string id, string? version, string rid, CancellationToken token)
        {
            OverviewCalls++;
            if (Overview is not null) return await Overview(id, version, rid, token);
            var package = await GetPackageAsync(id, token);
            if (package is null) return null;
            var selected = version ?? package.LatestVersion;
            var release = selected is null ? null : await VersionDetails(id, selected, token);
            var history = package.Versions.ToList();
            if (release is not null && history.All(row => row.Version != release.Version))
                history.Add(new(release.Version, release.IsYanked, release.DeprecatedMessage, release.PublishedAtUtc));
            return package with
            {
                DeviceCompatibility = new(package.LatestVersion, package.LatestVersion),
                Versions = history.Select(row => row with { DeviceCompatibility = new(!row.IsYanked) }).ToArray(),
                SelectedRelease = release is null ? null : RegistryPackageDeviceRelease.From(release, rid),
            };
        }

        public RegistryResolveInstallPlanResponse InstallPlan { get; init; } = new(true, [], [], [], [], []);

        public IReadOnlyList<RegistryPackageUpdate> Updates { get; init; } = [];

        public RegistryPackageStarResponse StarPackageResponse { get; init; } = new(true, "Starred package.", new RegistryPackageStats(0, 0, 0, [], Stars: 1, IsStarred: true), []);

        public RegistryPackageStarResponse UnstarPackageResponse { get; init; } = new(true, "Unstarred package.", new RegistryPackageStats(0, 0, 0, [], Stars: 0, IsStarred: false), []);

        public RegistryResolveInstallPlanRequest? LastInstallPlanRequest { get; private set; }

        public string? LastStarPackageId { get; private set; }

        public string? LastStarPackageToken { get; private set; }

        public string? LastUnstarPackageId { get; private set; }

        public string? LastUnstarPackageToken { get; private set; }

        public Task<IReadOnlyList<RegistryPackageSummary>> SearchAsync(
            string? query,
            int skip,
            int take,
            RegistrySearchSort sort = RegistrySearchSort.Downloads,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                _searchQueries.Add(query);
                _searchSorts.Add(sort);
            }

            var results = SearchResults(query)
                .Skip(skip)
                .Take(take)
                .ToArray();
            return Task.FromResult<IReadOnlyList<RegistryPackageSummary>>(results);
        }

        public Task<RegistryPackageDetails?> GetPackageAsync(
            string packageId,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            return PackageDetails(packageId, cancellationToken);
        }

        public Task<RegistryPackageVersionDetails?> GetVersionAsync(
            string packageId,
            string version,
            CancellationToken cancellationToken = default
        ) => VersionDetails(packageId, version, cancellationToken);

        public Task<RegistryPackageStarResponse> StarPackageAsync(
            string packageId,
            string bearerToken,
            CancellationToken cancellationToken = default)
        {
            LastStarPackageId = packageId;
            LastStarPackageToken = bearerToken;
            return Task.FromResult(StarPackageResponse);
        }

        public Task<RegistryPackageStarResponse> UnstarPackageAsync(
            string packageId,
            string bearerToken,
            CancellationToken cancellationToken = default)
        {
            LastUnstarPackageId = packageId;
            LastUnstarPackageToken = bearerToken;
            return Task.FromResult(UnstarPackageResponse);
        }

        public Task<RegistryResolveUpdatesResponse> ResolveUpdatesAsync(
            RegistryResolveUpdatesRequest request,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new RegistryResolveUpdatesResponse(Updates, [], []));
        }

        public Task<RegistryResolveInstallPlanResponse> ResolveInstallPlanAsync(
            RegistryResolveInstallPlanRequest request,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastInstallPlanRequest = request;
            return Task.FromResult(InstallPlan);
        }

        public void Dispose() { }
    }

    private sealed class FakeRuntimeApiClient(
        IReadOnlyList<InstalledPackageDescriptor> installedPackages
    ) : IRuntimePackagesClient, IRuntimePackageUpdateClient, TestSupport.IReadyRuntimePrerequisiteTestClient, TestSupport.IUnsupportedPackageUploadRetentionTestClient
    {
        private readonly List<InstalledPackageDescriptor> _installedPackages =
            installedPackages.ToList();
        private readonly Dictionary<string, PackageStoreStageRequest> _pendingStages = new(StringComparer.OrdinalIgnoreCase);

        public int GetInstalledPackagesCallCount { get; private set; }

        public List<string> EnabledPackageIds { get; } = [];

        public PackageOperationResult? EnableResult { get; init; }

        public string? RegistryInstallPackageId { get; init; }

        public RuntimeRegistryPackageRequest? LastRegistryPackageRequest { get; private set; }

        public RuntimeRegistryStarRequest? LastRegistryStarRequest { get; private set; }

        public IReadOnlyList<RegistryPackageUpdate> RegistryUpdates { get; init; } = [];
        public Task<IReadOnlyList<RuntimePackageUpdateObservation>?> DiscoverPackageUpdatesAsync(CancellationToken token)
            => Task.FromResult<IReadOnlyList<RuntimePackageUpdateObservation>?>(null);

        public IReadOnlyList<SessionPackageDescriptor> SessionPackages { get; init; } = [];
        public Func<string, CancellationToken, Task<PackageInformationDescriptor?>> Information { get; set; } = (_, _) => Task.FromResult<PackageInformationDescriptor?>(null);
        public Task<PackageInformationDescriptor?> GetPackageInformationAsync(string packageId, CancellationToken cancellationToken = default)
            => Information(packageId, cancellationToken);

        public IReadOnlyList<InstalledExecutionRuntimeSummary> ExecutionRuntimes { get; set; } = [];

        public RuntimeExecutionRuntimeImpact RuntimeImpact { get; set; } = new(
            1,
            ["agent"],
            new string('f', 64));

        public RuntimeExecutionRuntimeImpact? LastRepairImpact { get; private set; }

        public RuntimeRegistryResolveInstallPlanResponse? RegistryPlanResult { get; init; }
        public int PlanCalls { get; private set; }
        public RuntimeRegistryPackageBatchRequest? LastPlanRequest { get; private set; }

        public Func<RuntimeExecutionRuntimeIdentity, CancellationToken, Task<RuntimeExecutionRuntimeOperationResult>>? RepairRuntime { get; set; }

        public Task<RuntimeRegistryResolveInstallPlanResponse> ResolveRegistryPackagePlanAsync(RuntimeRegistryPackageBatchRequest request, CancellationToken cancellationToken = default)
        {
            PlanCalls++;
            LastPlanRequest = request;
            return Task.FromResult(RegistryPlanResult ?? new RuntimeRegistryResolveInstallPlanResponse(
                true,
                RegistryUpdates.Select(update => new RuntimeRegistryPackageInstallPlanItem(
                    update.PackageId,
                    update.CurrentVersion,
                    update.AvailableVersion,
                    new string('a', 64),
                    RegistryPackageActionKinds.PackageUpdate,
                    update.DeprecatedMessage,
                    [],
                    [],
                    update.Artifacts.Select(artifact => new RuntimeRegistryPackageProjectionArtifact(
                        artifact.Kind,
                        artifact.Rid,
                        artifact.Sha256,
                        artifact.Size,
                        artifact.DownloadUrl,
                        artifact.SourceArchiveSha256,
                        artifact.ManifestSha256,
                        artifact.ProjectionContentIdentity,
                        artifact.ProjectionFormatVersion)).ToArray())).ToArray(),
                [],
                [],
                [],
                []));
        }

        public Task<RuntimeRegistryPackageChangeResult> InstallRegistryPackageAsync(RuntimeRegistryPackageRequest request, CancellationToken cancellationToken = default)
        {
            LastRegistryPackageRequest = request;
            return Task.FromResult(new RuntimeRegistryPackageChangeResult(true, RuntimeRegistryErrorCode.None, "Installed package.", true, false, [], [], [request.PackageId], []));
        }

        public Task<RegistryPackageStarResponse> SetRegistryPackageStarAsync(RuntimeRegistryStarRequest request, CancellationToken cancellationToken = default)
        {
            LastRegistryStarRequest = request;
            return Task.FromResult(new RegistryPackageStarResponse(true, "Starred package.", new RegistryPackageStats(4, 0, 0, [], 2, true), []));
        }

        public void AddInstalledPackage(InstalledPackageDescriptor package)
        {
            RemoveInstalledPackage(package.PackageId);
            _installedPackages.Add(package);
        }

        public void RemoveInstalledPackage(string packageId)
            => _installedPackages.RemoveAll(existing => string.Equals(existing.PackageId, packageId, StringComparison.OrdinalIgnoreCase));

        public Task<SystemStatusResponse?> GetSystemStatusAsync(
            CancellationToken cancellationToken = default
        ) => Task.FromResult<SystemStatusResponse?>(null);

        public Task<bool> IsRuntimeHealthyAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<IReadOnlyList<ActivePackageDescriptor>> GetActivePackagesAsync(
            CancellationToken cancellationToken = default
        ) => Task.FromResult<IReadOnlyList<ActivePackageDescriptor>>([]);

        public Task<IReadOnlyList<SessionPackageDescriptor>> GetSessionPackagesAsync(
            CancellationToken cancellationToken = default
        ) => Task.FromResult(SessionPackages);

        public Task<IReadOnlyList<PackageUiSnapshotDescriptor>> GetActivePackageUiSnapshotsAsync(
            string appRid,
            CancellationToken cancellationToken = default
        ) => Task.FromResult<IReadOnlyList<PackageUiSnapshotDescriptor>>([]);

        public Task<IReadOnlyList<PackageUiSnapshotDescriptor>> GetStagedPackageUiSnapshotsAsync(
            string stageId,
            string appRid,
            CancellationToken cancellationToken = default)
        {
            var request = _pendingStages[stageId];
            return Task.FromResult<IReadOnlyList<PackageUiSnapshotDescriptor>>(
                request.Mutations
                    .Select(GetMutationPackageId)
                    .Select(packageId => RuntimeContractTestData.Snapshot(packageId, PackageSourceKind.Installed, packageId))
                    .ToArray());
        }

        public Task DownloadPackageUiSnapshotAsync(PackageUiSnapshotDescriptor snapshot, Stream destination, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<InstalledPackageDescriptor>> GetInstalledPackagesAsync(
            CancellationToken cancellationToken = default
        )
        {
            GetInstalledPackagesCallCount++;
            return Task.FromResult<IReadOnlyList<InstalledPackageDescriptor>>(
                _installedPackages.ToArray()
            );
        }

        public Task<IReadOnlyList<InstalledExecutionRuntimeSummary>> GetExecutionRuntimesAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult(ExecutionRuntimes);

        public Task<RuntimeExecutionRuntimeImpact> GetExecutionRuntimeImpactAsync(
            RuntimeExecutionRuntimeIdentity identity,
            CancellationToken cancellationToken = default)
            => Task.FromResult(RuntimeImpact);

        public Task<RuntimeExecutionRuntimeOperationResult> RepairExecutionRuntimeAsync(
            RuntimeExecutionRuntimeIdentity identity,
            RuntimeExecutionRuntimeImpact impact,
            CancellationToken cancellationToken = default)
        {
            LastRepairImpact = impact;
            return RepairRuntime?.Invoke(identity, cancellationToken)
                   ?? Task.FromException<RuntimeExecutionRuntimeOperationResult>(new NotSupportedException());
        }

        public Task<PackageUninstallPlan> GetPackageUninstallPlanAsync(
            string packageId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(CreateUninstallPlan(packageId));

        public Uri CreatePackageAssetUri(string packageId, string assetPath) =>
            new(
                $"file:///packages/{Uri.EscapeDataString(packageId)}/assets/{assetPath.Replace('\\', '/')}"
            );

        private static PackageUninstallPlan CreateUninstallPlan(string packageId)
            => new(
                packageId,
                [new PackageUninstallPlanPackage(packageId, packageId, "1.0.0")],
                [],
                [packageId],
                new PackageLifecycleChangeSet([packageId], [packageId], [packageId], [packageId], false),
                PackageUninstallDataBehavior.Retain,
                [packageId],
                new string('a', 64));

        public Task<ContentUploadDescriptor> UploadPackageAsync(string packagePath, CancellationToken cancellationToken = default)
            => Task.FromResult(new ContentUploadDescriptor("package-upload", "test-hash", 0, Path.GetFileName(packagePath), "application/vnd.sunder.package"));

        public Task<ContentUploadDescriptor> UploadStackAsync(string stackPath, CancellationToken cancellationToken = default)
            => Task.FromResult(new ContentUploadDescriptor("stack-upload", "test-hash", 0, Path.GetFileName(stackPath), "application/vnd.sunder.stack"));

        public Task<ContentUploadDescriptor> UploadStackMediaAsync(string mediaPath, string contentType, CancellationToken cancellationToken = default)
            => Task.FromResult(new ContentUploadDescriptor("media-upload", "test-hash", 0, Path.GetFileName(mediaPath), contentType));

        public Task DownloadContentAsync(ContentDownloadDescriptor download, string destinationPath, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<PackageStoreStageResult> StagePackageStoreChangesAsync(
            PackageStoreStageRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (EnableResult is not null && request.Mutations.Any(mutation => mutation.Kind == PackageStoreMutationKind.Enable))
            {
                return Task.FromResult(new PackageStoreStageResult(null, EnableResult, []));
            }

            var stageId = Guid.NewGuid().ToString("N");
            _pendingStages[stageId] = request;
            var impactedPackageIds = request.Mutations.Select(GetMutationPackageId).ToArray();
            return Task.FromResult(new PackageStoreStageResult(
                stageId,
                new PackageOperationResult(true, "staged", RuntimeSessionApplied: false, RequiresAppRestart: false, [], [])
                {
                    ImpactedPackageIds = impactedPackageIds,
                },
                impactedPackageIds.Select(packageId => new ActivePackageDescriptor(packageId, ToDisplayName(packageId), "1.0.0", PackageHostRoles.App | PackageHostRoles.Runtime, null, true, PackageReadinessState.Ready, [])).ToArray()));
        }

        public Task<PackageOperationResult> CommitPackageStoreStageAsync(
            string stageId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = _pendingStages[stageId];
            _pendingStages.Remove(stageId);
            var impactedPackageIds = request.Mutations.Select(GetMutationPackageId).ToArray();
            var message = "Package store updated.";
            foreach (var mutation in request.Mutations)
            {
                var packageId = GetMutationPackageId(mutation);
                switch (mutation.Kind)
                {
                    case PackageStoreMutationKind.Install:
                        if (!_installedPackages.Any(package => string.Equals(package.PackageId, packageId, StringComparison.OrdinalIgnoreCase)))
                        {
                            _installedPackages.Add(CreateInstalledPackage(packageId, isEnabled: true));
                        }

                        message = $"Installed package '{ToDisplayName(packageId)}'.";
                        break;
                    case PackageStoreMutationKind.Enable:
                        EnabledPackageIds.Add(packageId);
                        SetPackageEnabled(packageId, isEnabled: true);
                        message = $"Enabled package '{ToDisplayName(packageId)}'.";
                        break;
                }
            }

            return Task.FromResult(new PackageOperationResult(true, message, RuntimeSessionApplied: true, RequiresAppRestart: false, [], [])
            {
                ImpactedPackageIds = impactedPackageIds,
                CommittedStamp = new RuntimePackageStamp(Guid.Parse("00000000-0000-0000-0000-000000000001"), 1),
            });
        }

        public Task<RuntimePackageStageStatus> GetPackageStoreStageStatusAsync(
            string stageId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new RuntimePackageStageStatus(
                stageId,
                RuntimePackageStageKind.PackageStore,
                _pendingStages.ContainsKey(stageId)
                    ? RuntimePackageStageState.Pending
                    : RuntimePackageStageState.Committed,
                DateTimeOffset.UtcNow,
                _pendingStages.ContainsKey(stageId)
                    ? null
                    : new RuntimePackageStamp(Guid.Parse("00000000-0000-0000-0000-000000000001"), 1),
                RuntimeSessionApplied: true,
                ReconciliationPending: false,
                null));

        public Task DiscardPackageStoreStageAsync(string stageId, CancellationToken cancellationToken = default)
        {
            _pendingStages.Remove(stageId);
            return Task.CompletedTask;
        }

        public Task<RuntimeRegistryPackageChangeResult> ApplyRegistryPackagePlanAsync(RuntimeRegistryPackageBatchRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new RuntimeRegistryPackageChangeResult(true, RuntimeRegistryErrorCode.None, "Applied package plan.", true, false, [], [], request.Packages.Select(package => package.PackageId).ToArray(), []));

        public Func<RuntimeRegistryUpdateRequest, CancellationToken, Task<RuntimeRegistryPackageChangeResult>>? Update { get; set; }
        public Task<RuntimeRegistryPackageChangeResult> UpdateRegistryPackagesAsync(RuntimeRegistryUpdateRequest request, CancellationToken cancellationToken = default)
            => Update?.Invoke(request, cancellationToken) ?? Task.FromResult(new RuntimeRegistryPackageChangeResult(true, RuntimeRegistryErrorCode.None,
                "Updated packages.", true, false, [], [], [], []));

        public Func<RuntimeRegistrySourceAdoptionRequest, CancellationToken, Task<RuntimeRegistryPackageChangeResult>>? Adopt { get; set; }
        public Task<RuntimeRegistryPackageChangeResult> AdoptRegistryPackageSourceAsync(RuntimeRegistrySourceAdoptionRequest request, CancellationToken cancellationToken = default)
            => Adopt?.Invoke(request, cancellationToken) ?? Task.FromResult(new RuntimeRegistryPackageChangeResult(true, RuntimeRegistryErrorCode.None,
                "Adopted package source.", true, false, [], [], [request.PackageId], []));

        public void Dispose() { }

        private void SetPackageEnabled(string packageId, bool isEnabled)
        {
            var index = _installedPackages.FindIndex(package =>
                string.Equals(package.PackageId, packageId, StringComparison.OrdinalIgnoreCase)
            );
            if (index >= 0)
            {
                _installedPackages[index] = _installedPackages[index] with
                {
                    IsEnabled = isEnabled,
                    StatusMessage = isEnabled ? null : "Disabled",
                };
            }
        }

        private string GetMutationPackageId(PackageStoreMutationRequest mutation)
            => !string.IsNullOrWhiteSpace(mutation.PackageId)
                ? mutation.PackageId
                : RegistryInstallPackageId ?? Path.GetFileNameWithoutExtension(mutation.UploadId ?? string.Empty);
    }
}
