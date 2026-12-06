using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Xunit;
using static Sunder.Runtime.Host.TestSupport.ActivePolicyTestContext;

namespace Sunder.Runtime.Host.Tests;

public sealed class RegistryPackagePolicySynchronizerTests
{
    [Fact]
    public void BatchBoundNeverSplitsAPackageFromItsPlatformDependencies()
    {
        var inputs = Enumerable.Range(0, 129).Select(index => new PackagePolicySubjects(Origin,
            [new("example.package" + index, "1.0.0", Hash("package-" + index))], [Platform])).ToArray();
        var batches = RegistryPackagePolicySynchronizer.Batches(Origin, inputs).ToArray();
        Assert.Equal(2, batches.Length);
        Assert.Equal(128, batches[0].Packages.Count);
        Assert.Single(batches[1].Packages);
        Assert.All(batches, batch => Assert.Equal(Platform, Assert.Single(batch.Platforms)));
    }

    [Fact]
    public async Task PlanRefreshRejectsChangedPolicyRatherThanQuietlyUsingNewerResolutionAuthority()
    {
        using var policy = new ActivePolicyTestContext();
        var sample = await policy.FetchAsync();
        using var synchronizer = new RegistryPackagePolicySynchronizer(policy.Client, policy.Cache);
        var plan = new RegistryResolveInstallPlanResponse(true,
            [new(ActivePolicyTestContext.Package.PackageId, null, "1.0.0", ActivePolicyTestContext.Package.PackageContentIdentity, RegistryPackageActionKinds.PackageInstall, null, [], [], [])], [], [], [], [])
        {
            PackagePolicy = sample.Response.PackagePolicy,
            ResolutionPolicy = new(sample.Response.PackagePolicy, [], [], [], []),
        };
        await synchronizer.RefreshPlanAsync(Origin, plan, default);
        policy.Response = request => Allowed(request, 2);
        Assert.Equal(PackagePolicyErrorCodes.PlanStale,
            (await Assert.ThrowsAsync<PackagePolicyDeniedException>(() => synchronizer.RefreshPlanAsync(Origin, plan, default))).Code);
        policy.Response = request => Allowed(request, 3) with
        {
            Packages = [new(ActivePolicyTestContext.Package, "SecurityBlocked", "Listed", "Denied", PackagePolicyErrorCodes.SecurityBlocked, "Blocked", [])],
        };
        Assert.Equal(PackagePolicyErrorCodes.SecurityBlocked,
            (await Assert.ThrowsAsync<PackagePolicyDeniedException>(() => synchronizer.RefreshPlanAsync(Origin, plan, default))).Code);
    }
}
