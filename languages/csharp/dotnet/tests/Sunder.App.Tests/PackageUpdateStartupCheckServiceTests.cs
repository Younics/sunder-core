using Sunder.App.Services;
using Sunder.Runtime.Contracts;
using Sunder.Registry.Contracts;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Notifications;
using static Sunder.App.Tests.TestSupport.AsyncAssert;
using static Sunder.App.Tests.TestSupport.TestPaths;
using Xunit;

namespace Sunder.App.Tests;

public sealed class PackageUpdateStartupCheckServiceTests
{
    [Fact]
    public async Task EnqueueStartupCheck_QueuesHiddenBackgroundTask()
    {
        var queue = new BackgroundTaskQueueService(maxParallelism: 1);
        var notificationCenter = CreateNotificationCenter();
        var service = CreateService(
            queue,
            new FakeRuntimeApiClient(),
            new FakeRegistryApiClient(),
            notificationCenter);

        var snapshot = service.EnqueueStartupCheck();

        Assert.Equal(BackgroundTaskIndicator.Hidden, snapshot.Indicator);
        Assert.Equal(PackageUpdateStartupCheckService.GroupKey, snapshot.GroupKey);
        Assert.False(snapshot.CanCancel);
        await WaitForConditionAsync(() => queue.GetTask(snapshot.TaskId)?.IsTerminal == true);
    }

    [Fact]
    public async Task EnqueueStartupCheck_WhenNoPackagesInstalled_DoesNotPublishNotification()
    {
        var queue = new BackgroundTaskQueueService(maxParallelism: 1);
        var registryClient = new FakeRegistryApiClient();
        var notificationCenter = CreateNotificationCenter();
        var service = CreateService(
            queue,
            new FakeRuntimeApiClient(),
            registryClient,
            notificationCenter);

        var snapshot = service.EnqueueStartupCheck();

        await WaitForConditionAsync(() => queue.GetTask(snapshot.TaskId)?.IsTerminal == true);
        Assert.Equal(0, registryClient.ResolveUpdatesCallCount);
        Assert.Empty(notificationCenter.ListNotifications());
    }

    [Fact]
    public async Task EnqueueStartupCheck_WhenNoUpdatesAreAvailable_DoesNotPublishNotification()
    {
        var queue = new BackgroundTaskQueueService(maxParallelism: 1);
        var notificationCenter = CreateNotificationCenter();
        var service = CreateService(
            queue,
            new FakeRuntimeApiClient([CreateInstalledPackage("agent", "1.0.0")]),
            new FakeRegistryApiClient(),
            notificationCenter);

        var snapshot = service.EnqueueStartupCheck();

        await WaitForConditionAsync(() => queue.GetTask(snapshot.TaskId)?.IsTerminal == true);
        Assert.Empty(notificationCenter.ListNotifications());
    }

    [Fact]
    public async Task EnqueueStartupCheck_WhenUpdatesAreAvailable_PublishesHistoryNotification()
    {
        var queue = new BackgroundTaskQueueService(maxParallelism: 1);
        var notificationCenter = CreateNotificationCenter();
        var service = CreateService(
            queue,
            new FakeRuntimeApiClient([
                CreateInstalledPackage("agent", "1.0.0"),
                CreateInstalledPackage("tools", "1.0.0"),
            ]),
            new FakeRegistryApiClient
            {
                Updates = [
                    CreateUpdate("agent", "1.0.0", "1.1.0"),
                    CreateUpdate("tools", "1.0.0", "1.2.0"),
                ],
            },
            notificationCenter);

        var snapshot = service.EnqueueStartupCheck();

        await WaitForConditionAsync(() => queue.GetTask(snapshot.TaskId)?.IsTerminal == true);
        var notification = Assert.Single(notificationCenter.ListNotifications());
        Assert.Equal("sunder.app", notification.SourcePackageId);
        Assert.Equal("Sunder", notification.SourceDisplayName);
        Assert.Equal("Package updates available", notification.Title);
        Assert.Equal("2 installed packages can be updated. Open Packages to review and update.", notification.Message);
        Assert.Equal(PackageNotificationSeverity.Information, notification.Severity);
    }

    [Fact]
    public async Task EnqueueStartupCheck_GroupsRecordedOriginsTagsAndPrereleasePolicies()
    {
        var queue = new BackgroundTaskQueueService(maxParallelism: 1);
        var runtimeClient = new FakeRuntimeApiClient([
            CreateInstalledPackage("agent", "1.0.0", "https://alpha.example/", "beta", includePrerelease: true),
            CreateInstalledPackage("tools", "1.0.0", "https://bravo.example/", "stable"),
            CreateInstalledPackage("dependency", "1.0.0", "https://alpha.example/", tag: null, isTransitive: true),
        ]);
        var service = CreateService(
            queue,
            runtimeClient,
            new FakeRegistryApiClient(),
            CreateNotificationCenter());

        var snapshot = service.EnqueueStartupCheck();
        await WaitForConditionAsync(() => queue.GetTask(snapshot.TaskId)?.IsTerminal == true);

        Assert.Collection(
            runtimeClient.PlanRequests,
            request =>
            {
                Assert.Equal("https://alpha.example/", request.RegistryOrigin);
                Assert.True(request.IncludePrerelease);
                Assert.Equal("beta", Assert.Single(request.Packages).Tag);
            },
            request =>
            {
                Assert.Equal("https://bravo.example/", request.RegistryOrigin);
                Assert.False(request.IncludePrerelease);
                Assert.Equal("stable", Assert.Single(request.Packages).Tag);
            });
    }

    [Fact]
    public async Task OlderHostAndRegistry_KeepIndependentResultsAndRejectCoupledPinsWithoutDetailGets()
    {
        var roots = new[] { "test.first", "test.second", "test.bad" }.Select(id => CreateInstalledPackage(id, "1.0.0"));
        var pins = Enumerable.Range(0, 9).Select(index =>
        {
            var package = CreateInstalledPackage($"test.pin{index}", "1.0.0");
            return package with { Provenance = package.Provenance with
                { VersionPolicy = InstalledPackageVersionPolicy.ExplicitVersion, RequestedVersion = "1.0.0", RequestedTag = null } };
        });
        var runtime = new FakeRuntimeApiClient(roots.Concat(pins).ToArray())
        {
            Plan = request =>
            {
                var ids = request.Packages.Select(value => value.PackageId).ToHashSet();
                if (ids.Contains("test.bad") || ids.Contains("test.pin1") && !ids.Contains("test.pin0"))
                    return new(false, [], [], ["No compatible dependency graph."], [], []);
                if (ids.Contains("test.pin0")) ids.Add("test.pin1");
                return new(true, ids.Select(id => new RuntimeRegistryPackageInstallPlanItem(id, "1.0.0", "2.0.0", new('a', 64),
                    RegistryPackageActionKinds.PackageUpdate, null, id == "test.pin0" ? [new("test.pin1", "2.0.0")] : [], [], [])).ToArray(),
                    [], [], [], []);
            },
        };
        var registry = new FakeRegistryApiClient(); // Every detail endpoint throws.
        var observations = await LegacyPackageUpdateDiscovery.CheckAsync(runtime, _ => registry, default);
        Assert.Equal(["test.first", "test.second"], observations.Where(value => value.BulkEligible).Select(value => value.PackageId));
        Assert.Equal(9, observations.Count(value => value.AvailableVersion == "2.0.0"));
        Assert.All(observations.Where(value => value.PackageId is "test.bad" or "test.pin0" or "test.pin1"),
            value => Assert.Null(value.AvailableVersion));
        Assert.Equal(3, runtime.PlanRequests.Count(request => request.Packages[0].PackageId.StartsWith("test.pin", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task OldRegistryChecksPinsSharingAReplacedDependencyIndividually()
    {
        var pins = new[] { "test.alpha", "test.bravo", "test.independent" }.Select(id =>
        {
            var package = CreateInstalledPackage(id, "1.0.0");
            return package with { DependsOn = id == "test.independent" ? [] : [new("test.shared", "1.0.0")],
                Provenance = package.Provenance with { VersionPolicy = InstalledPackageVersionPolicy.ExplicitVersion,
                    RequestedVersion = "1.0.0", RequestedTag = null } };
        }).ToArray();
        var shared = CreateInstalledPackage("test.shared", "1.0.0", isTransitive: true);
        var runtime = new FakeRuntimeApiClient([.. pins, shared])
        {
            Plan = request =>
            {
                var ids = request.Packages.Select(change => change.PackageId).ToArray();
                if (ids.Length == 1 && ids[0] != "test.independent")
                    return new(false, [], [], ["Other installed pin still requires test.shared 1.0.0."], [], []);
                return new(true, ids.Append(shared.PackageId).Select(id => new RuntimeRegistryPackageInstallPlanItem(
                    id, "1.0.0", "2.0.0", new('a', 64), RegistryPackageActionKinds.PackageUpdate, null,
                    id == "test.bravo" ? [new(shared.PackageId, "2.0.0")] : [], [], [])).ToArray(), [], [], [], []);
            },
        };
        var observations = await LegacyPackageUpdateDiscovery.CheckAsync(runtime, _ => new FakeRegistryApiClient(), default);
        Assert.Equal("test.independent", Assert.Single(observations, value => value.AvailableVersion == "2.0.0").PackageId);
        Assert.DoesNotContain(observations, value => value.BulkEligible);
        Assert.Equal([3, 1, 1], runtime.PlanRequests.Select(request => request.Packages.Count));
    }

    [Theory]
    [InlineData("named")]
    [InlineData("opaque")]
    [InlineData("offline")]
    public async Task OlderRegistry_KeepsObservedVersionsWhenJointConfirmationFails(string failure)
    {
        string[] ids = ["test.left", "test.one", "test.missing", "test.right", "test.two", "test.three"];
        var runtime = new FakeRuntimeApiClient(ids.Select(id => CreateInstalledPackage(id, "1.0.0")).ToArray())
        {
            Plan = request =>
            {
                var group = request.Packages.Select(root => root.PackageId).ToArray();
                if (group.Length == ids.Length)
                    return new(false, [], [], ["No compatible plan."], [], []);
                if (group.Contains("test.missing"))
                    return new(false, [], [], ["Package 'test.missing' has no selectable version."], [], []);
                if (group.Contains("test.left") && group.Contains("test.right"))
                {
                    if (failure == "offline") throw new HttpRequestException("Registry offline.");
                    return new(false, [], [], ["The two releases require incompatible dependencies."], failure == "named"
                        ? [new("test.shared", null, null, "test.left"), new("test.shared", null, null, "test.right")] : [], []);
                }
                return new(true, group.Select(id => new RuntimeRegistryPackageInstallPlanItem(id, "1.0.0", "1.1.0", new('a', 64),
                    RegistryPackageActionKinds.PackageUpdate, null, [], [], [])).ToArray(), [], [], [], []);
            },
        };
        var observations = await LegacyPackageUpdateDiscovery.CheckAsync(runtime, _ => new FakeRegistryApiClient(), default);
        Assert.Equal(ids.Where(id => id != "test.missing"), observations.Where(item => item.AvailableVersion == "1.1.0").Select(item => item.PackageId));
        Assert.Equal(failure == "named" ? ["test.one", "test.two", "test.three"] : Array.Empty<string>(),
            observations.Where(item => item.BulkEligible).Select(item => item.PackageId));
        Assert.Equal(failure == "named" ? 6 : 5, runtime.PlanRequests.Count);
    }

    [Fact]
    public async Task EnqueueStartupCheck_WhenUpdateCheckFails_CompletesWithoutNotification()
    {
        var queue = new BackgroundTaskQueueService(maxParallelism: 1);
        var notificationCenter = CreateNotificationCenter();
        var service = CreateService(
            queue,
            new FakeRuntimeApiClient([CreateInstalledPackage("agent", "1.0.0")]),
            new FakeRegistryApiClient { ThrowOnResolveUpdates = true },
            notificationCenter);

        var snapshot = service.EnqueueStartupCheck();

        await WaitForConditionAsync(() => queue.GetTask(snapshot.TaskId)?.IsTerminal == true);
        var completed = queue.GetTask(snapshot.TaskId);
        Assert.Equal(BackgroundTaskState.Completed, completed?.State);
        Assert.Empty(notificationCenter.ListNotifications());
    }

    [Theory]
    [InlineData(2, false, false)]
    [InlineData(2, false, true)]
    [InlineData(35, false, false)]
    [InlineData(35, true, false)]
    public async Task SplitFollowerInventory_RequiresJointConfirmationAndKeepsResultsFromOtherOrigins(int candidates, bool failSecondChunk, bool jointConflict)
    {
        var followers = Enumerable.Range(0, 35).Select(index => CreateInstalledPackage($"test.package{index:D2}", "1.0.0")).ToArray();
        var other = CreateInstalledPackage("test.other", "1.0.0", "https://second.example/");
        var reads = new List<string[]>();
        var registry = new FakeRegistryApiClient
        {
            Discovery = request =>
            {
                var ids = request.Selection.Packages.Select(root => root.PackageId).ToArray();
                reads.Add(ids);
                if (failSecondChunk && reads.Count == 2) throw new HttpRequestException("Registry offline.");
                if (jointConflict && ids.Length == 2)
                    return ids.Select(id => new RegistryPackageUpdateObservation(id, "1.0.0", null, "No joint plan.")).ToArray();
                return ids.Select(id =>
                {
                    var newer = candidates == 35 || id == followers[0].PackageId || id == followers[^1].PackageId || id == other.PackageId;
                    return new RegistryPackageUpdateObservation(id, "1.0.0", newer ? "1.1.0" : null, null, newer);
                }).ToArray();
            },
        };
        var observations = await LegacyPackageUpdateDiscovery.CheckAsync(new FakeRuntimeApiClient([.. followers, other]), _ => registry, default);
        Assert.True(Assert.Single(observations, item => item.PackageId == other.PackageId).BulkEligible);
        var primary = observations.Where(item => item.PackageId != other.PackageId).ToArray();
        Assert.Equal(35, primary.Length);
        Assert.Equal(failSecondChunk ? 32 : candidates, primary.Count(item => item.AvailableVersion is not null));
        Assert.Equal(candidates == 2 && !jointConflict ? 2 : 0, primary.Count(item => item.BulkEligible));
        Assert.Equal(candidates == 2 ? [32, 3, 2, 1] : new[] { 32, 3, 1 }, reads.Select(chunk => chunk.Length));
    }

    [Fact]
    public async Task LateDiscoveryCannotRestoreBulkEligibilityAfterCatalogChange()
    {
        using var queue = new BackgroundTaskQueueService(maxParallelism: 1);
        var package = CreateInstalledPackage("agent", "1.0.0");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stale = new TaskCompletionSource<IReadOnlyList<RuntimePackageUpdateObservation>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        RuntimePackageUpdateObservation observation = new(package.PackageId, package.Version, package.InstalledAtUtc, package.Provenance,
            "1.1.0", true, "Update available.");
        var runtime = new FakeRuntimeApiClient([package])
        {
            Discovery = () => started.TrySetResult() ? stale.Task
                : Task.FromResult<IReadOnlyList<RuntimePackageUpdateObservation>?>([observation with { AvailableVersion = null, BulkEligible = false }]),
        };
        var notifications = CreateNotificationCenter();
        var checks = CreateService(queue, runtime, new(), notifications);
        var observed = new List<bool>();
        checks.ResultsChanged += () => observed.Add(Assert.Single(checks.ForInstalled([package])).BulkEligible);
        checks.EnqueueStartupCheck();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        checks.CatalogChanged();
        stale.SetResult([observation]);
        await WaitForConditionAsync(() => queue.ListTasks().All(task => task.IsTerminal));
        Assert.Equal([false], observed);
        Assert.Empty(notifications.ListNotifications());
    }

    [Fact]
    public async Task EnqueueStartupCheck_WhenPlanFails_DoesNotReportUpdates()
    {
        var queue = new BackgroundTaskQueueService(maxParallelism: 1);
        var notificationCenter = CreateNotificationCenter();
        var service = CreateService(
            queue,
            new FakeRuntimeApiClient([CreateInstalledPackage("agent", "1.0.0")]),
            new FakeRegistryApiClient
            {
                PlanSuccess = false,
                Updates = [CreateUpdate("agent", "1.0.0", "1.1.0")],
            },
            notificationCenter);

        var snapshot = service.EnqueueStartupCheck();

        await WaitForConditionAsync(() => queue.GetTask(snapshot.TaskId)?.IsTerminal == true);
        Assert.Equal(BackgroundTaskState.Completed, queue.GetTask(snapshot.TaskId)?.State);
        Assert.Empty(notificationCenter.ListNotifications());
    }

    private static PackageUpdateStartupCheckService CreateService(
        BackgroundTaskQueueService queue,
        FakeRuntimeApiClient runtimeApiClient,
        FakeRegistryApiClient registryApiClient,
        NotificationCenterService notificationCenter)
    {
        runtimeApiClient.Updates = registryApiClient.Updates;
        runtimeApiClient.PlanSuccess = registryApiClient.PlanSuccess;
        runtimeApiClient.ThrowOnResolveUpdates = registryApiClient.ThrowOnResolveUpdates;
        return new(
            queue,
            new FakeRuntimeApiClientFactory(runtimeApiClient),
            new AppPackageNotificationService(notificationCenter, "sunder.app", "Sunder"), _ => registryApiClient);
    }

    private static NotificationCenterService CreateNotificationCenter()
        => new(Path.Combine(CreateTempDirectory(), "notifications.json"));

    private static InstalledPackageDescriptor CreateInstalledPackage(
        string packageId,
        string version,
        string registryOrigin = "https://registry.example/",
        string? tag = "latest",
        bool includePrerelease = false,
        bool isTransitive = false)
        => new(
            packageId,
            packageId,
            version,
            PackageHostRoles.App | PackageHostRoles.Runtime,
            Summary: null,
            Icon: null,
            IsEnabled: true,
            DependsOn: [],
            DateTimeOffset.UtcNow,
            StatusMessage: null,
            Provenance: new InstalledPackageProvenance(
                InstalledPackageSourceKind.Registry,
                isTransitive
                    ? InstalledPackageVersionPolicy.TransitiveDependency
                    : InstalledPackageVersionPolicy.FollowTag,
                registryOrigin,
                packageId,
                RequestedTag: isTransitive ? null : tag,
                SourceIdentity: new string('a', 64),
                IncludePrerelease: isTransitive ? false : includePrerelease));

    private static RegistryPackageUpdate CreateUpdate(string packageId, string currentVersion, string availableVersion)
        => new(
            packageId,
            currentVersion,
            availableVersion,
            DeprecatedMessage: null,
            Artifacts:
            [
                new RegistryPackageProjectionArtifact(
                    "shared",
                    null,
                    "",
                    0,
                    $"download/{packageId}/{availableVersion}",
                    "",
                    "",
                    "",
                    1),
            ]);

    private sealed class FakeRuntimeApiClientFactory(FakeRuntimeApiClient runtimeApiClient) : IRuntimeApiClientFactory
    {
        public TClient CreateClient<TClient>() where TClient : class, IRuntimeClient
            => (TClient)(object)runtimeApiClient;
    }

    private sealed class FakeRegistryApiClient : IRegistryPackageBrowseClient
    {
        public Uri RegistryUrl { get; } = new("https://registry.example/");

        public IReadOnlyList<RegistryPackageUpdate> Updates { get; init; } = [];

        public bool PlanSuccess { get; init; } = true;

        public bool ThrowOnResolveUpdates { get; init; }

        public int ResolveUpdatesCallCount { get; private set; }
        public Func<RegistryDiscoverPackageUpdatesRequest, IReadOnlyList<RegistryPackageUpdateObservation>>? Discovery { get; init; }

        public Task<IReadOnlyList<RegistryPackageUpdateObservation>?> DiscoverUpdatesAsync(RegistryDiscoverPackageUpdatesRequest request, CancellationToken token)
        {
            ResolveUpdatesCallCount++;
            return Task.FromResult(Discovery?.Invoke(request));
        }

        public Task<IReadOnlyList<RegistryPackageSummary>> SearchAsync(string? query, int skip, int take, RegistrySearchSort sort, CancellationToken token)
            => throw new NotSupportedException();
        public Task<RegistryPackageDetails?> GetPackageAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task<RegistryPackageDetails?> GetPackageOverviewAsync(string id, string? version, string rid, CancellationToken token) => throw new NotSupportedException();
        public Task<RegistryPackageVersionDetails?> GetVersionAsync(string id, string version, CancellationToken token) => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }

    private sealed class FakeRuntimeApiClient(IReadOnlyList<InstalledPackageDescriptor>? installedPackages = null) : IRuntimePackageUpdateClient
    {
        private readonly IReadOnlyList<InstalledPackageDescriptor> _installedPackages = installedPackages ?? [];

        public IReadOnlyList<RegistryPackageUpdate> Updates { get; set; } = [];

        public bool PlanSuccess { get; set; } = true;

        public bool ThrowOnResolveUpdates { get; set; }

        public List<RuntimeRegistryPackageBatchRequest> PlanRequests { get; } = [];
        public Func<RuntimeRegistryPackageBatchRequest, RuntimeRegistryResolveInstallPlanResponse>? Plan { get; init; }
        public Func<Task<IReadOnlyList<RuntimePackageUpdateObservation>?>>? Discovery { get; init; }
        public Task<IReadOnlyList<RuntimePackageUpdateObservation>?> DiscoverPackageUpdatesAsync(CancellationToken token)
            => Discovery?.Invoke() ?? Task.FromResult<IReadOnlyList<RuntimePackageUpdateObservation>?>(null);

        public Task<RuntimeRegistryResolveInstallPlanResponse> ResolveRegistryPackagePlanAsync(RuntimeRegistryPackageBatchRequest request, CancellationToken cancellationToken = default)
        {
            if (ThrowOnResolveUpdates) throw new InvalidOperationException("registry unavailable");
            PlanRequests.Add(request);
            if (Plan is not null) return Task.FromResult(Plan(request));
            return Task.FromResult(new RuntimeRegistryResolveInstallPlanResponse(
                PlanSuccess,
                Updates.Select(update => new RuntimeRegistryPackageInstallPlanItem(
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
                PlanSuccess ? [] : ["Registry is not reachable."],
                [],
                []));
        }

        public Task<IReadOnlyList<InstalledPackageDescriptor>> GetInstalledPackagesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(_installedPackages);

        public void Dispose()
        {
        }
    }
}
