using Microsoft.Extensions.DependencyInjection;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.LocalState;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Compatibility;
using Xunit;

using static Sunder.Runtime.Host.TestSupport.ExecutionRuntimeFixture;

namespace Sunder.Runtime.Host.Tests;

public sealed partial class ExecutionRuntimeManagementServiceTests
{
    [Theory]
    [InlineData("source")]
    [InlineData("rid")]
    public async Task UpdateAll_MultiOriginMissingPreviewRetainsAggregateEvidenceAndStaleRejectionPayload(string drift)
    {
        await using var fixture = await ManagementFixture.CreateAsync();
        var runtime = await fixture.EnsureAndBindPackageAsync("first.package");
        await fixture.AddBoundPackageAsync("second.package", runtime);
        var packages = (await fixture.InstalledPackages.ListAsync()).Select(package => package with
        { Provenance = new(InstalledPackageSourceKind.Registry, InstalledPackageVersionPolicy.FollowTag,
            package.PackageId == "first.package" ? "https://registry.example/" : "https://second.example/", package.PackageId,
            RequestedTag: package.PackageId == "first.package" ? "stable" : "beta", SourceIdentity: package.SourcePackageContentIdentity ?? package.ContentIdentity,
            IncludePrerelease: package.PackageId == "second.package") }).ToArray();
        await fixture.InstalledPackages.WriteAsync(packages);
        var registry = fixture.Provider.GetRequiredService<PackagePolicyHandler>();
        var first = await ConfigureReviewedPackageAsync(fixture, registry, packages[0], packages[0].Provenance.RegistryOrigin!, "1.0.1", new('e', 64));
        var second = await ConfigureReviewedPackageAsync(fixture, registry, packages[1], packages[1].Provenance.RegistryOrigin!, "1.0.1", new('f', 64));
        registry.Artifacts = first.ContentByUrl.Concat(second.ContentByUrl).ToDictionary(pair => pair.Key, pair => pair.Value);
        fixture.CorruptInstalledContent(runtime);
        var orchestrator = fixture.Provider.GetRequiredService<RegistryPackageChangeOrchestrator>();
        var package = packages[0];
        var packagePreview = await orchestrator.ResolveAsync(new(package.Provenance.RegistryOrigin!,
            [new(package.PackageId, null, [], package.Provenance.RequestedTag)], package.Provenance.IncludePrerelease), default);
        Assert.True(packagePreview.Success, string.Join("; ", packagePreview.Errors));
        Assert.Single(registry.PlansRequested);
        var requirement = Assert.Single(packagePreview.RuntimePrerequisites!.Requirements);
        Assert.False(requirement.Satisfied);
        Assert.Equal(Assert.Single(packagePreview.RequiredCapabilityConsents).ManifestSha256, requirement.ManifestSha256);

        var preview = await orchestrator.UpdateAsync(new(DryRun: true), default);
        Assert.False(preview.Success);
        Assert.Equal(RuntimeRegistryErrorCode.RuntimePrerequisitesRequired, preview.ErrorCode);
        Assert.Contains("Settings → Package Runtimes", preview.Message, StringComparison.Ordinal);
        Assert.Equal(2, preview.PlanItems.Count);
        Assert.Equal(2, preview.PlanExpectations.Count);
        Assert.Equal(2, preview.RequiredCapabilityConsents.Count);
        Assert.Equal(2, preview.RuntimePrerequisites!.Requirements.Count);
        Assert.Contains(preview.PlanExpectations, plan => plan.RegistryOrigin == "https://second.example/" && plan.IncludePrerelease);
        var blocked = await orchestrator.UpdateAsync(new(ExpectedPlans: preview.PlanExpectations,
            CapabilityConsents: preview.RequiredCapabilityConsents)
        { RuntimePrerequisiteExpectation = new(preview.RuntimePrerequisites.SourceFingerprint, preview.RuntimePrerequisites.Rid) }, default);
        Assert.False(blocked.Success);
        Assert.Equal(RuntimeRegistryErrorCode.RuntimePrerequisitesRequired, blocked.ErrorCode);
        Assert.Equal(preview.PlanExpectations, blocked.PlanExpectations);
        Assert.Equal(2, blocked.RequiredCapabilityConsents.Count);
        Assert.Equal(preview.RuntimePrerequisites.SourceFingerprint, blocked.RuntimePrerequisites!.SourceFingerprint);
        var rejected = await orchestrator.UpdateAsync(new(ExpectedPlans: preview.PlanExpectations)
        { RuntimePrerequisiteExpectation = new(drift == "source" ? new('b', 64) : preview.RuntimePrerequisites.SourceFingerprint,
            drift == "rid" ? "wrong-rid" : preview.RuntimePrerequisites.Rid) }, default);
        Assert.False(rejected.Success);
        Assert.Equal(RuntimeRegistryErrorCode.StalePlan, rejected.ErrorCode);
        Assert.Equal(preview.PlanExpectations, rejected.PlanExpectations);
        Assert.Equal(preview.RuntimePrerequisites.SourceFingerprint, rejected.RuntimePrerequisites!.SourceFingerprint);
        Assert.Equal(2, rejected.RequiredCapabilityConsents.Count);
        Assert.Equal(0, registry.Downloads);
        Assert.True(PackageStorePolicy.CatalogBindingsEqual(packages, await fixture.InstalledPackages.ListAsync()));
    }

    [Fact]
    public async Task PinnedUpdate_NoEligibleSelectionHasExplicitEmptyReadyEvidenceAndMutatesNothing()
    {
        await using var fixture = await ManagementFixture.CreateAsync();
        await fixture.EnsureAndBindPackageAsync("pinned.package");
        var package = Assert.Single(await fixture.InstalledPackages.ListAsync());
        package = package with { Provenance = new(InstalledPackageSourceKind.Registry, InstalledPackageVersionPolicy.ExplicitVersion,
            "https://registry.example/", package.PackageId, RequestedVersion: package.Version, SourceIdentity: package.ContentIdentity) };
        await fixture.InstalledPackages.WriteAsync([package]);
        var orchestrator = fixture.Provider.GetRequiredService<RegistryPackageChangeOrchestrator>();
        var result = await orchestrator.UpdateAsync(new(PackageId: package.PackageId, DryRun: true), default);
        Assert.True(result.Success);
        Assert.Empty(result.PlanItems);
        Assert.Empty(result.PlanExpectations);
        Assert.Empty(result.RequiredCapabilityConsents);
        Assert.True(result.RuntimePrerequisites!.Success);
        Assert.True(result.RuntimePrerequisites.Satisfied);
        Assert.Empty(result.RuntimePrerequisites.Requirements);
        Assert.True(PackageSensitiveCapabilityPolicy.IsSha256(result.RuntimePrerequisites.SourceFingerprint));
        Assert.Equal([package.PackageId], result.SkippedPackageIds);
        Assert.Empty(fixture.Provider.GetRequiredService<PackagePolicyHandler>().PlansRequested);
        Assert.True(PackageStorePolicy.CatalogBindingsEqual([package], await fixture.InstalledPackages.ListAsync()));
    }

    [Fact]
    public async Task QueuedInstallReviewSeparatesReplacingAPinAndDisablingItsConsumerFromAcquisition()
    {
        const string origin = "https://registry.example/";
        await using var fixture = await ManagementFixture.CreateAsync();
        await fixture.EnsureAndBindPackageAsync("queue.owner");
        var owner = Assert.Single(await fixture.InstalledPackages.ListAsync());
        owner = owner with { Provenance = new(InstalledPackageSourceKind.Registry, InstalledPackageVersionPolicy.FollowTag,
            origin, owner.PackageId, RequestedTag: "stable", SourceIdentity: owner.ContentIdentity) };
        await fixture.InstalledPackages.WriteAsync([owner]);
        var registry = fixture.Provider.GetRequiredService<PackagePolicyHandler>();
        await ConfigureReviewedPackageAsync(fixture, registry, owner, origin, "1.0.1", new('e', 64));
        var changes = fixture.Provider.GetRequiredService<RegistryPackageChangeOrchestrator>();
        var request = new RuntimeRegistryPackageBatchRequest(origin, [new(owner.PackageId, null, [], "stable")])
            { IncludeQueueReview = true, ReviewDependents = true };
        var initial = await changes.ResolveAsync(request, default);
        Assert.True(initial.Success, string.Join("; ", initial.Errors));

        const string id = "queue.consumer";
        var path = fixture.Paths.GetInstalledPackagePath(id, "1.0.0");
        InstalledPackageDependencyRecord[] requiresOwner = [new(owner.PackageId, owner.Version)];
        CanonicalPackageTestBuilder.WriteExplodedPackage(path, id, "1.0.0", typeof(ManagementFixture).Assembly.Location,
            roles: ["app"], dependencies: requiresOwner);
        var consumer = CanonicalPackageTestBuilder.CreateInstalledRecord(path, id, "1.0.0", dependencies: requiresOwner);
        InstalledPackageRecord Pin(InstalledPackageRecord package) => package with
        {
            Provenance = new(InstalledPackageSourceKind.Registry, InstalledPackageVersionPolicy.ExplicitVersion,
                origin, package.PackageId, RequestedVersion: package.Version, SourceIdentity: package.ContentIdentity),
        };
        consumer = Pin(consumer);
        await fixture.InstalledPackages.WriteAsync([Pin(owner), consumer]);
        registry.ResolveSelection = (_, plan) => plan with { DependentChanges = [
            new(InstalledPackagePolicyRecord.Subject(consumer), owner.PackageId, RegistryDependentChange.Suspend)] };

        var rechecked = await changes.ResolveAsync(request, default);
        Assert.True(rechecked.Success, string.Join("; ", rechecked.Errors));
        Assert.NotEqual(initial.ResolutionFingerprint, rechecked.ResolutionFingerprint);
        Assert.Equal(initial.QueueReview!.Packages, rechecked.QueueReview!.Packages);
        var effects = rechecked.QueueReview.Impacts.Except(initial.QueueReview.Impacts).ToArray();
        Assert.Contains(effects, effect => effect.Description.Contains("change tracking from pin to 1.0.0 to follow stable"));
        Assert.Contains(effects, effect => effect.Description.Contains("disable queue.consumer 1.0.0"));
        Assert.Equal(0, registry.Downloads);
        Assert.True((await fixture.InstalledPackages.GetAsync(id))!.IsEnabled);
    }

    [Theory]
    [InlineData(false, RuntimeRegistryErrorCode.StalePlan)]
    [InlineData(true, RuntimeRegistryErrorCode.Conflict)]
    public async Task QueuedApprovalDoesNotCommitWhenAuthorityChangesAfterDownload(bool blocked, RuntimeRegistryErrorCode expected)
    {
        await using var fixture = await ManagementFixture.CreateAsync();
        const string origin = "https://registry.example/";
        await fixture.EnsureAndBindPackageAsync("queue.fenced");
        var package = Assert.Single(await fixture.InstalledPackages.ListAsync());
        package = package with { Provenance = new(InstalledPackageSourceKind.Registry, InstalledPackageVersionPolicy.FollowTag,
            origin, package.PackageId, RequestedTag: "stable", SourceIdentity: package.ContentIdentity) };
        await fixture.InstalledPackages.WriteAsync([package]);
        var registry = fixture.Provider.GetRequiredService<PackagePolicyHandler>();
        await ConfigureReviewedPackageAsync(fixture, registry, package, origin, "1.0.1", new('e', 64));
        var operations = fixture.Provider.GetRequiredService<RegistryPackageChangeOrchestrator>();
        var request = new RuntimeRegistryUpdateRequest(PackageId: package.PackageId, DryRun: true)
            { ReviewDependents = true, IncludeQueueReview = true };
        var reviewed = await operations.UpdateAsync(request, default);
        Assert.True(reviewed.Success, reviewed.Message);
        Assert.True(Assert.Single(reviewed.QueueReview!.Packages).Requested);
        registry.ResolveSelection = (_, plan) =>
        {
            if (registry.Downloads == 0) return plan;
            if (!blocked) return plan with { ResolutionFingerprint = new('b', 64) };
            registry.Deny = true;
            return plan;
        };
        var rejected = await operations.UpdateAsync(request with { DryRun = false,
            ExpectedPlans = reviewed.PlanExpectations, CapabilityConsents = reviewed.RequiredCapabilityConsents,
            RuntimePrerequisiteExpectation = new(reviewed.RuntimePrerequisites!.SourceFingerprint, reviewed.RuntimePrerequisites.Rid) }, default);
        Assert.False(rejected.Success);
        Assert.True(registry.Downloads > 0);
        Assert.Equal(expected, rejected.ErrorCode);
        if (blocked) Assert.Contains(PackagePolicyErrorCodes.SecurityBlocked, rejected.Message);
        Assert.False(rejected.RuntimeSessionApplied);
        Assert.Empty(rejected.ImpactedPackageIds);
        Assert.True(PackageStorePolicy.CatalogBindingsEqual([package], await fixture.InstalledPackages.ListAsync()));
    }
}
