using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Sunder.Package.Format;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Sdk.Compatibility;
using Xunit;

namespace Sunder.Runtime.Host.Tests;

[Collection(RuntimeProcessIntegrationCollection.Name)]
public sealed class SunderPackageArchiveInstallerTests
{
    [Fact]
    public async Task SensitiveCapabilityInstall_RequiresExactSourceManifestConsentAndPersistsActiveFence()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        var archivePath = CreatePackageArchive(
            root,
            "sensitive.package",
            "1.0.0",
            sensitiveDockerEnvironment: true);
        var consent = await ReadDockerConsentAsync(archivePath);

        var missing = await ExecuteAsync(
            paths,
            store,
            installer,
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archivePath));
        var stale = await ExecuteAsync(
            paths,
            store,
            installer,
            new PackageStoreMutation(
                PackageStoreMutationKind.Install,
                ArchiveFilePath: archivePath,
                CapabilityConsent: consent with { ManifestSha256 = new string('0', 64) }));
        var approved = await ExecuteAsync(
            paths,
            store,
            installer,
            new PackageStoreMutation(
                PackageStoreMutationKind.Install,
                ArchiveFilePath: archivePath,
                CapabilityConsent: consent));

        Assert.False(missing.Success);
        Assert.Contains("explicit sensitive capability consent", missing.Errors[0], StringComparison.OrdinalIgnoreCase);
        Assert.False(stale.Success);
        Assert.Empty((await store.ListAsync()).Where(package => package.PackageId == "sensitive.package").Skip(1));
        Assert.True(approved.Success, string.Join(Environment.NewLine, approved.Errors));
        var installed = Assert.Single(await store.ListAsync());
        var grant = Assert.Single(installed.CapabilityGrants!);
        Assert.Equal(SunderSdkCapabilities.DockerEnvironmentV1, grant.Capability);
        Assert.Equal(installed.Version, grant.PackageVersion);
        Assert.Equal(PackageSensitiveCapabilityPolicy.GetManifestSha256(installed), grant.ManifestSha256);
    }

    [Fact]
    public async Task SensitiveCapabilityUpdate_RequiresEscalationConsentButCarriesExistingGrant()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        var baseline = CreatePackageArchive(root, "update.package", "1.0.0");
        var escalation = CreatePackageArchive(
            root,
            "update.package",
            "1.1.0",
            sensitiveDockerEnvironment: true);
        var carried = CreatePackageArchive(
            root,
            "update.package",
            "1.2.0",
            sensitiveDockerEnvironment: true);

        Assert.True((await ExecuteAsync(
            paths,
            store,
            installer,
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: baseline))).Success);
        var deniedEscalation = await ExecuteAsync(
            paths,
            store,
            installer,
            new PackageStoreMutation(PackageStoreMutationKind.Upgrade, "update.package", escalation));
        Assert.False(deniedEscalation.Success);
        Assert.Equal("1.0.0", Assert.Single(await store.ListAsync()).Version);

        var escalationConsent = await ReadDockerConsentAsync(escalation);
        var approvedEscalation = await ExecuteAsync(
            paths,
            store,
            installer,
            new PackageStoreMutation(
                PackageStoreMutationKind.Upgrade,
                "update.package",
                escalation,
                CapabilityConsent: escalationConsent));
        Assert.True(approvedEscalation.Success, string.Join(Environment.NewLine, approvedEscalation.Errors));

        var inherited = await ExecuteAsync(
            paths,
            store,
            installer,
            new PackageStoreMutation(PackageStoreMutationKind.Upgrade, "update.package", carried));
        Assert.True(inherited.Success, string.Join(Environment.NewLine, inherited.Errors));
        var installed = Assert.Single(await store.ListAsync());
        Assert.Equal("1.2.0", installed.Version);
        var grant = Assert.Single(installed.CapabilityGrants!);
        Assert.Equal("1.2.0", grant.PackageVersion);
        Assert.Equal(PackageSensitiveCapabilityPolicy.GetManifestSha256(installed), grant.ManifestSha256);
    }

    [Fact]
    public async Task InstallFromPathAsync_WhenArchiveIsValid_InstallsPackageAndRecordsState()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        var archivePath = CreatePackageArchive(root, "test.package", "1.0.0");

        var result = await ExecuteAsync(paths, store, installer, new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archivePath));

        Assert.True(result.Success, string.Join(Environment.NewLine, result.Errors));
        var installedPackages = await store.ListAsync();
        var installedPackage = Assert.Single(installedPackages);
        Assert.Equal("test.package", installedPackage.PackageId);
        Assert.True(File.Exists(installedPackage.ManifestPath));
        Assert.True(File.Exists(GetEntryAssemblyPath(installedPackage)));
        Assert.Equal(InstalledPackageSourceKind.LocalArchive, installedPackage.Provenance?.SourceKind);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(archivePath))).ToLowerInvariant(),
            installedPackage.Provenance?.SourceIdentity);
    }

    [Fact]
    public async Task InstallFromPathAsync_WithTrustedRegistryProvenance_PersistsAndExposesUpdatePolicy()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var archivePath = CreatePackageArchive(root, "test.package", "1.0.0");
        var provenance = new InstalledPackageProvenanceRecord(
            InstalledPackageSourceKind.Registry,
            InstalledPackageVersionPolicy.FollowTag,
            "https://registry.example/",
            "test.package",
            RequestedTag: "beta",
            VersionRange: ">=1.0.0",
            SourceIdentity: new string('b', 64),
            IncludePrerelease: true);

        var result = await ExecuteAsync(
            paths,
            store,
            new SunderPackageArchiveInstaller(paths),
            new PackageStoreMutation(
                PackageStoreMutationKind.Install,
                ArchiveFilePath: archivePath,
                Provenance: provenance));

        Assert.True(result.Success, string.Join(Environment.NewLine, result.Errors));
        var installed = Assert.Single(await store.ListAsync());
        Assert.Equal(provenance, installed.Provenance);
        var descriptor = await store.ToDescriptorAsync(installed);
        Assert.Equal(InstalledPackageSourceKind.Registry, descriptor.Provenance.SourceKind);
        Assert.Equal("https://registry.example/", descriptor.Provenance.RegistryOrigin);
        Assert.Equal("beta", descriptor.Provenance.RequestedTag);
        Assert.True(descriptor.Provenance.IncludePrerelease);
    }

    [Fact]
    public async Task InstallFromPathAsync_ProjectsUniversalArchiveToCurrentRidAndRetainsSourceIdentity()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var currentRid = PackageTargetSelection.GetCurrentRuntimeIdentifier();
        var alternateRid = SunderPackageFormat.SupportedRuntimeIdentifiers.First(rid =>
            !string.Equals(rid, currentRid, StringComparison.Ordinal));
        var archivePath = CreatePackageArchive(
            root,
            "test.universal",
            "1.0.0",
            runtimeIdentifiers: [currentRid, alternateRid]);

        var result = await ExecuteAsync(
            paths,
            store,
            new SunderPackageArchiveInstaller(paths),
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archivePath));

        Assert.True(result.Success, string.Join(Environment.NewLine, result.Errors));
        var installed = Assert.Single(await store.ListAsync());
        var validation = await InstalledPackageProjection.ValidateAsync(installed);
        Assert.True(validation.Success, string.Join(Environment.NewLine, validation.Errors));
        Assert.Equal(4, validation.Manifest!.Targets!.Count);
        Assert.Equal(2, installed.AcquiredTargets!.Count);
        Assert.All(installed.AcquiredTargets, target => Assert.Equal(currentRid, target.Rid));
        Assert.NotNull(validation.Manifest.PackageArtifactImports);
        Assert.NotNull(validation.Manifest.PackageApiImports);
        Assert.NotNull(validation.Manifest.ProviderImports);
        Assert.NotNull(validation.Manifest.PlatformImports);
        Assert.DoesNotContain(installed.ContentInventory, entry =>
            entry.Path.Contains($"/{alternateRid}/", StringComparison.Ordinal));
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(archivePath))).ToLowerInvariant(),
            installed.Provenance?.SourceIdentity);
    }

    [Fact]
    public async Task InstallFromPathAsync_WhenArchiveContainsUnsafePath_ReturnsFailure()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        var archivePath = Path.Combine(root, "unsafe.sunderpkg");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("../outside.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("unsafe");
        }

        var result = await ExecuteAsync(paths, store, installer, new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archivePath));

        Assert.False(result.Success);
        Assert.Contains("unsafe", result.Errors[0], StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InstallFromPathAsync_RejectsForeignArchitectureOrOsWithoutRecordingPackage(bool sameOs)
    {
        var root = CreateTempDirectory();
        try
        {
            var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
            var store = new InstalledPackageStore(paths);
            var current = PackageTargetSelection.GetCurrentRuntimeIdentifier();
            var os = current.Split('-')[0];
            var foreign = SunderPackageFormat.SupportedRuntimeIdentifiers.First(rid =>
                rid != current && rid.StartsWith(os + "-", StringComparison.Ordinal) == sameOs);
            var archive = CreatePackageArchive(root, "test.foreign", "1.0.0", runtimeIdentifiers: [foreign]);

            var result = await ExecuteAsync(paths, store, new SunderPackageArchiveInstaller(paths),
                new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archive));

            Assert.False(result.Success);
            Assert.Contains(result.Errors, error => error.Contains($"'{current}'", StringComparison.Ordinal)
                && error.Contains(foreign, StringComparison.Ordinal));
            Assert.Empty(await store.ListAsync());
            Assert.False(Directory.Exists(paths.GetInstalledPackagePath("test.foreign", "1.0.0")));
            Assert.Empty(Directory.EnumerateDirectories(paths.StagingRootPath));
        }
        finally { TryDeleteDirectory(root); }
    }

    [Fact]
    public async Task InstallFromPathAsync_WithOtherPlatformAppRole_RecordsOnlyCurrentTargets()
    {
        var root = CreateTempDirectory();
        try
        {
            var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
            var current = PackageTargetSelection.GetCurrentRuntimeIdentifier();
            var foreign = SunderPackageFormat.SupportedRuntimeIdentifiers.First(rid => rid != current);
            var source = CanonicalPackageTestBuilder.WriteExplodedPackage(Path.Combine(root, "source"), "test.partial", "1.0.0",
                typeof(PackageSessionOverlayTestPackageModule).Assembly.Location, runtimeIdentifiers: [current, foreign]);
            var manifestPath = Path.Combine(source, "manifest", "sunder-package.json");
            var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!;
            var targets = manifest["targets"]!.AsArray();
            targets.Remove(targets.Single(target => target!["role"]!.GetValue<string>() == "app" && target["rid"]!.GetValue<string>() == current));
            await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString());
            CanonicalPackageTestBuilder.WriteContentIndex(source);
            var archive = Path.Combine(root, "partial.sunderpkg");
            ZipFile.CreateFromDirectory(source, archive);

            var store = new InstalledPackageStore(paths);
            var result = await ExecuteAsync(paths, store, new SunderPackageArchiveInstaller(paths),
                new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archive));

            Assert.True(result.Success, string.Join(" | ", result.Errors));
            var installed = Assert.Single(await store.ListAsync());
            Assert.Equal(new InstalledPackageTargetRecord("runtime", current), Assert.Single(installed.AcquiredTargets!));
            var validation = await InstalledPackageProjection.ValidateAsync(installed);
            Assert.True(validation.Success, string.Join(" | ", validation.Errors));
            Assert.Equal(3, validation.Manifest!.Targets!.Count);
            Assert.Equal(PackageHostRoles.Runtime, (await store.ToDescriptorAsync(installed)).HostRoles);
            Assert.Empty(Directory.EnumerateDirectories(paths.StagingRootPath));
        }
        finally { TryDeleteDirectory(root); }
    }

    [Fact]
    public async Task InstallFromPathAsync_WhenContentIndexHashDoesNotMatch_ReturnsValidationFailure()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        var archivePath = CreatePackageArchive(root, "test.package", "1.0.0", corruptHash: true);

        var result = await ExecuteAsync(paths, store, installer, new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archivePath));

        Assert.False(result.Success);
        Assert.Contains(result.Errors, error => error.Contains("SHA-256 mismatch", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task StagePackageStoreChangesAsync_WhenDiscarded_DoesNotRecordOrInstallPackage()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        using var transfers = new RuntimeContentTransferStore(paths);
        var service = new RuntimePackageSessionTestHost(NullLogger<RuntimePackageSessionTestHost>.Instance, store, installer, transferStore: transfers);

        try
        {
            var archivePath = CreatePackageArchive(root, "test.package", "1.0.0");
            await using var archive = File.OpenRead(archivePath);
            var upload = await transfers.CreateUploadAsync(RuntimeUploadKind.Package, archive, archive.Length, null, Path.GetFileName(archivePath), "application/vnd.sunder.package", 0, CancellationToken.None);

            var stage = await service.StagePackageStoreChangesAsync(new PackageStoreStageRequest([
                new PackageStoreMutationRequest(PackageStoreMutationKind.Install, UploadId: upload.UploadId),
            ]));

            Assert.True(stage.Success, string.Join(Environment.NewLine, stage.Errors));
            Assert.NotNull(stage.StageId);
            Assert.Empty(await store.ListAsync());
            Assert.False(Directory.Exists(paths.GetInstalledPackagePath("test.package", "1.0.0")));

            var discarded = await service.DiscardPackageStoreStageAsync(stage.StageId!);

            Assert.True(discarded);
            var commit = await service.CommitPackageStoreStageAsync(stage.StageId!);
            Assert.False(commit.Success);
            Assert.Contains("discarded before commit", commit.Message);
            Assert.Empty(await store.ListAsync());
            Assert.False(Directory.Exists(paths.GetInstalledPackagePath("test.package", "1.0.0")));
        }
        finally
        {
            await service.ShutdownAsync();
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    [Trait("Capability", "Process")]
    public async Task UpgradingOwner_LeavesRetiredDependentInactiveUntilItsOwnUpgrade()
    {
        const string ownerId = "test.owner", extensionId = "test.extension";
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var host = new RuntimePackageSessionTestHost(NullLogger<RuntimePackageSessionTestHost>.Instance, store, new(paths));
        InstalledPackageDependencyRecord[] dependencies = [new(ownerId, ">=1.0.0")];
        InstalledPackageRecord Previous(string id, InstalledPackageDependencyRecord[] requires)
        {
            var path = paths.GetInstalledPackagePath(id, "1.0.0");
            CanonicalPackageTestBuilder.WriteExplodedPackage(path, id, "1.0.0",
                typeof(PackageSessionOverlayTestPackageModule).Assembly.Location, dependencies: requires, dotNetMajor: 10);
            return CanonicalPackageTestBuilder.CreateInstalledRecord(path, id, "1.0.0", dependencies: requires);
        }

        try
        {
            var extension = Previous(extensionId, dependencies);
            var previousOwner = Previous(ownerId, []);
            // The old framework alone is insufficient to retain a broken installation.
            await store.WriteAsync([previousOwner, extension with { ExecutionRuntimeBindings = [] }]);
            var ownerArchive = CreatePackageArchive(root, ownerId, "1.1.0");
            var upgrade = new PackageStoreMutation(PackageStoreMutationKind.Upgrade, ownerId, ownerArchive);
            var blocked = await host.ApplyPackageStoreMutationsAsync([upgrade]);
            Assert.False(blocked.Success);
            Assert.Contains("net10.0", blocked.Message);
            Assert.All(await store.ListAsync(), p => Assert.Equal("1.0.0", p.Version));

            await store.WriteAsync([previousOwner, extension]);
            var loaded = await host.LoadInstalledPackagesAsync();
            Assert.True(loaded.Success, loaded.Message);
            Assert.Empty(loaded.Errors);
            Assert.Contains(loaded.Warnings, message => message.Contains(extensionId) && message.Contains(".NET 11"));
            Assert.Empty(host.GetActivePackages());

            var owner = await host.ApplyPackageStoreMutationsAsync([upgrade]);
            Assert.True(owner.RuntimeSessionApplied, owner.Message);
            Assert.Equal(ownerId, Assert.Single(host.GetActivePackages()).PackageId);
            var inactive = Assert.Single(host.GetSessionPackages(), p => p.PackageId == extensionId);
            Assert.Equal(PackageReadinessState.Failed, inactive.Readiness);
            Assert.Contains("net10.0", inactive.LastError);
            var retained = Assert.Single(await store.ListAsync(), p => p.PackageId == extensionId);
            Assert.True(retained.IsEnabled);
            Assert.Equal(extension.ContentIdentity, retained.ContentIdentity);
            Assert.Equal(extension.ExecutionRuntimeBindings, retained.ExecutionRuntimeBindings);

            // A fresh selection of the same retired payload must still fail admission.
            var archive = Path.Combine(root, "retired.sunderpkg");
            ZipFile.CreateFromDirectory(extension.InstallPath, archive);
            var rejected = await host.ApplyPackageStoreMutationsAsync([
                new(PackageStoreMutationKind.Upgrade, extensionId, archive, Reinstall: true,
                    ExecutionRuntimeBindings: extension.ExecutionRuntimeBindings),
            ]);
            Assert.False(rejected.Success);
            Assert.Contains("net10.0", rejected.Message);
            Assert.Equal(ownerId, Assert.Single(host.GetActivePackages()).PackageId);

            Assert.True((await host.SetInstalledPackageEnabledAsync(extensionId, false)).Success);
            var enabled = await host.SetInstalledPackageEnabledAsync(extensionId, true);
            Assert.False(enabled.Success);
            Assert.Contains("net10.0", enabled.Message);

            var updated = await host.ApplyPackageStoreMutationsAsync([
                new(PackageStoreMutationKind.Upgrade, extensionId, CreatePackageArchive(root, extensionId, "1.1.0", dependencies: dependencies)),
            ]);
            Assert.True(updated.RuntimeSessionApplied, updated.Message);
            Assert.True((await host.SetInstalledPackageEnabledAsync(extensionId, true)).Success);
            Assert.Equal([ownerId, extensionId], host.GetActivePackages().Select(p => p.PackageId));
        }
        finally
        {
            await host.ShutdownAsync();
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task InstallingAndRemovingDependent_RetainsWorkerRpcAndWorkspaceUntilExplicitReinstall()
    {
        const string agentId = "test.agent";
        const string extensionId = "test.extension";
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var workspaceFile = Path.Combine(paths.PackageDataRootPath, agentId, "workspace", "draft.txt");
        var reject = false;
        var faults = new CallbackLifecycleFaultInjector(point =>
        {
            if (reject && point == InstalledPackageLifecycleFaultPoint.CandidateReadyBeforeStoreCommit)
            {
                File.WriteAllText(workspaceFile, "edit made during cutover");
                throw new InvalidOperationException("Rejected before commit.");
            }
        });
        var host = new RuntimePackageSessionTestHost(NullLogger<RuntimePackageSessionTestHost>.Instance,
            store, new(paths), lifecycleFaultInjector: faults);
        try
        {
            var archive = CreatePackageArchive(root, agentId, "1.0.0");
            var extension = CreatePackageArchive(root, extensionId, "1.0.0", dependencies: [new(agentId, ">=1.0.0")]);
            var install = await host.InstallPackageFromRuntimePathAsync(archive);
            Assert.True(install.RuntimeSessionApplied, install.Message);
            var original = host.ActiveSession.LoadedPackageMap[agentId];
            var appFingerprint = Assert.Single(await host.GetActivePackageUiSnapshotsAsync()).ActivationFingerprint;
            Assert.NotNull(appFingerprint);
            var caller = new RuntimeRpcCallerStamp(agentId, original.RuntimeActivationId);
            using (var call = host.RpcBroker.AcquirePublishedPackageDataLease(caller, original.ActivationSessionGeneration!.Value, original.Worker))
            {
                Assert.NotNull(call);
                reject = true;
                var rejected = await host.InstallPackageFromRuntimePathAsync(extension);
                Assert.False(rejected.Success);
                Assert.Single(await store.ListAsync());
                await AssertRetainedAsync();

                reject = false;
                var added = await host.InstallPackageFromRuntimePathAsync(extension);
                Assert.True(added.RuntimeSessionApplied, added.Message);
                await AssertRetainedAsync();

                var plan = PackageStorePolicy.CreateUninstallPlan(extensionId, await store.ListAsync());
                Assert.False(plan.RequiresCascadeConsent);
                var removed = await host.UninstallPackageAsync(extensionId, new(ConfirmationToken: plan.ConfirmationToken));
                Assert.True(removed.RuntimeSessionApplied, removed.Message);
                await AssertRetainedAsync();

                async Task AssertRetainedAsync()
                {
                    var current = host.ActiveSession.LoadedPackageMap[agentId];
                    Assert.Same(original.Worker, current.Worker);
                    Assert.Equal(original.RuntimeActivationId, current.RuntimeActivationId);
                    Assert.Equal(original.ActivationSessionGeneration, current.ActivationSessionGeneration);
                    Assert.False(current.Worker.GenerationCompletion.IsCompleted);
                    Assert.False(call.RetirementToken.IsCancellationRequested);
                    using var next = host.RpcBroker.AcquirePublishedPackageDataLease(caller, original.ActivationSessionGeneration.Value, current.Worker);
                    Assert.NotNull(next);
                    Assert.Equal(appFingerprint, Assert.Single(await host.GetActivePackageUiSnapshotsAsync(), item => item.PackageId == agentId).ActivationFingerprint);
                    Assert.Equal("edit made during cutover", File.ReadAllText(workspaceFile));
                }
            }
            var reinstalled = await host.ReinstallPackageFromRuntimePathAsync(agentId, archive);
            Assert.True(reinstalled.RuntimeSessionApplied, reinstalled.Message);
            Assert.NotEqual(original.RuntimeActivationId, host.ActiveSession.LoadedPackageMap[agentId].RuntimeActivationId);
            Assert.True(original.Worker.GenerationCompletion.IsCompleted);
            Assert.Equal("edit made during cutover", File.ReadAllText(workspaceFile));
        }
        finally
        {
            await host.ShutdownAsync();
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task CommitPackageStoreStageAsync_PublishesExactStagedSessionWithoutReloading()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        var transfers = new RuntimeContentTransferStore(paths);
        var service = new RuntimePackageSessionTestHost(NullLogger<RuntimePackageSessionTestHost>.Instance, store, installer, transferStore: transfers);

        try
        {
            var upload = await UploadPackageAsync(transfers, CreatePackageArchive(root, "test.package", "1.0.0"));
            var stage = await service.StagePackageStoreChangesAsync(new PackageStoreStageRequest([
                new PackageStoreMutationRequest(PackageStoreMutationKind.Install, UploadId: upload.UploadId),
            ]));
            Assert.True(stage.Success, string.Join(Environment.NewLine, stage.Errors));
            var stageId = Assert.IsType<string>(stage.StageId);
            var stagedSession = service.GetStagedStoreSession(stageId);

            var commit = await service.CommitPackageStoreStageAsync(stageId);

            Assert.True(commit.Success, string.Join(Environment.NewLine, commit.Errors));
            Assert.Same(stagedSession, service.ActiveSession);
            Assert.Equal(service.SessionGeneration, commit.CommittedStamp?.SessionGeneration);
            Assert.Equal("test.package", Assert.Single(await store.ListAsync()).PackageId);
        }
        finally
        {
            await service.ShutdownAsync();
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task CommitPackageStoreStageAsync_StartsCandidateBeforeDurableCatalogReplacement()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        using var transfers = new RuntimeContentTransferStore(paths);
        var transitions = new List<string>();
        var lifecycleFaults = new CallbackLifecycleFaultInjector(point =>
        {
            if (point == InstalledPackageLifecycleFaultPoint.CandidateReadyBeforeStoreCommit)
            {
                transitions.Add("candidate-ready");
            }
        });
        var storeFaults = new CallbackPackageStoreFaultInjector(point =>
        {
            if (point == PackageStoreFaultPoint.CatalogReplaced)
            {
                transitions.Add("catalog-replaced");
                throw new PackageStoreSimulatedCrashException(point);
            }
        });
        var coordinator = new PackageStoreCoordinator(paths, store, installer, storeFaults);
        var service = new RuntimePackageSessionTestHost(
            NullLogger<RuntimePackageSessionTestHost>.Instance,
            store,
            installer,
            packageStoreCoordinator: coordinator,
            transferStore: transfers,
            lifecycleFaultInjector: lifecycleFaults);

        try
        {
            var upload = await UploadPackageAsync(
                transfers,
                CreatePackageArchive(root, "test.package", "1.0.0"));
            var stage = await service.StagePackageStoreChangesAsync(new PackageStoreStageRequest([
                new PackageStoreMutationRequest(PackageStoreMutationKind.Install, UploadId: upload.UploadId),
            ]));

            var commit = await service.CommitPackageStoreStageAsync(Assert.IsType<string>(stage.StageId));

            Assert.True(commit.Success, string.Join(Environment.NewLine, commit.Errors));
            Assert.True(commit.StoreCommitted);
            Assert.False(commit.RuntimeSessionApplied);
            Assert.True(commit.RuntimeSessionReconciliationPending);
            Assert.Equal(["candidate-ready", "catalog-replaced"], transitions);
            Assert.Equal("test.package", Assert.Single(await store.ListAsync()).PackageId);
            Assert.Throws<RuntimeUnavailableException>(() => service.AcquireSessionLease());
        }
        finally
        {
            await service.ShutdownAsync();
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task CommitPackageStoreStageAsync_IndeterminateCatalogAbandonsOldAuthorityAndFencesRuntime()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        using var transfers = new RuntimeContentTransferStore(paths);
        var gate = new RuntimeOperationGate();
        var armed = false;
        var storeFaults = new CallbackPackageStoreFaultInjector(point =>
        {
            if (!armed || point != PackageStoreFaultPoint.CatalogReplacing)
            {
                return;
            }

            armed = false;
            File.WriteAllText(paths.StateFilePath, "{invalid");
            throw new IOException("Injected ambiguous catalog write failure.");
        });
        var coordinator = new PackageStoreCoordinator(paths, store, installer, storeFaults);
        var service = new RuntimePackageSessionTestHost(
            NullLogger<RuntimePackageSessionTestHost>.Instance,
            store,
            installer,
            operationGate: gate,
            packageStoreCoordinator: coordinator,
            transferStore: transfers);

        try
        {
            var install = await service.InstallPackageFromRuntimePathAsync(
                CreatePackageArchive(root, "test.package", "1.0.0"));
            Assert.True(install.Success, string.Join(Environment.NewLine, install.Errors));
            var oldGeneration = Assert.Single(service.ActiveSession.LoadedPackageMap)
                .Value.Worker.GenerationCompletion;
            var upload = await UploadPackageAsync(
                transfers,
                CreatePackageArchive(root, "test.package", "1.1.0"),
                service.SessionGeneration);
            var stage = await service.StagePackageStoreChangesAsync(new PackageStoreStageRequest([
                new PackageStoreMutationRequest(
                    PackageStoreMutationKind.Upgrade,
                    PackageId: "test.package",
                    UploadId: upload.UploadId),
            ]));
            var stageId = Assert.IsType<string>(stage.StageId);
            armed = true;

            var commit = await service.CommitPackageStoreStageAsync(stageId);

            Assert.False(commit.Success);
            Assert.False(commit.StoreCommitted);
            Assert.True(commit.RuntimeSessionReconciliationPending);
            Assert.Contains("indeterminate", commit.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(RuntimePackageStageState.Failed, service.GetPackageStageStatus(stageId)?.State);
            Assert.True(oldGeneration.IsCompleted);
            Assert.Throws<RuntimeUnavailableException>(() => service.AcquireSessionLease());
            await Assert.ThrowsAsync<RuntimeOperationRejectedException>(
                () => service.StagePackageStoreChangesAsync(new PackageStoreStageRequest([])));
            Assert.NotEmpty(Directory.EnumerateDirectories(paths.TransactionRootPath));
        }
        finally
        {
            await service.ShutdownAsync();
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task CommitRegistryPackageStoreStageAsync_AuthorityCallbacksBracketCandidateReadinessAndDurableWrite()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        using var transfers = new RuntimeContentTransferStore(paths);
        var transitions = new List<string>();
        var lifecycleFaults = new CallbackLifecycleFaultInjector(point =>
        {
            if (point == InstalledPackageLifecycleFaultPoint.CandidateReadyBeforeStoreCommit)
            {
                transitions.Add("candidate-ready");
            }
            else if (point == InstalledPackageLifecycleFaultPoint.StoreCommittedBeforeSessionPublication)
            {
                transitions.Add("store-committed");
            }
        });
        var service = new RuntimePackageSessionTestHost(
            NullLogger<RuntimePackageSessionTestHost>.Instance,
            store,
            installer,
            transferStore: transfers,
            lifecycleFaultInjector: lifecycleFaults);

        try
        {
            var upload = await UploadPackageAsync(
                transfers,
                CreatePackageArchive(root, "test.package", "1.0.0"));
            var stage = await service.StagePackageStoreChangesAsync(new PackageStoreStageRequest([
                new PackageStoreMutationRequest(PackageStoreMutationKind.Install, UploadId: upload.UploadId),
            ]));
            var authorityCall = 0;

            var commit = await service.CommitRegistryPackageStoreStageAsync(
                Assert.IsType<string>(stage.StageId),
                (phase, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    transitions.Add($"authority-{++authorityCall}-{phase}");
                    return Task.CompletedTask;
                });

            Assert.True(commit.Success, string.Join(Environment.NewLine, commit.Errors));
            Assert.Equal(
                ["authority-1-PreLaunch", "candidate-ready", "authority-2-PreCommit", "store-committed"],
                transitions);
        }
        finally
        {
            await service.ShutdownAsync();
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task CommitPackageStoreStageAsync_DurablyRecordsEveryCutoverBoundary()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        using var transfers = new RuntimeContentTransferStore(paths);
        string? stageId = null;
        var phases = new Dictionary<InstalledPackageLifecycleFaultPoint, PackageStoreCutoverPhase>();
        var lifecycleFaults = new CallbackLifecycleFaultInjector(point =>
        {
            if (stageId is not null)
            {
                phases[point] = ReadCutoverPhase(paths, stageId);
            }
        });
        var service = new RuntimePackageSessionTestHost(
            NullLogger<RuntimePackageSessionTestHost>.Instance,
            store,
            installer,
            transferStore: transfers,
            lifecycleFaultInjector: lifecycleFaults);

        try
        {
            var upload = await UploadPackageAsync(
                transfers,
                CreatePackageArchive(root, "test.package", "1.0.0"));
            var stage = await service.StagePackageStoreChangesAsync(new PackageStoreStageRequest([
                new PackageStoreMutationRequest(PackageStoreMutationKind.Install, UploadId: upload.UploadId),
            ]));
            stageId = Assert.IsType<string>(stage.StageId);

            var commit = await service.CommitPackageStoreStageAsync(stageId);

            Assert.True(commit.Success, string.Join(Environment.NewLine, commit.Errors));
            Assert.Equal(
                PackageStoreCutoverPhase.PreLaunchPolicyConfirmed,
                phases[InstalledPackageLifecycleFaultPoint.PreLaunchPolicyConfirmedBeforeCandidateStart]);
            Assert.Equal(
                PackageStoreCutoverPhase.CandidateReady,
                phases[InstalledPackageLifecycleFaultPoint.CandidateReadyBeforeStoreCommit]);
            Assert.Equal(
                PackageStoreCutoverPhase.PreCommitPolicyConfirmed,
                phases[InstalledPackageLifecycleFaultPoint.PreCommitPolicyConfirmedBeforeStoreCommit]);
            Assert.Equal(
                PackageStoreCutoverPhase.DurableCommitted,
                phases[InstalledPackageLifecycleFaultPoint.StoreCommittedBeforeSessionPublication]);
            Assert.Equal(
                PackageStoreCutoverPhase.GenerationCommitAcknowledged,
                phases[InstalledPackageLifecycleFaultPoint.CandidateGenerationCommittedBeforePreviousWorkersQuiesced]);
            Assert.Equal(
                PackageStoreCutoverPhase.OldGenerationStopped,
                phases[InstalledPackageLifecycleFaultPoint.PreviousWorkersQuiescedBeforeStorageActivation]);
            Assert.False(Directory.Exists(Path.Combine(paths.TransactionRootPath, stageId)));
        }
        finally
        {
            await service.ShutdownAsync();
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task CommitPackageStoreStageAsync_CommitsCandidateAfterCatalogAndBeforeStoppingOldWorker()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        using var transfers = new RuntimeContentTransferStore(paths);
        var transitions = new List<string>();
        var armed = false;
        Task? oldGeneration = null;
        bool? oldStoppedAtCandidateCommit = null;
        bool? oldStoppedAtQuiescence = null;
        var lifecycleFaults = new CallbackLifecycleFaultInjector(point =>
        {
            if (!armed)
            {
                return;
            }
            if (point == InstalledPackageLifecycleFaultPoint.StoreCommittedBeforeSessionPublication)
            {
                transitions.Add("store-committed");
            }
            else if (point == InstalledPackageLifecycleFaultPoint.CandidateGenerationCommittedBeforePreviousWorkersQuiesced)
            {
                oldStoppedAtCandidateCommit = oldGeneration!.IsCompleted;
                transitions.Add("candidate-generation-committed");
            }
            else if (point == InstalledPackageLifecycleFaultPoint.PreviousWorkersQuiescedBeforeStorageActivation)
            {
                oldStoppedAtQuiescence = oldGeneration!.IsCompleted;
                transitions.Add("old-workers-quiesced");
            }
        });
        var service = new RuntimePackageSessionTestHost(
            NullLogger<RuntimePackageSessionTestHost>.Instance,
            store,
            installer,
            transferStore: transfers,
            lifecycleFaultInjector: lifecycleFaults);

        try
        {
            var install = await service.InstallPackageFromRuntimePathAsync(
                CreatePackageArchive(root, "test.package", "1.0.0"));
            Assert.True(install.Success, string.Join(Environment.NewLine, install.Errors));
            oldGeneration = Assert.Single(service.ActiveSession.LoadedPackageMap).Value.Worker.GenerationCompletion;
            Assert.False(oldGeneration.IsCompleted);

            var upload = await UploadPackageAsync(
                transfers,
                CreatePackageArchive(root, "test.package", "1.1.0"),
                service.SessionGeneration);
            var stage = await service.StagePackageStoreChangesAsync(new PackageStoreStageRequest([
                new PackageStoreMutationRequest(
                    PackageStoreMutationKind.Upgrade,
                    PackageId: "test.package",
                    UploadId: upload.UploadId),
            ]));
            armed = true;

            var commit = await service.CommitPackageStoreStageAsync(Assert.IsType<string>(stage.StageId));

            Assert.True(commit.Success, string.Join(Environment.NewLine, commit.Errors));
            Assert.Equal(
                ["store-committed", "candidate-generation-committed", "old-workers-quiesced"],
                transitions);
            Assert.False(oldStoppedAtCandidateCommit);
            Assert.True(oldStoppedAtQuiescence);
        }
        finally
        {
            await service.ShutdownAsync();
            TryDeleteDirectory(root);
        }
    }

    [Theory]
    [InlineData(
        (int)InstalledPackageLifecycleFaultPoint.StoreCommittedBeforeSessionPublication,
        (int)PackageStoreCutoverPhase.DurableCommitted)]
    [InlineData(
        (int)InstalledPackageLifecycleFaultPoint.CandidateGenerationCommittedBeforePreviousWorkersQuiesced,
        (int)PackageStoreCutoverPhase.GenerationCommitAcknowledged)]
    [InlineData(
        (int)InstalledPackageLifecycleFaultPoint.PreviousWorkersQuiescedBeforeStorageActivation,
        (int)PackageStoreCutoverPhase.OldGenerationStopped)]
    public async Task CommitPackageStoreStageAsync_PostDurableFailureNeverRestoresOldGeneration(
        int faultPointValue,
        int expectedPhaseValue)
    {
        var faultPoint = (InstalledPackageLifecycleFaultPoint)faultPointValue;
        var expectedPhase = (PackageStoreCutoverPhase)expectedPhaseValue;
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        using var transfers = new RuntimeContentTransferStore(paths);
        var faultInjector = new ArmedLifecycleFaultInjector(faultPoint);
        var service = new RuntimePackageSessionTestHost(
            NullLogger<RuntimePackageSessionTestHost>.Instance,
            store,
            installer,
            transferStore: transfers,
            lifecycleFaultInjector: faultInjector);

        try
        {
            var install = await service.InstallPackageFromRuntimePathAsync(
                CreatePackageArchive(root, "test.package", "1.0.0"));
            Assert.True(install.Success, string.Join(Environment.NewLine, install.Errors));
            var oldSession = service.ActiveSession;
            var oldGeneration = Assert.Single(oldSession.LoadedPackageMap).Value.Worker.GenerationCompletion;
            var upload = await UploadPackageAsync(
                transfers,
                CreatePackageArchive(root, "test.package", "1.1.0"),
                service.SessionGeneration);
            var stage = await service.StagePackageStoreChangesAsync(new PackageStoreStageRequest([
                new PackageStoreMutationRequest(
                    PackageStoreMutationKind.Upgrade,
                    PackageId: "test.package",
                    UploadId: upload.UploadId),
            ]));
            var stageId = Assert.IsType<string>(stage.StageId);
            faultInjector.Arm();

            var commit = await service.CommitPackageStoreStageAsync(stageId);

            Assert.True(commit.Success, string.Join(Environment.NewLine, commit.Errors));
            Assert.True(commit.StoreCommitted);
            Assert.False(commit.RuntimeSessionApplied);
            Assert.True(commit.RuntimeSessionReconciliationPending);
            Assert.Equal("1.1.0", Assert.Single(await store.ListAsync()).Version);
            Assert.NotSame(oldSession, service.ActiveSession);
            Assert.True(service.ActiveSession.IsEmpty);
            Assert.True(oldGeneration.IsCompleted);
            Assert.Throws<RuntimeUnavailableException>(() => service.AcquireSessionLease());
            var status = service.GetPackageStageStatus(stageId);
            Assert.Equal(RuntimePackageStageState.Committed, status?.State);
            Assert.True(status?.ReconciliationPending);
            Assert.Equal(expectedPhase, ReadCutoverPhase(paths, stageId));
        }
        finally
        {
            await service.ShutdownAsync();
            TryDeleteDirectory(root);
        }
    }

    [Theory]
    [InlineData((int)InstalledPackageLifecycleFaultPoint.PreLaunchPolicyConfirmedBeforeCandidateStart)]
    [InlineData((int)InstalledPackageLifecycleFaultPoint.CandidateReadyBeforeStoreCommit)]
    [InlineData((int)InstalledPackageLifecycleFaultPoint.PreCommitPolicyConfirmedBeforeStoreCommit)]
    public async Task CommitPackageStoreStageAsync_PreDurableFailurePreservesPreviousGenerationAndCatalog(
        int faultPointValue)
    {
        var faultPoint = (InstalledPackageLifecycleFaultPoint)faultPointValue;
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        using var transfers = new RuntimeContentTransferStore(paths);
        var faultInjector = new ArmedLifecycleFaultInjector(faultPoint);
        var service = new RuntimePackageSessionTestHost(
            NullLogger<RuntimePackageSessionTestHost>.Instance,
            store,
            installer,
            transferStore: transfers,
            lifecycleFaultInjector: faultInjector);

        try
        {
            var install = await service.InstallPackageFromRuntimePathAsync(
                CreatePackageArchive(root, "test.package", "1.0.0"));
            Assert.True(install.Success, string.Join(Environment.NewLine, install.Errors));
            var previousSession = service.ActiveSession;
            var previousGeneration = Assert.Single(previousSession.LoadedPackageMap)
                .Value.Worker.GenerationCompletion;
            var upload = await UploadPackageAsync(
                transfers,
                CreatePackageArchive(root, "test.package", "1.1.0"),
                service.SessionGeneration);
            var stage = await service.StagePackageStoreChangesAsync(new PackageStoreStageRequest([
                new PackageStoreMutationRequest(
                    PackageStoreMutationKind.Upgrade,
                    PackageId: "test.package",
                    UploadId: upload.UploadId),
            ]));
            faultInjector.Arm();

            var commit = await service.CommitPackageStoreStageAsync(Assert.IsType<string>(stage.StageId));

            Assert.False(commit.Success);
            Assert.False(commit.StoreCommitted);
            Assert.Same(previousSession, service.ActiveSession);
            Assert.False(previousGeneration.IsCompleted);
            Assert.Equal("1.0.0", Assert.Single(await store.ListAsync()).Version);
            Assert.Empty(Directory.EnumerateDirectories(paths.TransactionRootPath));
        }
        finally
        {
            await service.ShutdownAsync();
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task CommitPackageStoreStageAsync_WhenPublicationFaultsAfterStoreCommit_ReturnsDegradedAndReconciles()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        var transfers = new RuntimeContentTransferStore(paths);
        var faultInjector = new OneShotLifecycleFaultInjector();
        var service = new RuntimePackageSessionTestHost(
            NullLogger<RuntimePackageSessionTestHost>.Instance,
            store,
            installer,
            transferStore: transfers,
            lifecycleFaultInjector: faultInjector);

        try
        {
            var upload = await UploadPackageAsync(transfers, CreatePackageArchive(root, "test.package", "1.0.0"));
            var stage = await service.StagePackageStoreChangesAsync(new PackageStoreStageRequest([
                new PackageStoreMutationRequest(PackageStoreMutationKind.Install, UploadId: upload.UploadId),
            ]));
            Assert.True(stage.Success, string.Join(Environment.NewLine, stage.Errors));
            var stageId = Assert.IsType<string>(stage.StageId);
            var stagedSession = service.GetStagedStoreSession(stageId);
            var stagedFolder = stagedSession?.SessionFolder;

            var commit = await service.CommitPackageStoreStageAsync(stageId);

            Assert.True(commit.Success, string.Join(Environment.NewLine, commit.Errors));
            Assert.True(commit.StoreCommitted);
            Assert.False(commit.RuntimeSessionApplied);
            Assert.True(commit.RuntimeSessionReconciliationPending);
            Assert.NotSame(stagedSession, service.ActiveSession);
            Assert.True(service.ActiveSession.IsEmpty);
            Assert.Throws<RuntimeUnavailableException>(() => service.AcquireSessionLease());
            Assert.Equal("test.package", Assert.Single(await store.ListAsync()).PackageId);
            if (stagedFolder is not null)
            {
                Assert.False(Directory.Exists(stagedFolder));
            }
            var pending = service.GetPackageStageStatus(stageId);
            Assert.Equal(RuntimePackageStageState.Committed, pending?.State);
            Assert.True(pending?.ReconciliationPending);

            var reconciliation = await service.LoadInstalledPackagesAsync();

            Assert.True(reconciliation.Success, string.Join(Environment.NewLine, reconciliation.Errors));
            Assert.Equal("test.package", Assert.Single(service.GetSessionPackages()).PackageId);
            var reconciled = service.GetPackageStageStatus(stageId);
            Assert.False(reconciled?.ReconciliationPending);
            Assert.True(reconciled?.RuntimeSessionApplied);
        }
        finally
        {
            await service.ShutdownAsync();
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task SetEnabledAsync_WhenDesiredStoreIsUnchanged_DoesNotReloadSession()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        var service = new RuntimePackageSessionTestHost(
            NullLogger<RuntimePackageSessionTestHost>.Instance,
            store,
            installer);

        try
        {
            var install = await service.InstallPackageFromRuntimePathAsync(
                CreatePackageArchive(root, "test.package", "1.0.0"));
            Assert.True(install.Success, string.Join(Environment.NewLine, install.Errors));
            var generation = service.SessionGeneration;
            var session = service.ActiveSession;

            var noOp = await service.SetInstalledPackageEnabledAsync("test.package", isEnabled: true);

            Assert.True(noOp.Success, string.Join(Environment.NewLine, noOp.Errors));
            Assert.True(noOp.StoreCommitted);
            Assert.False(noOp.RuntimeSessionApplied);
            Assert.Equal(generation, service.SessionGeneration);
            Assert.Same(session, service.ActiveSession);
        }
        finally
        {
            await service.ShutdownAsync();
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task InstallFromRuntimePathAsync_PublishesCanonicalFinalSourcePathsAndAppProjection()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        var service = new RuntimePackageSessionTestHost(
            NullLogger<RuntimePackageSessionTestHost>.Instance,
            store,
            installer);

        try
        {
            var result = await service.InstallPackageFromRuntimePathAsync(
                CreatePackageArchive(root, "test.package", "1.0.0"));

            Assert.True(result.Success, string.Join(Environment.NewLine, result.Errors));
            var installed = Assert.Single(await store.ListAsync());
            var source = Assert.Single(service.GetActiveRuntimePackageSources());
            Assert.True(paths.IsCanonicalInstalledPath(installed.PackageId, installed.Version, source.SourceFolder));
            Assert.Equal(Path.GetFullPath(installed.InstallPath), Path.GetFullPath(source.SourceFolder));
            Assert.Null(source.SnapshotFolder);
            var snapshot = Assert.Single(await service.GetActivePackageUiSnapshotsAsync());
            Assert.Empty(snapshot.SnapshotUri);
            var projection = Assert.IsType<PackageUiProjectionReferenceDescriptor>(snapshot.ProjectionReference);
            Assert.Equal("app", projection.ConsumerRole);
            Assert.Equal(installed.ContentIdentity, projection.SourceContentIdentity);
            Assert.Equal(snapshot.ContentHash, projection.CacheKey);
        }
        finally
        {
            await service.ShutdownAsync();
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task CommitPackageStoreStageAsync_WhenStale_PreservesCurrentGenerationAndStore()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        var transfers = new RuntimeContentTransferStore(paths);
        var service = new RuntimePackageSessionTestHost(NullLogger<RuntimePackageSessionTestHost>.Instance, store, installer, transferStore: transfers);

        try
        {
            var staleUpload = await UploadPackageAsync(transfers, CreatePackageArchive(root, "stale.package", "1.0.0"));
            var staleStage = await service.StagePackageStoreChangesAsync(new PackageStoreStageRequest([
                new PackageStoreMutationRequest(PackageStoreMutationKind.Install, UploadId: staleUpload.UploadId),
            ]));
            Assert.True(staleStage.Success, string.Join(Environment.NewLine, staleStage.Errors));
            var staleStageId = Assert.IsType<string>(staleStage.StageId);
            var currentUpload = await UploadPackageAsync(transfers, CreatePackageArchive(root, "current.package", "1.0.0"));
            var currentStage = await service.StagePackageStoreChangesAsync(new PackageStoreStageRequest([
                new PackageStoreMutationRequest(PackageStoreMutationKind.Install, UploadId: currentUpload.UploadId),
            ]));
            Assert.True(currentStage.Success, string.Join(Environment.NewLine, currentStage.Errors));
            var currentStageId = Assert.IsType<string>(currentStage.StageId);
            var currentCommit = await service.CommitPackageStoreStageAsync(currentStageId);
            Assert.True(currentCommit.Success, string.Join(Environment.NewLine, currentCommit.Errors));
            var generation = service.SessionGeneration;

            var staleCommit = await service.CommitPackageStoreStageAsync(staleStageId);

            Assert.False(staleCommit.Success);
            Assert.Contains(staleCommit.Errors, error => error.Contains("stale", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(generation, service.SessionGeneration);
            Assert.Equal("current.package", Assert.Single(await store.ListAsync()).PackageId);
        }
        finally
        {
            await service.ShutdownAsync();
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task UpgradeFromPathAsync_WhenArchiveIsNewer_ReplacesInstalledPackage()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        var originalArchivePath = CreatePackageArchive(root, "test.package", "1.0.0");
        var upgradedArchivePath = CreatePackageArchive(root, "test.package", "1.1.0");

        var installResult = await ExecuteAsync(paths, store, installer, new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: originalArchivePath));
        Assert.True(installResult.Success, string.Join(Environment.NewLine, installResult.Errors));
        var originalInstallPath = Assert.Single(await store.ListAsync()).InstallPath;

        var upgradeResult = await ExecuteAsync(paths, store, installer, new PackageStoreMutation(PackageStoreMutationKind.Upgrade, "test.package", upgradedArchivePath));

        Assert.True(upgradeResult.Success, string.Join(Environment.NewLine, upgradeResult.Errors));
        var installedPackage = Assert.Single(await store.ListAsync());
        Assert.Equal("1.1.0", installedPackage.Version);
        Assert.True(File.Exists(GetEntryAssemblyPath(installedPackage)));
        Assert.False(Directory.Exists(originalInstallPath));
    }

    [Fact]
    public async Task UpgradeFromPathAsync_WhenArchivePackageIdDoesNotMatch_ReturnsFailure()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        var archivePath = CreatePackageArchive(root, "test.package", "1.0.0");

        var result = await ExecuteAsync(paths, store, installer, new PackageStoreMutation(PackageStoreMutationKind.Upgrade, "other.package", archivePath));

        Assert.False(result.Success);
        Assert.Contains("does not match", result.Errors[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UpgradeFromPathAsync_WhenArchiveIsSameVersionAndReinstallNotAllowed_ReturnsFailureAndKeepsPackage()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        var originalArchivePath = CreatePackageArchive(root, "test.package", "1.0.0");
        var reinstallArchivePath = CreatePackageArchive(root, "test.package", "1.0.0");

        var installResult = await ExecuteAsync(paths, store, installer, new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: originalArchivePath));
        Assert.True(installResult.Success, string.Join(Environment.NewLine, installResult.Errors));
        var originalInstallPath = Assert.Single(await store.ListAsync()).InstallPath;

        var result = await ExecuteAsync(paths, store, installer, new PackageStoreMutation(PackageStoreMutationKind.Upgrade, "test.package", reinstallArchivePath));

        Assert.False(result.Success);
        Assert.Contains("already installed", result.Errors[0], StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(originalInstallPath));
        Assert.Equal("1.0.0", Assert.Single(await store.ListAsync()).Version);
    }

    private static string CreatePackageArchive(
        string root,
        string packageId,
        string version,
        bool corruptHash = false,
        IReadOnlyList<string>? runtimeIdentifiers = null,
        bool sensitiveDockerEnvironment = false,
        IReadOnlyList<InstalledPackageDependencyRecord>? dependencies = null)
    {
        var sourceRoot = Path.Combine(root, "package-source-" + Guid.NewGuid().ToString("N"));
        CanonicalPackageTestBuilder.WriteExplodedPackage(
            sourceRoot,
            packageId,
            version,
            typeof(PackageSessionOverlayTestPackageModule).Assembly.Location,
            dependencies: dependencies,
            runtimeIdentifiers: runtimeIdentifiers,
            runtimeRequiredHostCapabilities: sensitiveDockerEnvironment
                ? [
                    "core.v1",
                    SunderSdkCapabilities.DockerEnvironmentV1,
                    "rpc.v1",
                    "worker-protocol.v2",
                ]
                : null);
        if (corruptHash)
        {
            var indexPath = Path.Combine(sourceRoot, "manifest", "content-index.json");
            var contentIndex = JsonSerializer.Deserialize<SunderPackageContentIndex>(File.ReadAllText(indexPath))!;
            var corruptEntry = contentIndex.Files!.First(entry => entry.Path!.StartsWith("payload/", StringComparison.Ordinal));
            File.WriteAllText(indexPath, JsonSerializer.Serialize(contentIndex with
            {
                Files = contentIndex.Files!.Select(entry => entry == corruptEntry
                    ? entry with { Sha256 = new string('0', 64) }
                    : entry).ToArray(),
            }));
        }

        var archivePath = Path.Combine(root, $"{packageId}.{version}.{Guid.NewGuid():N}.sunderpkg");
        ZipFile.CreateFromDirectory(sourceRoot, archivePath);
        return archivePath;
    }

    private static async Task<PackageCapabilityConsent> ReadDockerConsentAsync(string archivePath)
    {
        var extractionPath = Path.Combine(
            Path.GetTempPath(),
            "sunder-runtime-host-tests",
            Guid.NewGuid().ToString("N"));
        try
        {
            var validation = await SunderPackageArchiveInspector.ExtractAndValidateAsync(
                archivePath,
                extractionPath,
                CancellationToken.None);
            Assert.True(validation.Success, string.Join(Environment.NewLine, validation.Errors));
            return new PackageCapabilityConsent(
                validation.Manifest!.Id!,
                validation.Manifest.Version!,
                PackageSensitiveCapabilityPolicy.GetManifestSha256(validation.ContentIndex!),
                [SunderSdkCapabilities.DockerEnvironmentV1]);
        }
        finally
        {
            TryDeleteDirectory(extractionPath);
        }
    }

    private static async Task<ContentUploadDescriptor> UploadPackageAsync(
        RuntimeContentTransferStore transfers,
        string archivePath,
        long generation = 0)
    {
        await using var archive = File.OpenRead(archivePath);
        return await transfers.CreateUploadAsync(
            RuntimeUploadKind.Package,
            archive,
            archive.Length,
            null,
            Path.GetFileName(archivePath),
            "application/vnd.sunder.package",
            generation,
            CancellationToken.None);
    }

    private static async Task<PackageOperationResult> ExecuteAsync(
        RuntimePackagePaths paths,
        InstalledPackageStore store,
        SunderPackageArchiveInstaller installer,
        PackageStoreMutation mutation)
    {
        var coordinator = new PackageStoreCoordinator(paths, store, installer);
        await coordinator.InitializeAsync();
        return await coordinator.ExecuteAsync([mutation]);
    }

    private static string GetEntryAssemblyPath(InstalledPackageRecord package)
    {
        var manifest = JsonSerializer.Deserialize<SunderPackageManifest>(File.ReadAllText(package.ManifestPath))!;
        Assert.True(SunderPackageTargetResolver.TryResolveTarget(
            manifest,
            new SunderPackageTargetKey(
                SunderPackageFormat.RuntimeHostRole,
                PackageTargetSelection.GetCurrentRuntimeIdentifier()),
            out var target));
        var suffix = "/" + target!.EntryPoint;
        return Path.Combine(
            package.InstallPath,
            package.ContentInventory.Single(entry => entry.Path.EndsWith(suffix, StringComparison.Ordinal)).Path
                .Replace('/', Path.DirectorySeparatorChar));
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "sunder-runtime-host-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }

    private static PackageStoreCutoverPhase ReadCutoverPhase(RuntimePackagePaths paths, string stageId)
    {
        var journal = JsonSerializer.Deserialize<PackageStoreTransactionJournal>(
            File.ReadAllText(Path.Combine(paths.TransactionRootPath, stageId, "journal.json")),
            InstalledPackageStore.JsonOptions);
        return Assert.IsType<PackageStoreTransactionJournal>(journal).CutoverPhase;
    }

    private sealed class CallbackLifecycleFaultInjector(
        Action<InstalledPackageLifecycleFaultPoint> callback)
        : IInstalledPackageLifecycleFaultInjector
    {
        public void Hit(InstalledPackageLifecycleFaultPoint point) => callback(point);
    }

    private sealed class CallbackPackageStoreFaultInjector(
        Action<PackageStoreFaultPoint> callback)
        : IPackageStoreFaultInjector
    {
        public void Hit(PackageStoreFaultPoint point) => callback(point);
    }

    private sealed class ArmedLifecycleFaultInjector(
        InstalledPackageLifecycleFaultPoint faultPoint)
        : IInstalledPackageLifecycleFaultInjector
    {
        private int _armed;

        public void Arm() => Interlocked.Exchange(ref _armed, 1);

        public void Hit(InstalledPackageLifecycleFaultPoint point)
        {
            if (point == faultPoint && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                throw new IOException($"Injected lifecycle failure at {point}.");
            }
        }
    }

    private sealed class OneShotLifecycleFaultInjector : IInstalledPackageLifecycleFaultInjector
    {
        private int _remaining = 1;

        public void Hit(InstalledPackageLifecycleFaultPoint point)
        {
            if (point == InstalledPackageLifecycleFaultPoint.StoreCommittedBeforeSessionPublication
                && Interlocked.Exchange(ref _remaining, 0) == 1)
            {
                throw new IOException("Injected failure after the package store commit.");
            }
        }
    }
}
