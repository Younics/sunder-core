using Microsoft.Extensions.DependencyInjection;
using Sunder.App.Services;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.LocalState;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Compatibility;
using Xunit;
using static Sunder.Runtime.Host.TestSupport.ExecutionRuntimeFixture;

namespace Sunder.App.Integration.Tests;

public sealed class RegistryCombinedApprovalTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedReviewedUpdatesCommitInOrderAndFulfilledBulkRootsOnlyNeedReviewForChangedTracking(bool pinFirst)
    {
        const string origin = "https://registry.example/";
        const string version = "1.0.1";
        await using var fixture = await ManagementFixture.CreateAsync(timeProvider: TimeProvider.System);
        var runtime = await fixture.EnsureAndBindPackageAsync("queue.first");
        await fixture.AddBoundPackageAsync("queue.second", runtime);
        await fixture.AddBoundPackageAsync("queue.pin", runtime);
        var catalog = (await fixture.InstalledPackages.ListAsync()).Select(package => package with { Provenance = package.PackageId == "queue.pin"
            ? new(InstalledPackageSourceKind.Registry, InstalledPackageVersionPolicy.ExplicitVersion, origin, package.PackageId,
                RequestedVersion: package.Version, SourceIdentity: package.ContentIdentity)
            : new(InstalledPackageSourceKind.Registry, InstalledPackageVersionPolicy.FollowTag, origin, package.PackageId,
                RequestedTag: "stable", VersionRange: ">=1.0.0 <2.0.0", SourceIdentity: package.ContentIdentity) }).ToArray();
        await fixture.InstalledPackages.WriteAsync(catalog);
        var roots = catalog.Where(package => package.Provenance.VersionPolicy == InstalledPackageVersionPolicy.FollowTag).ToArray();
        var registry = fixture.Provider.GetRequiredService<PackagePolicyHandler>();
        var first = await ConfigureReviewedPackageAsync(fixture, registry, roots[0], origin, version, new('e', 64));
        var second = await ConfigureReviewedPackageAsync(fixture, registry, roots[1], origin, version, new('f', 64));
        registry.Artifacts = first.ContentByUrl.Concat(second.ContentByUrl).ToDictionary();
        var authority = new Uri(origin).GetLeftPart(UriPartial.Authority);
        registry.PlansByOrigin[authority] = registry.PlansByOrigin[authority] with { Items = [first.PlanItem, second.PlanItem] };
        registry.ResolveSelection = (selection, publication) => publication with { Items = selection.Packages.Select(root =>
        {
            var item = publication.Items.Single(candidate => candidate.PackageId == root.PackageId);
            var installed = selection.InstalledPackages.Single(package => package.PackageId == root.PackageId);
            return installed.Version == item.Version
                ? item with { CurrentVersion = item.Version, Artifacts = [], ActionKind = RegistryPackageActionKinds.Keep } : item;
        }).ToArray() };

        await using var app = await StartOfficialAdoptionHttpAsync(fixture);
        using var transport = new RuntimeClientTransport(() => new RuntimeConnectionInfo(new Uri(Assert.Single(app.Urls)), "management-test-token"));
        using var client = new RuntimeApiClient(transport);
        using var marketplace = new RegistryApiClient(new Uri(origin));
        await using var queue = new BackgroundTaskQueueService(maxParallelism: 1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Enqueue(new("Earlier job", PackageOperationService.PackageStoreGroupKey, BackgroundTaskIndicator.Packages,
            BackgroundTaskConcurrencyMode.SequentialWithinGroup, true, context => release.Task.WaitAsync(context.CancellationToken)));
        var prompts = 0;
        using var service = new RegistryPackageInstallService((review, _) =>
        {
            if (review.ChangesSinceApproval.Count != 0)
            {
                Assert.True(pinFirst);
                Assert.Contains(review.ChangesSinceApproval, change => change.Contains(roots[0].PackageId) && change.Contains("pinned"));
            }
            Assert.NotNull(review.Plan.QueueReview);
            Assert.DoesNotContain(review.Plan.Items, item => item.PackageId == "queue.pin");
            prompts++;
            return Task.FromResult(true);
        }, queue);
        var completions = new List<Task<PackageInstallationCompletion>>();
        var applied = new List<RegistryPackageInstallExecutionResult>();
        try
        {
            foreach (var id in roots.Select(root => (string?)root.PackageId).Append(null))
            {
                var prepared = pinFirst && id == roots[0].PackageId
                    ? await service.PreparePackageAsync(id, version, null, false, false, marketplace, client, timeout.Token)
                    : await service.PrepareUpdateAsync(id, client, timeout.Token, selectedVersion: id is null ? null : version);
                Assert.NotNull(prepared);
                var title = id ?? "Update All";
                completions.Add(service.EnqueuePrepared(prepared, title,
                    new(id, id is null ? PackageOperationKind.UpdateAll : PackageOperationKind.UpdateMarketplace, title), timeout.Token,
                    () => ValueTask.CompletedTask, (_, result) => { applied.Add(result); return Task.CompletedTask; }).Completion);
            }
            Assert.Equal(3, prompts);
            Assert.Equal(0, registry.Downloads);
            release.SetResult();
            Assert.All(await Task.WhenAll(completions).WaitAsync(timeout.Token), job => Assert.True(job.Success, job.Failure?.Message));
            Assert.Equal(pinFirst ? 4 : 3, prompts);
            Assert.Equal(roots.Select(root => root.PackageId), applied.Take(2).Select(result => Assert.Single(result.ImpactedPackageIds)));
            Assert.Empty(applied[2].ImpactedPackageIds);
            Assert.Equal((pinFirst ? roots.Skip(1) : roots).Select(package => package.PackageId), applied[2].PlanItems.Select(item => item.PackageId));
            Assert.All(applied[2].PlanItems, item => Assert.Equal(RegistryPackageActionKinds.Keep, item.ActionKind));
            Assert.Equal(registry.Artifacts.Count, registry.Downloads);
            Assert.Single(registry.Discoveries);
            var finalCatalog = await fixture.InstalledPackages.ListAsync();
            foreach (var root in roots)
            {
                var installed = finalCatalog.Single(package => package.PackageId == root.PackageId);
                Assert.Equal(version, installed.Version);
                if (pinFirst && root == roots[0])
                    Assert.Equal((InstalledPackageVersionPolicy.ExplicitVersion, version), (installed.Provenance.VersionPolicy, installed.Provenance.RequestedVersion));
                else
                    Assert.Equal(("stable", root.Provenance.VersionRange), (installed.Provenance.RequestedTag, installed.Provenance.VersionRange));
            }
            var pin = catalog.Single(package => package.PackageId == "queue.pin");
            Assert.Equal(pin.Provenance, finalCatalog.Single(package => package.PackageId == pin.PackageId).Provenance);
        }
        finally
        {
            timeout.Cancel();
            release.TrySetResult();
            await Task.WhenAll(completions).WaitAsync(TimeSpan.FromSeconds(10));
            await fixture.PackageLifecycle.ShutdownAsync(fixture.Provider.GetRequiredService<PackageSessionLifecycleService>());
            await app.StopAsync();
        }
    }

    [Theory]
    [InlineData("update-one", false)]
    [InlineData("update-one", true)]
    [InlineData("update-all", false)]
    [InlineData("update-all", true)]
    [InlineData("adoption", false)]
    [InlineData("adoption", true)]
    public async Task RegistryCombinedApproval_ActualAppQueueReceivesCompleteEvidenceBeforeRuntimeOrPackageAcquisition(string operation, bool missingRuntime)
    {
        await using var fixture = await ManagementFixture.CreateAsync(timeProvider: TimeProvider.System);
        var originalRuntime = await fixture.EnsureAndBindPackageAsync("combined.package");
        const string origin = "https://registry.example/";
        var original = Assert.Single(await fixture.InstalledPackages.ListAsync());
        if (operation != "adoption")
        {
            original = original with { Provenance = new(InstalledPackageSourceKind.Registry, InstalledPackageVersionPolicy.FollowTag,
                origin, original.PackageId, RequestedTag: "stable", SourceIdentity: original.SourcePackageContentIdentity ?? original.ContentIdentity) };
            await fixture.InstalledPackages.WriteAsync([original]);
        }
        await fixture.AddBoundPackageAsync("preserved.pin", originalRuntime);
        var pinned = (await fixture.InstalledPackages.ListAsync()).Single(package => package.PackageId == "preserved.pin");
        pinned = pinned with { Provenance = new(InstalledPackageSourceKind.Registry, InstalledPackageVersionPolicy.ExplicitVersion,
            origin, pinned.PackageId, RequestedVersion: pinned.Version, SourceIdentity: pinned.SourcePackageContentIdentity ?? pinned.ContentIdentity) };
        await fixture.InstalledPackages.WriteAsync([original, pinned]);
        var registry = fixture.Provider.GetRequiredService<PackagePolicyHandler>();
        var published = await ConfigureReviewedPackageAsync(fixture, registry, original, origin, "1.0.1", new('e', 64));
        if (missingRuntime)
        {
            fixture.CorruptInstalledContent(originalRuntime);
            fixture.Handler.Version = "10.0.2";
            fixture.Handler.ArchiveBytes = fixture.CreateArchiveBytes("10.0.2", 0x43);
        }
        fixture.Handler.Operations.Clear();
        var releaseDownload = fixture.Handler.BlockNextDownload();
        await using var app = await StartOfficialAdoptionHttpAsync(fixture);
        using var transport = new RuntimeClientTransport(() => new RuntimeConnectionInfo(new Uri(Assert.Single(app.Urls)), "management-test-token"));
        using var client = new RuntimeApiClient(transport);
        await using var queue = new BackgroundTaskQueueService(maxParallelism: 1);
        var shown = new TaskCompletionSource<RegistryPackageChangePreflight>(TaskCreationOptions.RunContinuationsAsynchronously);
        var approve = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompts = 0;
        using var service = new RegistryPackageInstallService((review, _) =>
        {
            prompts++;
            shown.TrySetResult(review);
            return approve.Task;
        }, queue);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var execution = operation switch
        {
            "update-one" => service.UpdatePackageAsync(original.PackageId, client, cancellationToken: timeout.Token),
            "update-all" => service.UpdateAllAsync(client, cancellationToken: timeout.Token),
            _ => service.AdoptPackageSourceAsync(original.PackageId, new Uri(origin), client, cancellationToken: timeout.Token),
        };
        try
        {
            await Task.WhenAny(shown.Task, execution).WaitAsync(timeout.Token);
            if (!shown.Task.IsCompleted) Assert.Fail((await execution).Message);
            var review = await shown.Task.WaitAsync(timeout.Token);
            if (operation == "update-all")
            {
                var discovery = Assert.Single(registry.Discoveries);
                Assert.Equal(original.PackageId, Assert.Single(discovery.Selection.Packages).PackageId);
                Assert.Equal(pinned.PackageId, Assert.Single(discovery.PinnedPackageIds));
            }
            else Assert.Empty(registry.Discoveries);
            Assert.Empty(queue.ListTasks());
            Assert.Equal(0, registry.Downloads);
            Assert.DoesNotContain("download", fixture.Handler.Operations);
            Assert.Equal(published.PlanItem.PackageContentIdentity, Assert.Single(review.Plan.Items).PackageContentIdentity);
            var consent = Assert.Single(review.Plan.RequiredCapabilityConsents);
            Assert.Contains(SunderSdkCapabilities.DockerEnvironmentV1, consent.Capabilities);
            var expectedFingerprint = new string('e', 64);
            if (operation != "adoption")
            {
                var preview = await client.UpdateRegistryPackagesAsync(new RuntimeRegistryUpdateRequest(
                    PackageId: operation == "update-one" ? original.PackageId : null, DryRun: true)
                { ReviewDependents = true }, timeout.Token);
                Assert.Equal(!missingRuntime, preview.Success);
                if (missingRuntime) Assert.Equal(RuntimeRegistryErrorCode.RuntimePrerequisitesRequired, preview.ErrorCode);
                var boundFingerprint = Assert.Single(preview.PlanExpectations).ExpectedResolutionFingerprint;
                Assert.True(PackageSensitiveCapabilityPolicy.IsSha256(boundFingerprint));
                Assert.NotEqual(expectedFingerprint, boundFingerprint);
                expectedFingerprint = boundFingerprint;
            }
            Assert.Equal(new RuntimeRegistryPackagePlanExpectation(origin, false, expectedFingerprint), Assert.Single(review.ExpectedPlans));
            Assert.Equal(!missingRuntime, review.Plan.RuntimePrerequisites!.Satisfied);
            Assert.Equal(!missingRuntime, Assert.Single(review.ExecutionRuntimes).AlreadyInstalled);
            var sourceFingerprint = review.Plan.RuntimePrerequisites.SourceFingerprint;
            approve.TrySetResult(true);
            if (missingRuntime)
            {
                await Task.WhenAny(fixture.Handler.DownloadEntered, execution).WaitAsync(timeout.Token);
                if (!fixture.Handler.DownloadEntered.IsCompleted) Assert.Fail((await execution).Message
                    + "; official requests: " + string.Join(", ", fixture.Handler.Operations));
                await fixture.Handler.DownloadEntered.WaitAsync(timeout.Token);
                var jobs = queue.ListTasks();
                Assert.Equal(2, jobs.Count);
                Assert.Equal(BackgroundTaskState.Queued, Assert.Single(jobs, job => job.Metadata["sunder.installationPhase"] == "package").State);
                Assert.Equal(0, registry.Downloads);
                var waiting = (await fixture.InstalledPackages.ListAsync()).Single(package => package.PackageId == original.PackageId);
                Assert.Equal(original.Version, waiting.Version);
                Assert.Equal(original.ContentIdentity, waiting.ContentIdentity);
                Assert.Equal(original.Provenance, waiting.Provenance);
                releaseDownload.TrySetResult();
            }
            var result = await execution.WaitAsync(timeout.Token);
            Assert.True(result.Success, result.Message + string.Join("; ", result.Errors));
            Assert.Equal(1, prompts);
            Assert.Equal(missingRuntime ? 2 : 1, queue.ListTasks().Count);
            Assert.All(queue.ListTasks(), job => Assert.Equal(BackgroundTaskState.Completed, job.State));
            var packages = await fixture.InstalledPackages.ListAsync();
            var updated = packages.Single(package => package.PackageId == original.PackageId);
            Assert.Equal("1.0.1", updated.Version);
            Assert.Equal(published.PlanItem.PackageContentIdentity, updated.SourcePackageContentIdentity);
            Assert.Equal(origin, updated.Provenance.RegistryOrigin);
            Assert.Equal(operation == "adoption" ? "latest" : "stable", updated.Provenance.RequestedTag);
            Assert.Equal(InstalledPackageVersionPolicy.FollowTag, updated.Provenance.VersionPolicy);
            Assert.Contains(updated.CapabilityGrants, grant => grant.Capability == SunderSdkCapabilities.DockerEnvironmentV1
                && grant.PackageVersion == updated.Version && grant.ManifestSha256 == consent.ManifestSha256);
            Assert.Equal(missingRuntime ? "10.0.2" : originalRuntime.Identity.VendorVersion, Assert.Single(updated.ExecutionRuntimeBindings).Runtime.VendorVersion);
            var retainedPin = packages.Single(package => package.PackageId == pinned.PackageId);
            Assert.Equal(pinned.Version, retainedPin.Version);
            Assert.Equal(pinned.ContentIdentity, retainedPin.ContentIdentity);
            Assert.Equal(pinned.Provenance, retainedPin.Provenance);
            Assert.True(registry.Downloads > 0);
            Assert.All(registry.PlansRequested, request =>
            {
                var selected = Assert.Single(request.Packages);
                Assert.Equal(original.PackageId, selected.PackageId);
                Assert.Null(selected.Version);
                Assert.Equal(operation == "adoption" ? "latest" : "stable", selected.Tag);
                Assert.Equal(operation == "adoption", request.Reinstall);
            });
            Assert.True(PackageSensitiveCapabilityPolicy.IsSha256(sourceFingerprint));
            if (operation == "update-one" && !missingRuntime)
            {
                // Registry Keep carries no artifact rows. Only a matching verified local acquisition
                // can replace reviewed downloads; older records can still be kept in their own review.
                var response = registry.PlansByOrigin[new Uri(origin).GetLeftPart(UriPartial.Authority)];
                registry.PlansByOrigin[new Uri(origin).GetLeftPart(UriPartial.Authority)] = response with
                {
                    Items = [published.PlanItem with { CurrentVersion = updated.Version, ActionKind = RegistryPackageActionKinds.Keep, Artifacts = [] }],
                };
                var request = new RuntimeRegistryPackageBatchRequest(origin, [new(updated.PackageId, updated.Version, [])]);
                var kept = await client.ResolveRegistryPackagePlanAsync(request, timeout.Token);
                Assert.True(kept.Success, string.Join("; ", kept.Errors));
                Assert.Empty(kept.RequiredCapabilityConsents);
                Assert.Equal(sourceFingerprint, kept.RuntimePrerequisites!.SourceFingerprint);
                foreach (var differentAcquisition in new[]
                {
                    updated with { Provenance = updated.Provenance with { ProjectionFingerprint = null } },
                    updated with { Provenance = updated.Provenance with { ProjectionFingerprint = new('c', 64) } },
                    updated with { Provenance = updated.Provenance with { RegistryOrigin = "https://other.example/" }, Policy = null },
                    updated with { CapabilityGrants = [] },
                })
                {
                    await fixture.InstalledPackages.WriteAsync([differentAcquisition, retainedPin]);
                    var different = await client.ResolveRegistryPackagePlanAsync(request, timeout.Token);
                    Assert.True(different.Success, string.Join("; ", different.Errors));
                    Assert.NotEqual(sourceFingerprint, different.RuntimePrerequisites!.SourceFingerprint);
                }
            }
        }
        finally
        {
            approve.TrySetResult(false);
            releaseDownload.TrySetResult();
            await execution.WaitAsync(TimeSpan.FromSeconds(10));
            await fixture.PackageLifecycle.ShutdownAsync(fixture.Provider.GetRequiredService<PackageSessionLifecycleService>());
            await app.StopAsync();
        }
    }
}
