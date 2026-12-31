using System.IO.Compression;
using Microsoft.Extensions.Logging.Abstractions;
using Sunder.Core.TestSupport;
using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.LocalState;
using Xunit;
using static Sunder.Runtime.Host.TestSupport.ActivePolicyTestContext;

namespace Sunder.Runtime.Host.Tests;

public sealed class InstalledPackagePolicyTests
{
    [Fact]
    public async Task NewBootRestoresEnabledPackagesOfflineIncludingLegacyDeniedRecords()
    {
        using var policy = new ActivePolicyTestContext();
        RuntimeLocalState.EnsureInitialized(policy.Paths.RootPath);
        var store = new InstalledPackageStore(policy.Paths);
        var agent = Package(policy, "example.agent");
        var extension = Package(policy, "example.extension", [new(agent.PackageId, ">=1.0.0")]);
        var disabled = Package(policy, "example.disabled") with { IsEnabled = false };
        policy.Response = request => Allowed(request) with
        {
            Packages = request.Packages.Select(subject => new RegistryPackagePolicyDecision(subject,
                "SecurityBlocked", "Listed", "Denied", PackagePolicyErrorCodes.SecurityBlocked, "Blocked.", [])).ToArray(),
        };
        await policy.RefreshAsync([InstalledPackagePolicyRecord.Subject(agent)]);
        var legacy = Assert.Single(await policy.Cache.CaptureInstalledAsync([agent], default));
        Assert.True(legacy.Policy!.IsBlocked);
        await store.WriteAsync([legacy, extension, disabled]);
        policy.Clock.Value = policy.Clock.Value with { BootSessionId = "next-boot" };
        policy.Clock.Advance(TimeSpan.FromDays(91));
        policy.Send = (_, _) => throw new InvalidOperationException("Local execution contacted the Registry.");

        var coordinator = new PackageStoreCoordinator(policy.Paths, store, new(policy.Paths), packagePolicies: policy.Cache);
        var host = new RuntimePackageSessionTestHost(NullLogger<RuntimePackageSessionTestHost>.Instance,
            store, new(policy.Paths), new(), coordinator);
        try
        {
            await coordinator.InitializeAsync();
            var restored = await host.LoadInstalledPackagesAsync();
            Assert.True(restored.Success, restored.Message);
            Assert.Equal([agent.PackageId, extension.PackageId], host.ActiveSession.LoadedPackageMap.Keys.Order());
            Assert.Equal(PackageReadinessState.Disabled, host.ActiveSession.SessionPackageMap[disabled.PackageId].Readiness);
            Assert.Null((await store.ToDescriptorAsync(legacy)).PolicyErrorCode);
        }
        finally { await host.ShutdownAsync(); }
    }

    [Fact]
    public async Task LocalArchiveRetainsFullSourceIdentityWithoutRegistryEvidence()
    {
        using var policy = new ActivePolicyTestContext();
        RuntimeLocalState.EnsureInitialized(policy.Paths.RootPath);
        policy.Send = (_, _) => throw new InvalidOperationException("Local installation contacted the Registry.");
        var store = new InstalledPackageStore(policy.Paths);
        var coordinator = new PackageStoreCoordinator(policy.Paths, store, new(policy.Paths), packagePolicies: policy.Cache);
        using var authoring = TemporaryDirectoryScope.Create("sunder-local-archive");
        var source = authoring.GetPath("source");
        CanonicalPackageTestBuilder.WriteExplodedPackage(source, "example.local", "1.0.0", typeof(PackageSessionOverlayTestPackageModule).Assembly.Location,
            runtimeIdentifiers: SunderPackageFormat.SupportedRuntimeIdentifiers);
        var original = CanonicalPackageTestBuilder.CreateInstalledRecord(source, "example.local", "1.0.0");
        var bindings = original.ExecutionRuntimeBindings.Where(binding => binding.Rid == PackageTargetSelection.GetCurrentRuntimeIdentifier()).ToArray();
        var archive = authoring.GetPath("package.sunderpkg");
        ZipFile.CreateFromDirectory(source, archive);
        var result = await coordinator.ExecuteAsync([new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archive, ExecutionRuntimeBindings: bindings)]);
        Assert.True(result.Success, result.Message);
        var installed = Assert.Single(await store.ListAsync());
        Assert.Equal(InstalledPackageSourceKind.LocalArchive, installed.Provenance.SourceKind);
        Assert.Equal(original.ContentIdentity, installed.SourcePackageContentIdentity);
        Assert.NotEqual(installed.ContentIdentity, installed.SourcePackageContentIdentity);
        Assert.Null(installed.Policy);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task DiskInstallChecksImportsAndRestoresReviewedGraphOffline(bool optional, bool platform)
    {
        using var fixture = new DevelopmentImportAuthorityTests.Fixture(optional: optional, platform: platform) { Offline = true };
        var inputs = await fixture.LocalInputs();
        var paths = fixture.Policy.Paths;
        var store = new InstalledPackageStore(paths);
        var coordinator = new PackageStoreCoordinator(paths, store, new(paths), packagePolicies: fixture.Policy.Cache);
        var archive = fixture.Temp.GetPath("consumer.sunderpkg");
        await SunderArchive.WriteDeterministicAsync(fixture.Folder, archive);
        var install = new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archive);
        if (!optional || platform)
        {
            var missing = await Assert.ThrowsAsync<InvalidDataException>(() => coordinator.ExecuteAsync([install]));
            Assert.False(coordinator.HasPreparedStages);
            Assert.Empty(await store.ListAsync());
            if (platform)
            {
                // The selected owner also exports a platform contract absent from the consumer.
                Assert.StartsWith(PackagePolicyErrorCodes.PolicyRequired, missing.Message);
                Assert.Contains("example.local", missing.Message);
                Assert.Contains("example.authority", missing.Message);
                Assert.Contains("1 of 2", missing.Message);
                Assert.Contains("sunder dev package prepare-imports", missing.Message);
                Assert.Contains("--candidate", missing.Message);
                Assert.Contains("--platform-catalog", missing.Message);
                Assert.DoesNotContain(fixture.Folder, missing.Message);
            }
            else Assert.DoesNotContain("prepare-imports", missing.Message);
        }
        if (!optional)
        {
            // An installed package with the right ID/version must still implement the reviewed surface.
            var incompatible = CanonicalPackageTestBuilder.WriteExplodedPackage(fixture.Temp.GetPath("incompatible"),
                "example.authority", "1.0.0", typeof(DevelopmentImportAuthorityTests).Assembly.Location, roles: ["app"]);
            var incompatibleArchive = fixture.Temp.GetPath("incompatible.sunderpkg");
            await SunderArchive.WriteDeterministicAsync(incompatible, incompatibleArchive);
            var initial = await coordinator.ExecuteAsync([new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: incompatibleArchive)]);
            Assert.True(initial.Success, initial.Message);
            var previousCatalog = await File.ReadAllBytesAsync(paths.StateFilePath);
            await Assert.ThrowsAsync<InvalidDataException>(() => coordinator.ExecuteAsync([install]));
            Assert.Equal(previousCatalog, await File.ReadAllBytesAsync(paths.StateFilePath));
            Assert.False(coordinator.HasPreparedStages);
            var owner = CanonicalPackageTestBuilder.CreateInstalledRecord(fixture.Temp.GetPath("local-authority"), "example.authority", "1.0.0");
            var result = await coordinator.ExecuteAsync([new PackageStoreMutation(PackageStoreMutationKind.Upgrade, owner.PackageId, Reinstall: true,
                ArchiveFilePath: Assert.Single(inputs.CandidateArchives), ExecutionRuntimeBindings: owner.ExecutionRuntimeBindings), install]);
            Assert.True(result.Success, result.Message);
            var workingCatalog = await File.ReadAllBytesAsync(paths.StateFilePath);
            var incompatibleReplacement = new PackageStoreMutation(PackageStoreMutationKind.Upgrade, owner.PackageId, incompatibleArchive, Reinstall: true);
            await Assert.ThrowsAsync<InvalidDataException>(() => coordinator.ExecuteAsync([incompatibleReplacement]));
            Assert.Equal(workingCatalog, await File.ReadAllBytesAsync(paths.StateFilePath));
            Assert.False(coordinator.HasPreparedStages);
        }
        else
        {
            if (platform) await fixture.Preparation.PrepareAsync(inputs, default);
            var result = await coordinator.ExecuteAsync([install]);
            Assert.True(result.Success, result.Message);
            Assert.Empty(Assert.Single(await store.ListAsync()).DependsOn);
            var owner = CanonicalPackageTestBuilder.CreateInstalledRecord(fixture.Temp.GetPath("local-authority"), "example.authority", "1.0.0");
            var added = await coordinator.ExecuteAsync([new PackageStoreMutation(PackageStoreMutationKind.Install,
                ArchiveFilePath: Assert.Single(inputs.CandidateArchives), ExecutionRuntimeBindings: owner.ExecutionRuntimeBindings)]);
            Assert.True(added.Success, added.Message);
            Assert.Equal(owner.PackageId, Assert.Single((await store.GetAsync("example.local"))!.DependsOn).PackageId);
            var disabled = await coordinator.ExecuteAsync([new PackageStoreMutation(PackageStoreMutationKind.Disable, owner.PackageId)]);
            Assert.True(disabled.Success, disabled.Message);
            Assert.Contains("example.local", disabled.ImpactedPackageIds);
            Assert.False((await store.GetAsync(owner.PackageId))!.IsEnabled);
        }

        var consumer = (await store.ListAsync()).Single(package => package.PackageId == "example.local");
        Assert.True(consumer.LocalImports!.IsLocal);
        Assert.Equal(platform ? 1 : 0, consumer.LocalImports.Catalogs.Count);
        Assert.Single(consumer.LocalImports.Inventories);
        Assert.Equal(optional, consumer.DependsOn.Count == 0);
        Assert.Null(consumer.Policy);
        Assert.Null(consumer.Compatibility);
        fixture.Policy.Clock.Advance(TimeSpan.FromDays(91));
        var host = new RuntimePackageSessionTestHost(NullLogger<RuntimePackageSessionTestHost>.Instance, new(paths), new(paths));
        try
        {
            var restored = await host.LoadInstalledPackagesAsync();
            Assert.True(restored.Success, string.Join(" | ", restored.Errors));
            var source = host.GetActiveRuntimePackageSources().Single(package => package.PackageId == consumer.PackageId);
            Assert.Equal(!optional, PackageCompatibilityAuthority.DevelopmentUseEnabled(source, "app", "example.api", "1.0.0"));
            Assert.Equal(0, fixture.Requests);
        }
        finally { await host.ShutdownAsync(); }
    }

    [Fact]
    public async Task DiskInstallRejectsMissingRequiredProviderEvenWhenTheImportedPackageIsOptional()
    {
        using var fixture = new DevelopmentImportAuthorityTests.Fixture(optional: true, required: true) { Offline = true };
        var paths = fixture.Policy.Paths;
        var store = new InstalledPackageStore(paths);
        var host = new RuntimePackageSessionTestHost(NullLogger<RuntimePackageSessionTestHost>.Instance, store, new(paths));
        try
        {
            await host.InitializeAsync();
            var archive = fixture.Temp.GetPath("consumer.sunderpkg");
            await SunderArchive.WriteDeterministicAsync(fixture.Folder, archive);
            var denied = await Assert.ThrowsAsync<RuntimeRequiredProviderException>(() => host.InstallPackageFromRuntimePathAsync(archive));
            Assert.Equal(RpcReadinessErrorCodes.RequiredProviderUnsatisfied, denied.Code);
            Assert.Equal(fixture.Contract.ContractId, Assert.Single(denied.Predicates).Contract.ContractId);
            Assert.Empty(await store.ListAsync());
            Assert.Equal(0, fixture.Requests);
        }
        finally { await host.ShutdownAsync(); }
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("clock")]
    [InlineData("expiry")]
    public async Task ReviewedRegistryTransactionStillRejectsChangedAuthority(string change)
    {
        using var policy = new ActivePolicyTestContext();
        var package = Package(policy, "example.distribution");
        var subject = InstalledPackagePolicyRecord.Subject(package);
        await policy.RefreshAsync([subject]);
        var expected = Assert.Single(await policy.Cache.CaptureInstalledAsync([package], default)).Policy!;
        Assert.True(await policy.Cache.ExecuteUnderAuthorityFenceAsync([expected], _ => Task.FromResult(true), default));
        if (change == "revision") policy.Response = request => Allowed(request, 2);
        if (change == "clock") await policy.Cache.InvalidateClockAsync(Origin);
        if (change == "expiry") policy.Clock.Advance(TimeSpan.FromHours(24));
        await policy.RefreshAsync([subject]);
        await Assert.ThrowsAsync<PackagePolicyDeniedException>(() => policy.Cache.ExecuteUnderAuthorityFenceAsync<bool>([expected],
            _ => throw new InvalidOperationException("A stale Registry transaction was applied."), default));
    }

    private static InstalledPackageRecord Package(ActivePolicyTestContext policy, string id, IReadOnlyList<InstalledPackageDependencyRecord>? dependencies = null)
    {
        var path = policy.Paths.GetInstalledPackagePath(id, "1.0.0");
        CanonicalPackageTestBuilder.WriteExplodedPackage(path, id, "1.0.0", typeof(PackageSessionOverlayTestPackageModule).Assembly.Location, dependencies: dependencies);
        var package = CanonicalPackageTestBuilder.CreateInstalledRecord(path, id, "1.0.0", dependencies: dependencies);
        return package with { Provenance = new(InstalledPackageSourceKind.Registry, InstalledPackageVersionPolicy.ExplicitVersion, Origin + "/", id,
            RequestedVersion: "1.0.0", SourceIdentity: package.ContentIdentity) };
    }
}
