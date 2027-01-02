using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Sunder.Core.TestSupport;
using Sunder.Package.Format;
using Sunder.Package.Projections;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.LocalState;
using Xunit;

namespace Sunder.Runtime.Host.Tests;

[Collection(RuntimeProcessIntegrationCollection.Name)]
public sealed class PackageStoreCoordinatorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeWorkerReinstallRequiresNewConsentForChangedBytesUnderTheSameManifest(bool changeCurrentRid)
    {
        var fixture = await CreateFixtureAsync();
        const string id = "test.standalone", version = "1.0.0";
        var rid = PackageTargetSelection.GetCurrentRuntimeIdentifier();
        var other = rid == "win-x64" ? "linux-x64" : "win-x64";
        var source = PortableTestPackage.Standalone(Path.Combine(fixture.Root, "source"), id, version, rid, other);
        var original = Path.Combine(fixture.Root, "one.sunderpkg");
        await SunderArchive.WriteDeterministicAsync(source, original);
        var manifest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(source, SunderPackageFormat.ManifestPath))));
        var consent = new PackageCapabilityConsent(id, version, manifest, [SunderPackageFormat.NativeWorkerV1Capability],
            PackageSessionPreparer.ComputeContentIdentity(source));
        var install = new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: original);
        foreach (var missing in new PackageCapabilityConsent?[] { null, consent with { SourcePackageContentIdentity = null } })
        {
            var refused = await fixture.Coordinator.ExecuteAsync([install with { CapabilityConsent = missing }]);
            Assert.False(refused.Success);
            Assert.Contains("explicit sensitive capability consent", Assert.Single(refused.Errors));
            Assert.Empty(await fixture.Store.ListAsync());
        }
        var result = await fixture.Coordinator.ExecuteAsync([install with { CapabilityConsent = consent }]);
        Assert.True(result.Success, string.Join("; ", result.Errors));
        var replace = new PackageStoreMutation(PackageStoreMutationKind.Upgrade, id, original, Reinstall: true);
        var repeated = await fixture.Coordinator.ExecuteAsync([replace]);
        Assert.True(repeated.Success, string.Join("; ", repeated.Errors));
        var record = Assert.Single(await fixture.Store.ListAsync());
        Assert.Equal(consent.SourcePackageContentIdentity, Assert.Single(record.CapabilityGrants).SourcePackageContentIdentity);
        Assert.Empty(record.ExecutionRuntimeBindings);
        var image = Path.Combine(source, NativeWorkerProfile.PayloadPath(changeCurrentRid ? rid : other));
        var bytes = File.ReadAllBytes(image);
        bytes[^1]++;
        File.WriteAllBytes(image, bytes);
        CanonicalPackageTestBuilder.WriteContentIndex(source);
        var changed = Path.Combine(fixture.Root, "two.sunderpkg");
        await SunderArchive.WriteDeterministicAsync(source, changed);
        var updated = consent with { SourcePackageContentIdentity = PackageSessionPreparer.ComputeContentIdentity(source) };
        Assert.NotEqual(consent.SourcePackageContentIdentity, updated.SourcePackageContentIdentity);
        replace = replace with { ArchiveFilePath = changed };
        foreach (var stale in new PackageCapabilityConsent?[] { null, consent })
        {
            var refused = await fixture.Coordinator.ExecuteAsync([replace with { CapabilityConsent = stale }]);
            Assert.False(refused.Success);
            Assert.Contains("explicit sensitive capability consent", Assert.Single(refused.Errors));
            Assert.Equal(record.ContentIdentity, Assert.Single(await fixture.Store.ListAsync()).ContentIdentity);
        }
        var crashing = CreateCoordinator(fixture.Paths, fixture.Store,
            new OneShotFaultInjector(PackageStoreFaultPoint.CatalogReplaced, simulatedCrash: true));
        await crashing.InitializeAsync();
        var preparation = await crashing.PrepareStageAsync([replace with { CapabilityConsent = updated }]);
        Assert.NotNull(preparation.Stage);
        await Assert.ThrowsAsync<PackageStoreSimulatedCrashException>(() => crashing.CommitStageAsync(preparation.Stage.StageId));
        await CreateCoordinator(fixture.Paths, fixture.Store).InitializeAsync();
        var recovered = Assert.Single(await fixture.Store.ListAsync());
        Assert.Equal(updated.SourcePackageContentIdentity, recovered.ContentIdentity);
        Assert.Equal(manifest, PackageSensitiveCapabilityPolicy.GetManifestSha256(recovered));
        Assert.Equal(recovered.ContentIdentity, Assert.Single(recovered.CapabilityGrants).SourcePackageContentIdentity);
        var invalid = recovered with { CapabilityGrants = record.CapabilityGrants };
        Assert.Empty(PackageSensitiveCapabilityPolicy.GetEffectiveCapabilities(invalid));
        Assert.Throws<InvalidDataException>(() => fixture.Store.ValidateCatalog([invalid]));
        var state = Path.Combine(fixture.Root, "state");
        RuntimeLocalState.EnsureInitialized(state);
        var preparer = new PackageSessionPreparer(projectionCache: new PackageProjectionCache(state));
        var errors = new List<string>();
        var session = Path.Combine(fixture.Root, "session");
        Assert.Null(await preparer.PrepareInstalledPackageAsync(0, invalid, invalid.InstallPath, session, errors, default));
        Assert.Contains("native Worker approval", Assert.Single(errors));
        errors.Clear();
        var prepared = await preparer.PrepareInstalledPackageAsync(0, recovered, recovered.InstallPath, session, errors, default);
        Assert.True(prepared is not null, string.Join("; ", errors));
        await using var projection = prepared.PackageProjectionLease;
        Assert.Null(prepared.ExecutionRuntimeBinding);
        Assert.Equal(recovered.ContentIdentity, projection!.CurrentReference!.SourceContentIdentity);
        Assert.Equal(File.ReadAllBytes(Path.Combine(source, NativeWorkerProfile.PayloadPath(rid))), File.ReadAllBytes(prepared.EntryAssemblyPath!));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task PortableWorkerRecoveryKeepsOriginalReleaseAndOnlyTheExactPlatform(bool ui, bool committed)
    {
        var fault = committed ? PackageStoreFaultPoint.CatalogReplaced : PackageStoreFaultPoint.CatalogReplacing;
        var fixture = await CreateFixtureAsync(new OneShotFaultInjector(fault, simulatedCrash: true));
        var current = PackageTargetSelection.GetCurrentRuntimeIdentifier();
        var other = current == "win-x64" ? "linux-x64" : "win-x64";
        const string id = "test.portable";
        var source = CanonicalPackageTestBuilder.WriteExplodedPackage(Path.Combine(fixture.Root, "source"),
            id, "1.0.0", typeof(PackageSessionOverlayTestPackageModule).Assembly.Location,
            roles: ["runtime"], runtimeIdentifiers: [current, other]);
        PortableTestPackage.Complete(source, ui);
        var identity = PackageSessionPreparer.ComputeContentIdentity(source);
        var archive = Path.Combine(fixture.Root, "portable.sunderpkg");
        await SunderArchive.WriteDeterministicAsync(source, archive);
        var preparation = await fixture.Coordinator.PrepareStageAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archive, ExecutionRuntimeBindings: [CreateRuntimeBinding()]),
        ]);
        Assert.NotNull(preparation.Stage);
        await Assert.ThrowsAsync<PackageStoreSimulatedCrashException>(() => fixture.Coordinator.CommitStageAsync(preparation.Stage.StageId));
        File.Delete(archive);
        await CreateCoordinator(fixture.Paths, fixture.Store).InitializeAsync();
        var installed = await fixture.Store.ListAsync();
        Assert.Empty(Directory.GetDirectories(fixture.Paths.StagingRootPath));
        Assert.Empty(Directory.GetDirectories(fixture.Paths.TransactionRootPath));
        var objects = fixture.Paths.LocalBrowserProjectionRootPath;
        Assert.Equal(ui && committed ? 1 : 0, Directory.Exists(objects) ? Directory.GetFiles(objects).Length : 0);
        if (!committed)
        {
            Assert.Empty(installed);
            Assert.False(Directory.Exists(fixture.Paths.GetInstalledPackagePath(id, "1.0.0")));
            return;
        }
        var record = Assert.Single(installed);
        Assert.Equal(identity, record.SourcePackageContentIdentity);
        Assert.Equal(identity, record.ContentIdentity);
        Assert.Equal(new InstalledPackageTargetRecord("runtime", current), Assert.Single(record.AcquiredTargets!));
        Assert.Equal(ui, Directory.Exists(Path.Combine(record.InstallPath, "ui")));
        Assert.False(Directory.Exists(Path.Combine(record.InstallPath, SunderUiInventory.ObjectRoot)));
        var foreign = Path.Combine("payload", "runtime", other);
        Assert.False(Directory.Exists(Path.Combine(record.InstallPath, foreign)));
        foreach (var name in new[] { SunderPackageFormat.ManifestPath, SunderPackageFormat.ContentIndexPath })
            Assert.Equal(File.ReadAllBytes(Path.Combine(source, name)), File.ReadAllBytes(Path.Combine(record.InstallPath, name)));
        var manifest = await fixture.Store.VerifyRetainedManifestAsync(record, default);
        Assert.Equal(2, manifest.Targets!.Count);
        Assert.Equal(ui, manifest.Ui is not null);
        Assert.False((await SunderPackageArchiveInspector.ValidateDevelopmentAsync(record.InstallPath, default)).Success);
        var errors = new List<string>();
        var cacheRoot = Path.Combine(fixture.Root, "projection-cache");
        RuntimeLocalState.EnsureInitialized(cacheRoot);
        var preparer = new PackageSessionPreparer(current, projectionCache: new PackageProjectionCache(cacheRoot));
        var package = await preparer.PrepareInstalledPackageAsync(0, record, record.InstallPath, Path.Combine(fixture.Root, "session"), errors, default);
        Assert.True(package is not null, string.Join("; ", errors));
        await using (package.PackageProjectionLease)
        {
            Assert.Equal(PackageHostRoles.Runtime | (ui ? PackageHostRoles.Ui : PackageHostRoles.None), package.HostRoles);
            Assert.Equal(current, package.SelectedTargetKey!.Value.Rid);
            Assert.True(File.Exists(package.EntryAssemblyPath));
            Assert.False(Directory.Exists(Path.Combine(package.ShadowFolder, "ui")));
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Store.VerifyRetainedManifestAsync(
            record with { AcquiredTargets = [] }, default));
        Directory.CreateDirectory(Path.Combine(record.InstallPath, foreign));
        File.WriteAllText(Path.Combine(record.InstallPath, foreign, "extra.txt"), "extra");
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Store.VerifyRetainedManifestAsync(record, default));
    }

    [Fact]
    public async Task PortableObjectsAreVerifiedPerReleaseAndKeptUntilTheLastOwnerIsRemoved()
    {
        var fixture = await CreateFixtureAsync();
        var paths = fixture.Paths;
        var store = fixture.Store;
        const string first = "test.first", second = "test.second";
        async Task<PackageStoreMutation> Prepare(string id, string version, string? content = null)
        {
            var source = CanonicalPackageTestBuilder.WriteExplodedPackage(Path.Combine(fixture.Root, id + version),
                id, version, typeof(PackageSessionOverlayTestPackageModule).Assembly.Location, roles: []);
            Directory.Delete(Path.Combine(source, "payload/shared/lib"), recursive: true);
            PortableTestPackage.Complete(source, true, entry: content);
            var archive = source + ".sunderpkg";
            await SunderArchive.WriteDeterministicAsync(source, archive);
            return version == "1.0.0" ? new(PackageStoreMutationKind.Install, ArchiveFilePath: archive)
                : new(PackageStoreMutationKind.Upgrade, id, archive);
        }

        var install = await Prepare(first, "1.0.0");
        var pending = await fixture.Coordinator.PrepareStageAsync([install]);
        using (var read = await store.OpenReadAsync(default))
        using (var cancelled = new CancellationTokenSource())
        {
            var commit = fixture.Coordinator.CommitStageAsync(pending.Stage!.StageId, cancelled.Token);
            Assert.False(commit.IsCompleted);
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => commit.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        Assert.False(Directory.Exists(paths.LocalBrowserProjectionRootPath));
        Assert.Empty(Directory.GetFileSystemEntries(paths.StagingRootPath));
        var added = await fixture.Coordinator.ExecuteAsync([install, await Prepare(second, "1.0.0")]);
        Assert.True(added.Success, added.Message);
        var original = await store.ListAsync();
        Assert.Equal(2, original.Count);
        var shared = Assert.Single(Directory.GetFiles(paths.LocalBrowserProjectionRootPath));
        var bytes = await File.ReadAllBytesAsync(shared);
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        Assert.Equal(digest + ".ui", Path.GetFileName(shared));
        foreach (var package in original)
        {
            Assert.False(Directory.Exists(Path.Combine(package.InstallPath, SunderUiInventory.ObjectRoot)));
            var manifest = await store.VerifyRetainedManifestAsync(package, default);
            Assert.NotNull(manifest.Ui);
            Assert.Contains(new InstalledPackageContentRecord(SunderUiInventory.ObjectRoot + digest, digest, bytes.Length),
                package.ContentInventory);
        }

        // The shared store must never provide an alternate, unchecked copy in the package tree.
        var duplicate = Path.Combine(original[0].InstallPath, SunderUiInventory.ObjectRoot, digest);
        Directory.CreateDirectory(Path.GetDirectoryName(duplicate)!);
        File.Copy(shared, duplicate);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.VerifyRetainedManifestAsync(original[0], default));
        File.Delete(duplicate);

        // Even a byte-identical link must not become a deletion alias outside the catalog.
        var link = Path.Combine(fixture.Root, "alias");
        Assert.True(OperatingSystem.IsWindows() ? CreateHardLinkWindows(link, shared, 0) : CreateHardLinkUnix(shared, link) == 0,
            $"Could not create the hard link: {Marshal.GetLastPInvokeError()}");
        await Assert.ThrowsAsync<InvalidDataException>(() => store.VerifyRetainedManifestAsync(original[0], default));
        Assert.Throws<InvalidDataException>(() => LocalBrowserProjectionStore.OpenObject(paths, digest));
        Assert.Throws<InvalidDataException>(() => LocalBrowserProjectionStore.CollectGarbage(paths, [], default));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(link));
        File.Delete(link);

        var upgrade = await Prepare(first, "2.0.0", "export function mount(){return {dispose(){}}} // second release");
        var prepared = await fixture.Coordinator.PrepareStageAsync([upgrade]);
        var staged = Assert.Single(Directory.GetFiles(paths.StagingRootPath, "*", SearchOption.AllDirectories),
            path => Path.GetFileName(path).Length == 64);
        var changed = await File.ReadAllBytesAsync(staged);
        changed[0] ^= 1;
        await File.WriteAllBytesAsync(staged, changed);
        var rejected = await fixture.Coordinator.CommitStageAsync(prepared.Stage!.StageId);
        Assert.False(rejected.Success);
        Assert.Contains("Staged UI object changed", rejected.Message);
        Assert.True(PackageStorePolicy.CatalogsEqual(original, await store.ListAsync()));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(shared));
        Assert.Empty(Directory.GetFileSystemEntries(paths.StagingRootPath));

        // Fail publication of the second release after the first object moved.
        // A queued verifier must see the original catalog and restored directory.
        var other = await Prepare(second, "2.0.0", "export function mount(){return {dispose(){}}} // different");
        var batch = await fixture.Coordinator.PrepareStageAsync([upgrade, other]);
        var secondStage = Assert.Single(Directory.GetFiles(paths.StagingRootPath, "*", SearchOption.AllDirectories),
            path => Path.GetFileName(path).Length == 64 && File.ReadAllText(path).EndsWith("// different", StringComparison.Ordinal));
        File.WriteAllText(secondStage + ".unexpected", "extra");
        Task<PackageOperationResult> commitBatch;
        Task<SunderPackageManifest> verify;
        using (await store.OpenReadAsync(default))
        {
            commitBatch = fixture.Coordinator.CommitStageAsync(batch.Stage!.StageId);
            verify = store.VerifyRetainedManifestAsync(original[0], default);
            Assert.False(verify.IsCompleted);
        }
        var rolledBack = await commitBatch.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(rolledBack.Success);
        Assert.Contains("Staged UI object inventory changed", rolledBack.Message);
        Assert.Equal("1.0.0", (await verify.WaitAsync(TimeSpan.FromSeconds(10))).Version);
        Assert.True(PackageStorePolicy.CatalogsEqual(original, await store.ListAsync()));
        Assert.Empty(Directory.GetFileSystemEntries(paths.StagingRootPath));
        await fixture.Coordinator.InitializeAsync();
        Assert.Equal(shared, Assert.Single(Directory.GetFiles(paths.LocalBrowserProjectionRootPath)));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(shared));

        var updated = await fixture.Coordinator.ExecuteAsync([upgrade, new PackageStoreMutation(PackageStoreMutationKind.Disable, second)]);
        Assert.True(updated.Success, updated.Message);
        var restarted = CreateCoordinator(paths, store);
        await restarted.InitializeAsync();
        Assert.Equal(2, Directory.GetFiles(paths.LocalBrowserProjectionRootPath).Length);
        var replacement = (await store.GetAsync(first))!;
        var declaration = await store.VerifyRetainedManifestAsync(replacement, default);
        var presentations = new BrowserPresentationSource(paths, store);
        var admission = new CompanionBrowserAccess.Admission(
            new(first, PackageSourceKind.Installed, replacement.InstallPath, Manifest: declaration), replacement);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            presentations.ObjectAsync(admission, new("view.js", bytes.Length, digest), default));
        Assert.True((await restarted.ExecuteAsync([new PackageStoreMutation(PackageStoreMutationKind.Uninstall, first)])).Success);
        Assert.Equal(shared, Assert.Single(Directory.GetFiles(paths.LocalBrowserProjectionRootPath)));
        var disabled = Assert.Single(await store.ListAsync());
        Assert.False(disabled.IsEnabled);
        Assert.NotNull((await store.VerifyRetainedManifestAsync(disabled, default)).Ui);
        Assert.True((await restarted.ExecuteAsync([new PackageStoreMutation(PackageStoreMutationKind.Uninstall, second)])).Success);
        Assert.Empty(Directory.GetFileSystemEntries(paths.LocalBrowserProjectionRootPath));
    }

    [Fact]
    public async Task Batch_ValidatesOneFinalCatalogAndCommitsDependenciesAtomically()
    {
        var fixture = await CreateFixtureAsync();
        var dependent = CreatePackageArchive(
            fixture.Root,
            "test.dependent",
            "1.0.0",
            [new InstalledPackageDependencyRecord("test.dependency", ">=1.0.0 <2.0.0")]);
        var dependency = CreatePackageArchive(fixture.Root, "test.dependency", "1.0.0");

        var result = await fixture.Coordinator.ExecuteAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: dependent),
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: dependency),
        ]);

        Assert.True(result.Success, string.Join(Environment.NewLine, result.Errors));
        Assert.Equal(
            ["test.dependency", "test.dependent"],
            (await fixture.Store.ListAsync()).Select(package => package.PackageId).Order(StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ArchiveMutation_OverlaysSuppliedExactRuntimeBindingsOnlyAtCommit()
    {
        var fixture = await CreateFixtureAsync();
        var binding = CreateRuntimeBinding();
        var archive = CreatePackageArchive(fixture.Root, "test.bound", "1.0.0");

        var preparation = await fixture.Coordinator.PrepareStageAsync([
            new PackageStoreMutation(
                PackageStoreMutationKind.Install,
                ArchiveFilePath: archive,
                ExecutionRuntimeBindings: [binding]),
        ]);

        Assert.True(preparation.Success, preparation.Failure?.Message);
        Assert.Equal(
            binding,
            Assert.Single(Assert.Single(preparation.Stage!.ProspectivePackages).ExecutionRuntimeBindings));
        Assert.Contains(
            binding,
            (await fixture.Coordinator.CaptureExecutionRuntimeGarbageCollectionAuthorityAsync(CancellationToken.None))
            .PackageBindings);
        Assert.Empty(await fixture.Store.ListAsync());
        Assert.False(File.Exists(fixture.Paths.StateFilePath));
        Assert.False(Directory.Exists(fixture.Paths.GetInstalledPackagePath("test.bound", "1.0.0")));

        var committed = await fixture.Coordinator.CommitStageAsync(preparation.Stage.StageId);

        Assert.True(committed.Success, string.Join(Environment.NewLine, committed.Errors));
        Assert.Equal(binding, Assert.Single(Assert.Single(await fixture.Store.ListAsync()).ExecutionRuntimeBindings));
        Assert.Contains(
            binding,
            (await fixture.Coordinator.CaptureExecutionRuntimeGarbageCollectionAuthorityAsync(CancellationToken.None))
            .PackageBindings);
        Assert.True(Directory.Exists(fixture.Paths.GetInstalledPackagePath("test.bound", "1.0.0")));
    }

    [Fact]
    public async Task ArchiveMutation_WhenSuppliedBindingMismatchesManifest_RejectsWholeBatch()
    {
        var fixture = await CreateFixtureAsync();
        var validArchive = CreatePackageArchive(fixture.Root, "test.valid", "1.0.0", browser: true);
        var mismatchedArchive = CreatePackageArchive(fixture.Root, "test.mismatch", "1.0.0");
        var mismatchedBinding = CreateRuntimeBinding(runtimeVersion: "10.0.13");

        var preparation = await fixture.Coordinator.PrepareStageAsync([
            new PackageStoreMutation(
                PackageStoreMutationKind.Install,
                ArchiveFilePath: validArchive,
                ExecutionRuntimeBindings: [CreateRuntimeBinding()]),
            new PackageStoreMutation(
                PackageStoreMutationKind.Install,
                ArchiveFilePath: mismatchedArchive,
                ExecutionRuntimeBindings: [mismatchedBinding]),
        ]);

        Assert.False(preparation.Success);
        Assert.Null(preparation.Stage);
        Assert.Contains("strict manifest", preparation.Failure?.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await fixture.Store.ListAsync());
        Assert.False(Directory.Exists(fixture.Paths.GetInstalledPackagePath("test.valid", "1.0.0")));
        Assert.False(Directory.Exists(fixture.Paths.GetInstalledPackagePath("test.mismatch", "1.0.0")));
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.StagingRootPath));
    }

    [Fact]
    public async Task RuntimeRebind_CommitsMetadataOnlyAndPreservesEveryOtherPackageFieldAndFile()
    {
        var faultRecorder = new RecordingFaultInjector();
        var fixture = await CreateInstalledFixtureAsync(CreateRuntimeBinding(), faultRecorder);
        var before = Assert.Single(await fixture.Store.ListAsync());
        var removal = PackageStorePolicy.CreateUninstallPlan(before.PackageId, [before]);
        var filesBefore = SnapshotPackageFiles(before.InstallPath);
        var desiredBinding = CreateRuntimeBinding(
            runtimeVersion: "11.0.2",
            artifactOrdinal: 2,
            manifestHash: 'c',
            artifactHash: 'd',
            runtimePolicyRevision: 2);

        var preparation = await fixture.Coordinator.PrepareStageAsync([
            new PackageExecutionRuntimeRebindMutation(
                before.PackageId,
                before,
                [desiredBinding]),
        ]);

        Assert.True(preparation.Success, preparation.Failure?.Message);
        Assert.Empty(preparation.Stage!.PreparationSourcePaths);
        Assert.Equal(desiredBinding, Assert.Single(Assert.Single(preparation.Stage.ProspectivePackages).ExecutionRuntimeBindings));
        var unchanged = Assert.Single(await fixture.Store.ListAsync());
        AssertPackageFieldsExceptBindingsEqual(before, unchanged);
        Assert.Equal(Assert.Single(before.ExecutionRuntimeBindings), Assert.Single(unchanged.ExecutionRuntimeBindings));

        var committed = await fixture.Coordinator.CommitStageAsync(preparation.Stage.StageId);

        Assert.True(committed.Success, string.Join(Environment.NewLine, committed.Errors));
        var after = Assert.Single(await fixture.Store.ListAsync());
        AssertPackageFieldsExceptBindingsEqual(before, after);
        Assert.Equal(desiredBinding, Assert.Single(after.ExecutionRuntimeBindings));
        AssertPackageFilesEqual(filesBefore, SnapshotPackageFiles(after.InstallPath));
        Assert.DoesNotContain(PackageStoreFaultPoint.DirectoryMoveBefore, faultRecorder.Points);
        Assert.DoesNotContain(PackageStoreFaultPoint.DirectoryMoveAfter, faultRecorder.Points);
        Assert.DoesNotContain(PackageStoreFaultPoint.PayloadMoved, faultRecorder.Points);

        var stale = await fixture.Coordinator.ExecuteAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Uninstall, before.PackageId, ConfirmationToken: removal.ConfirmationToken),
        ]);
        Assert.False(stale.Success);
        Assert.Contains("missing or stale", stale.Message, StringComparison.Ordinal);
        Assert.True(PackageStorePolicy.CatalogsEqual([after], await fixture.Store.ListAsync()));
    }

    [Fact]
    public async Task RuntimeRebind_WhenExpectedPackageIsStale_RejectsWithoutMutation()
    {
        var fixture = await CreateInstalledFixtureAsync(CreateRuntimeBinding());
        var current = Assert.Single(await fixture.Store.ListAsync());
        var staleExpected = current with { InstalledAtUtc = current.InstalledAtUtc.AddTicks(1) };
        var desiredBinding = CreateRuntimeBinding(
            runtimeVersion: "11.0.2",
            artifactOrdinal: 2,
            manifestHash: 'c',
            artifactHash: 'd',
            runtimePolicyRevision: 2);

        var preparation = await fixture.Coordinator.PrepareStageAsync([
            new PackageExecutionRuntimeRebindMutation(
                current.PackageId,
                staleExpected,
                [desiredBinding]),
        ]);

        Assert.False(preparation.Success);
        Assert.Null(preparation.Stage);
        Assert.Contains("stale", preparation.Failure?.Message, StringComparison.OrdinalIgnoreCase);
        var persisted = Assert.Single(await fixture.Store.ListAsync());
        AssertPackageFieldsExceptBindingsEqual(current, persisted);
        Assert.Equal(Assert.Single(current.ExecutionRuntimeBindings), Assert.Single(persisted.ExecutionRuntimeBindings));
    }

    [Fact]
    public async Task UninstallPlan_RequiresExactCascadeConsentAndReportsRemovedPackages()
    {
        var fixture = await CreateFixtureAsync();
        var dependent = CreatePackageArchive(
            fixture.Root,
            "test.dependent",
            "1.0.0",
            [new InstalledPackageDependencyRecord("test.dependency", ">=1.0.0 <2.0.0")]);
        var dependency = CreatePackageArchive(fixture.Root, "test.dependency", "1.0.0");
        Assert.True((await fixture.Coordinator.ExecuteAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: dependency),
        ])).Success);
        var directOnly = PackageStorePolicy.CreateUninstallPlan("test.dependency", await fixture.Store.ListAsync());
        Assert.True((await fixture.Coordinator.ExecuteAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: dependent),
        ])).Success);
        var expanded = await fixture.Coordinator.ExecuteAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Uninstall, "test.dependency", AllowCascade: true, ConfirmationToken: directOnly.ConfirmationToken),
        ]);
        Assert.False(expanded.Success);
        Assert.Contains("missing or stale", expanded.Message, StringComparison.Ordinal);
        var plan = PackageStorePolicy.CreateUninstallPlan("test.dependency", await fixture.Store.ListAsync());
        var retainedDataPath = Path.Combine(fixture.Paths.PackageDataRootPath, "test.dependency", "data", "state.json");
        Directory.CreateDirectory(Path.GetDirectoryName(retainedDataPath)!);
        await File.WriteAllTextAsync(retainedDataPath, "{}");

        var denied = await fixture.Coordinator.ExecuteAsync([
            new PackageStoreMutation(
                PackageStoreMutationKind.Uninstall,
                "test.dependency",
                ConfirmationToken: plan.ConfirmationToken),
        ]);

        Assert.False(denied.Success);
        Assert.Contains("cascade consent", denied.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["test.dependency"], plan.DirectRemovals.Select(package => package.PackageId));
        Assert.Equal(["test.dependent"], plan.CascadingRemovals.Select(package => package.PackageId));
        Assert.Equal(PackageUninstallDataBehavior.Retain, plan.DataBehavior);
        Assert.Equal(plan.ExpectedRemovalPackageIds, plan.ReloadImpact.RemovedPackageIds);

        Assert.True((await fixture.Coordinator.ExecuteAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Disable, "test.dependent"),
        ])).Success);
        var stale = await fixture.Coordinator.ExecuteAsync([
            new PackageStoreMutation(
                PackageStoreMutationKind.Uninstall,
                "test.dependency",
                AllowCascade: true,
                ConfirmationToken: plan.ConfirmationToken),
        ]);
        Assert.False(stale.Success);
        Assert.Contains("stale", stale.Message, StringComparison.OrdinalIgnoreCase);
        var refreshedPlan = PackageStorePolicy.CreateUninstallPlan(
            "test.dependency",
            await fixture.Store.ListAsync());

        var committed = await fixture.Coordinator.ExecuteAsync([
            new PackageStoreMutation(
                PackageStoreMutationKind.Uninstall,
                "test.dependency",
                AllowCascade: true,
                ConfirmationToken: refreshedPlan.ConfirmationToken),
        ]);

        Assert.True(committed.Success, string.Join(Environment.NewLine, committed.Errors));
        Assert.Empty(await fixture.Store.ListAsync());
        Assert.Equal(["test.dependency", "test.dependent"], committed.ChangeSet.RemovedPackageIds);
        Assert.True(File.Exists(retainedDataPath));
    }

    [Fact]
    public async Task Batch_WhenFinalGraphContainsCycle_CommitsNothing()
    {
        var fixture = await CreateFixtureAsync();
        var first = CreatePackageArchive(
            fixture.Root,
            "test.first",
            "1.0.0",
            [new InstalledPackageDependencyRecord("test.second", ">=1.0.0")]);
        var second = CreatePackageArchive(
            fixture.Root,
            "test.second",
            "1.0.0",
            [new InstalledPackageDependencyRecord("test.first", ">=1.0.0")]);

        var result = await fixture.Coordinator.ExecuteAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: first),
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: second),
        ]);

        Assert.False(result.Success);
        Assert.Contains(result.Errors, error => error.Contains("cycle", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(await fixture.Store.ListAsync());
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.InstalledRootPath));
    }

    [Theory]
    [InlineData((int)PackageStoreFaultPoint.DurableCommitStarted, false)]
    [InlineData((int)PackageStoreFaultPoint.JournalPrepared, false)]
    [InlineData((int)PackageStoreFaultPoint.PayloadsCommitting, false)]
    [InlineData((int)PackageStoreFaultPoint.PayloadMoved, false)]
    [InlineData((int)PackageStoreFaultPoint.PayloadsCommitted, false)]
    [InlineData((int)PackageStoreFaultPoint.CatalogReplacing, false)]
    [InlineData((int)PackageStoreFaultPoint.CatalogReplaced, true)]
    [InlineData((int)PackageStoreFaultPoint.CatalogCommitRecording, true)]
    [InlineData((int)PackageStoreFaultPoint.CatalogCommitted, true)]
    [InlineData((int)PackageStoreFaultPoint.Cleanup, true)]
    public async Task FaultAtTransactionPhase_StartupRecoveryProducesWholeCatalog(
        int faultPointValue,
        bool expectedCommitted)
    {
        var faultPoint = (PackageStoreFaultPoint)faultPointValue;
        var injector = new OneShotFaultInjector(faultPoint, simulatedCrash: true);
        var fixture = await CreateFixtureAsync(injector);
        var browser = faultPoint is PackageStoreFaultPoint.CatalogReplacing or PackageStoreFaultPoint.CatalogReplaced;
        var archive = CreatePackageArchive(fixture.Root, "test.package", "1.0.0", browser: browser);
        var preparation = await fixture.Coordinator.PrepareStageAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archive),
        ]);
        Assert.NotNull(preparation.Stage);

        if (faultPoint == PackageStoreFaultPoint.Cleanup)
        {
            var result = await fixture.Coordinator.CommitStageAsync(preparation.Stage!.StageId);
            Assert.True(result.Success);
        }
        else
        {
            await Assert.ThrowsAsync<PackageStoreSimulatedCrashException>(
                () => fixture.Coordinator.CommitStageAsync(preparation.Stage!.StageId));
        }

        File.Delete(archive);
        var recovery = CreateCoordinator(fixture.Paths, fixture.Store);
        await recovery.InitializeAsync();

        var installed = await fixture.Store.ListAsync();
        Assert.Equal(expectedCommitted, installed.Count == 1);
        Assert.Equal(expectedCommitted, Directory.Exists(fixture.Paths.GetInstalledPackagePath("test.package", "1.0.0")));
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.TransactionRootPath));
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.StagingRootPath));
        var retained = fixture.Paths.LocalBrowserProjectionRootPath;
        if (!browser || !expectedCommitted)
        {
            Assert.False(Directory.Exists(retained) && Directory.EnumerateFileSystemEntries(retained).Any());
            return;
        }

        var package = Assert.Single(installed);
        Assert.DoesNotContain(package.AcquiredTargets!, target => target.Rid == "browser-wasm");
        Assert.False(Directory.Exists(Path.Combine(package.InstallPath, "payload", "app", "browser-wasm")));
        var projection = Assert.Single(Directory.GetFiles(retained));
        var sha = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(projection)));
        Assert.Equal(sha, package.LocalBrowserArchiveSha256);
        Assert.Equal(sha + ".zip", Path.GetFileName(projection));
        var extracted = Path.Combine(fixture.Root, "browser");
        var inspection = await SunderPackageProjectionArchiveInspector.ExtractAndValidateAsync(projection, extracted);
        Assert.True(inspection.Success, string.Join(" | ", inspection.Errors));
        Assert.Equal(package.Provenance.SourceIdentity, inspection.Descriptor!.SourceArchiveSha256);
        Assert.Equal(SunderPackageProjectionKey.App("browser-wasm"), inspection.ExtractedProjection!.Key);
        Assert.Equal("payload/app/browser-wasm/index.html", Assert.Single(inspection.ExtractedProjection.PayloadPaths).ToString());
        Assert.Equal("<!doctype html>", await File.ReadAllTextAsync(Path.Combine(extracted, "payload/app/browser-wasm/index.html")));
    }

    [Fact]
    public async Task ChangedStagedBrowserArchive_RollsBackNativeUpgradeAndRetainsPreviousPresentation()
    {
        var fixture = await CreateFixtureAsync();
        var original = CreatePackageArchive(fixture.Root, "test.package", "1.0.0", browser: true);
        var installed = await fixture.Coordinator.ExecuteAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: original),
        ]);
        Assert.True(installed.Success, installed.Message);
        var initial = Assert.Single(await fixture.Store.ListAsync());
        var retained = Assert.Single(Directory.GetFiles(fixture.Paths.LocalBrowserProjectionRootPath));
        var bytes = await File.ReadAllBytesAsync(retained);
        var replacement = CreatePackageArchive(fixture.Root, "test.package", "2.0.0", browser: true);
        var preparation = await fixture.Coordinator.PrepareStageAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Upgrade, "test.package", replacement),
        ]);
        Assert.True(preparation.Success, preparation.Failure?.Message);
        var staged = Assert.Single(Directory.GetFiles(fixture.Paths.StagingRootPath, "*.zip", SearchOption.AllDirectories));
        await File.AppendAllTextAsync(staged, "changed");

        var result = await fixture.Coordinator.CommitStageAsync(preparation.Stage!.StageId);
        Assert.False(result.Success);
        Assert.Contains("Staged Browser projection changed", result.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.StagingRootPath));
        await CreateCoordinator(fixture.Paths, fixture.Store).InitializeAsync();
        Assert.True(PackageStorePolicy.CatalogsEqual([initial], await fixture.Store.ListAsync()));
        Assert.True(Directory.Exists(initial.InstallPath));
        Assert.False(Directory.Exists(fixture.Paths.GetInstalledPackagePath("test.package", "2.0.0")));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(fixture.Paths.LocalBrowserProjectionRootPath))));
    }

    [Fact]
    public async Task PrepareStage_PersistsPreparedCutoverBeforeReturningCandidate()
    {
        var fixture = await CreateFixtureAsync();
        var archive = CreatePackageArchive(fixture.Root, "test.package", "1.0.0", browser: true);

        var preparation = await fixture.Coordinator.PrepareStageAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archive),
        ]);

        var stage = Assert.IsType<PackageStorePreparedStage>(preparation.Stage);
        var journal = ReadJournal(fixture.Paths, stage.StageId);
        Assert.Equal(5, journal.SchemaVersion);
        Assert.Equal(PackageStoreCutoverPhase.Prepared, journal.CutoverPhase);
        Assert.Equal(PackageStoreTransactionPhase.Prepared, journal.Phase);
        Assert.False(journal.RequiresRuntimePublication);
        Assert.Empty(await fixture.Store.ListAsync());

        Assert.True(await fixture.Coordinator.DiscardStageAsync(stage.StageId));
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.TransactionRootPath));
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.StagingRootPath));
        Assert.False(Directory.Exists(fixture.Paths.LocalBrowserProjectionRootPath));
    }

    [Fact]
    public async Task PreparedCutoverCrash_StartupRecoveryRestoresPreviousCatalog()
    {
        var fixture = await CreateFixtureAsync(
            new OneShotFaultInjector(PackageStoreFaultPoint.CutoverPrepared, simulatedCrash: true));
        var archive = CreatePackageArchive(fixture.Root, "test.package", "1.0.0");

        await Assert.ThrowsAsync<PackageStoreSimulatedCrashException>(() =>
            fixture.Coordinator.PrepareStageAsync([
                new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archive),
            ]));

        Assert.NotEmpty(Directory.EnumerateDirectories(fixture.Paths.TransactionRootPath));
        var recovery = CreateCoordinator(fixture.Paths, fixture.Store);
        await recovery.InitializeAsync();

        Assert.Empty(await fixture.Store.ListAsync());
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.TransactionRootPath));
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.StagingRootPath));
    }

    [Fact]
    public async Task DurableLifecycleCutover_RemainsUntilRecoveredGenerationCompletes()
    {
        var fixture = await CreateFixtureAsync();
        var archive = CreatePackageArchive(fixture.Root, "test.package", "1.0.0");
        var preparation = await fixture.Coordinator.PrepareStageAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archive),
        ]);
        var stageId = Assert.IsType<string>(preparation.Stage?.StageId);
        await fixture.Coordinator.AdvanceCutoverPhaseAsync(
            stageId,
            PackageStoreCutoverPhase.PreLaunchPolicyConfirmed);
        await fixture.Coordinator.AdvanceCutoverPhaseAsync(stageId, PackageStoreCutoverPhase.CandidateReady);
        await fixture.Coordinator.AdvanceCutoverPhaseAsync(
            stageId,
            PackageStoreCutoverPhase.PreCommitPolicyConfirmed);

        var commit = await fixture.Coordinator.CommitStageWithOutcomeAsync(
            stageId,
            CancellationToken.None,
            retainCutoverForPublication: true);

        Assert.Equal(PackageStoreCommitDisposition.Committed, commit.Disposition);
        var durable = ReadJournal(fixture.Paths, stageId);
        Assert.True(durable.RequiresRuntimePublication);
        Assert.Equal(PackageStoreCutoverPhase.DurableCommitted, durable.CutoverPhase);
        Assert.Equal(PackageStoreTransactionPhase.Completed, durable.Phase);

        var blockedArchive = CreatePackageArchive(fixture.Root, "test.second", "1.0.0");
        var blocked = await fixture.Coordinator.PrepareStageAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: blockedArchive),
        ]);
        Assert.False(blocked.Success);
        Assert.Contains("reconciliation", blocked.Failure?.Message, StringComparison.OrdinalIgnoreCase);

        var recovery = CreateCoordinator(fixture.Paths, fixture.Store);
        await recovery.InitializeAsync();
        Assert.True(Directory.Exists(Path.Combine(fixture.Paths.TransactionRootPath, stageId)));

        Assert.Empty(await recovery.CompleteRecoveredCutoversAsync(
            CancellationToken.None,
            acknowledgeEmptyGeneration: true));
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.TransactionRootPath));
        Assert.Equal("test.package", Assert.Single(await fixture.Store.ListAsync()).PackageId);
    }

    [Fact]
    public async Task CompletedCutover_DisarmsSnapshotsAndAllowsCleanupAfterNewerCatalogCommit()
    {
        var fixture = await CreateFixtureAsync();
        var originalArchive = CreatePackageArchive(fixture.Root, "test.package", "1.0.0");
        Assert.True((await fixture.Coordinator.ExecuteAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: originalArchive),
        ])).Success);
        var packageDataPath = Path.Combine(fixture.Paths.PackageDataRootPath, "test.package", "data");
        Directory.CreateDirectory(packageDataPath);
        var statePath = Path.Combine(packageDataPath, "state.json");
        await File.WriteAllTextAsync(statePath, "before");

        var coordinator = CreateCoordinator(
            fixture.Paths,
            fixture.Store,
            new OneShotFaultInjector(PackageStoreFaultPoint.Cleanup, simulatedCrash: false));
        await coordinator.InitializeAsync();
        var replacementArchive = CreatePackageArchive(fixture.Root, "test.package", "2.0.0");
        var preparation = await coordinator.PrepareStageAsync([
            new PackageStoreMutation(
                PackageStoreMutationKind.Upgrade,
                "test.package",
                replacementArchive),
        ]);
        var stageId = Assert.IsType<string>(preparation.Stage?.StageId);
        await coordinator.AdvanceCutoverPhaseAsync(stageId, PackageStoreCutoverPhase.PreLaunchPolicyConfirmed);
        await coordinator.AdvanceCutoverPhaseAsync(stageId, PackageStoreCutoverPhase.CandidateReady);
        await coordinator.AdvanceCutoverPhaseAsync(stageId, PackageStoreCutoverPhase.PreCommitPolicyConfirmed);
        var commit = await coordinator.CommitStageWithOutcomeAsync(
            stageId,
            CancellationToken.None,
            retainCutoverForPublication: true);
        Assert.Equal(PackageStoreCommitDisposition.Committed, commit.Disposition);
        Assert.Equal(PackageStoreTransactionPhase.CleanupPending, ReadJournal(fixture.Paths, stageId).Phase);
        await coordinator.AdvanceCutoverPhaseAsync(stageId, PackageStoreCutoverPhase.GenerationCommitAcknowledged);
        await coordinator.AdvanceCutoverPhaseAsync(stageId, PackageStoreCutoverPhase.OldGenerationStopped);
        await File.WriteAllTextAsync(statePath, "published");

        Assert.Empty(await coordinator.CompleteCutoverAsync(stageId));

        var completed = ReadJournal(fixture.Paths, stageId);
        Assert.Equal(PackageStoreCutoverPhase.Completed, completed.CutoverPhase);
        Assert.Equal(PackageStoreTransactionPhase.CleanupPending, completed.Phase);
        Assert.Equal("published", await File.ReadAllTextAsync(statePath));

        var laterArchive = CreatePackageArchive(fixture.Root, "test.later", "1.0.0");
        var later = await coordinator.ExecuteAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: laterArchive),
        ]);
        Assert.True(later.Success, string.Join(Environment.NewLine, later.Errors));

        await CreateCoordinator(fixture.Paths, fixture.Store).InitializeAsync();

        Assert.Equal("published", await File.ReadAllTextAsync(statePath));
        Assert.Equal(
            ["test.later", "test.package"],
            (await fixture.Store.ListAsync()).Select(static package => package.PackageId).Order().ToArray());
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.TransactionRootPath));
    }

    [Fact]
    public async Task PreparedStageRecovery_DoesNotOverwriteAConsistentNewerCatalog()
    {
        var fixture = await CreateFixtureAsync();
        var staleArchive = CreatePackageArchive(fixture.Root, "test.stale", "1.0.0");
        var committedArchive = CreatePackageArchive(fixture.Root, "test.committed", "1.0.0");
        var stale = await fixture.Coordinator.PrepareStageAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: staleArchive),
        ]);
        Assert.True(stale.Success, stale.Failure?.Message);

        var committed = await fixture.Coordinator.ExecuteAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: committedArchive),
        ]);
        Assert.True(committed.Success, string.Join(Environment.NewLine, committed.Errors));

        var recovery = CreateCoordinator(fixture.Paths, fixture.Store);
        await recovery.InitializeAsync();

        Assert.Equal("test.committed", Assert.Single(await fixture.Store.ListAsync()).PackageId);
        Assert.False(Directory.Exists(fixture.Paths.GetInstalledPackagePath("test.stale", "1.0.0")));
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.TransactionRootPath));
    }

    [Fact]
    public async Task DurableInstallRecoveryPreservesOwnedPackageWrites()
    {
        var fixture = await CreateFixtureAsync();
        var archive = CreatePackageArchive(fixture.Root, "test.package", "1.0.0");
        var preparation = await fixture.Coordinator.PrepareStageAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archive),
        ]);
        var stageId = Assert.IsType<string>(preparation.Stage?.StageId);
        await fixture.Coordinator.AdvanceCutoverPhaseAsync(
            stageId,
            PackageStoreCutoverPhase.PreLaunchPolicyConfirmed);
        await fixture.Coordinator.AdvanceCutoverPhaseAsync(stageId, PackageStoreCutoverPhase.CandidateReady);
        await fixture.Coordinator.AdvanceCutoverPhaseAsync(
            stageId,
            PackageStoreCutoverPhase.PreCommitPolicyConfirmed);
        var commit = await fixture.Coordinator.CommitStageWithOutcomeAsync(
            stageId,
            CancellationToken.None,
            retainCutoverForPublication: true);
        Assert.Equal(PackageStoreCommitDisposition.Committed, commit.Disposition);
        await fixture.Coordinator.AdvanceCutoverPhaseAsync(
            stageId,
            PackageStoreCutoverPhase.GenerationCommitAcknowledged);
        await fixture.Coordinator.AdvanceCutoverPhaseAsync(
            stageId,
            PackageStoreCutoverPhase.OldGenerationStopped);

        var packageDataRoot = Path.Combine(fixture.Paths.PackageDataRootPath, "test.package");
        var dataPath = Path.Combine(packageDataRoot, "data");
        var workspacePath = Path.Combine(packageDataRoot, "workspace");
        var filesPath = Path.Combine(packageDataRoot, "files");
        Directory.CreateDirectory(dataPath);
        Directory.CreateDirectory(workspacePath);
        Directory.CreateDirectory(filesPath);
        await File.WriteAllTextAsync(Path.Combine(dataPath, "state.json"), "before-state");
        await File.WriteAllTextAsync(Path.Combine(workspacePath, "workspace.txt"), "before-workspace");
        await File.WriteAllTextAsync(Path.Combine(filesPath, "package-file.txt"), "before-file");
        await File.WriteAllTextAsync(Path.Combine(dataPath, "state.json"), "after-state");
        await File.WriteAllTextAsync(Path.Combine(dataPath, "created.json"), "created");
        await File.WriteAllTextAsync(Path.Combine(workspacePath, "workspace.txt"), "after-workspace");
        await File.WriteAllTextAsync(Path.Combine(filesPath, "package-file.txt"), "after-file");

        var recovery = CreateCoordinator(fixture.Paths, fixture.Store);
        await recovery.InitializeAsync();

        Assert.Equal("after-state", await File.ReadAllTextAsync(Path.Combine(dataPath, "state.json")));
        Assert.True(File.Exists(Path.Combine(dataPath, "created.json")));
        Assert.Equal(
            "after-workspace",
            await File.ReadAllTextAsync(Path.Combine(workspacePath, "workspace.txt")));
        Assert.Equal("after-file", await File.ReadAllTextAsync(Path.Combine(filesPath, "package-file.txt")));
        Assert.Empty(await recovery.CompleteRecoveredCutoversAsync(CancellationToken.None));
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.TransactionRootPath));
    }

    [UnixTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void StorageSnapshot_AcceptsRegularFileAndRejectsFifoWithoutOpeningIt(bool fifo)
    {
        var root = CreateTempDirectory();
        var path = Path.Combine(root, "package.entry");
        try
        {
            if (fifo)
            {
                Assert.Equal(0, MkFifo(path, 0x180));
                var exception = Assert.Throws<InvalidDataException>(
                    () => PackageStoreFileSystem.EnsureRegularFile(path));
                Assert.Contains("not a regular file", exception.Message, StringComparison.Ordinal);
            }
            else
            {
                File.WriteAllText(path, "regular file");
                PackageStoreFileSystem.EnsureRegularFile(path);
            }
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(root);
        }
    }

    [Fact]
    public async Task GarbageCollectionAuthority_IncludesBothCatalogsFromPendingJournal()
    {
        var previousBinding = CreateRuntimeBinding();
        var desiredBinding = CreateRuntimeBinding(
            runtimeVersion: "11.0.2",
            artifactOrdinal: 2,
            manifestHash: 'c',
            artifactHash: 'd',
            runtimePolicyRevision: 2);
        var fixture = await CreateInstalledFixtureAsync(
            previousBinding,
            new OneShotFaultInjector(PackageStoreFaultPoint.JournalPrepared, simulatedCrash: true));
        var installed = Assert.Single(await fixture.Store.ListAsync());
        var preparation = await fixture.Coordinator.PrepareStageAsync([
            new PackageExecutionRuntimeRebindMutation(
                installed.PackageId,
                installed,
                [desiredBinding]),
        ]);
        Assert.True(preparation.Success, preparation.Failure?.Message);

        await Assert.ThrowsAsync<PackageStoreSimulatedCrashException>(
            () => fixture.Coordinator.CommitStageAsync(preparation.Stage!.StageId));
        var authority = await fixture.Coordinator.CaptureExecutionRuntimeGarbageCollectionAuthorityAsync(
            CancellationToken.None);

        Assert.Contains(previousBinding, authority.PackageBindings);
        Assert.Contains(desiredBinding, authority.PackageBindings);
    }

    [Fact]
    public async Task GarbageCollectionAuthority_HoldsOperationGateAcrossSnapshotAndSweep()
    {
        var fixture = await CreateFixtureAsync();
        await using var operationGate = new RuntimeOperationGate();
        var authority = new PackageExecutionRuntimeGarbageCollectionAuthority(
            operationGate,
            fixture.Coordinator);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collection = authority.ExecuteAsync(
            async (snapshot, cancellationToken) =>
            {
                Assert.Empty(snapshot.PackageBindings);
                entered.SetResult();
                await release.Task.WaitAsync(cancellationToken);
                return 1;
            },
            CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var concurrentOperation = operationGate.EnterAsync().AsTask();
        Assert.False(concurrentOperation.IsCompleted);
        release.SetResult();

        Assert.Equal(1, await collection.WaitAsync(TimeSpan.FromSeconds(10)));
        await using var concurrentLease = await concurrentOperation.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task GarbageCollectionAuthority_MissingJournalFailsClosedWithoutDeletingEvidence()
    {
        var fixture = await CreateFixtureAsync();
        var transactionPath = Path.Combine(
            fixture.Paths.TransactionRootPath,
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(transactionPath);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => fixture.Coordinator.CaptureExecutionRuntimeGarbageCollectionAuthorityAsync(
                CancellationToken.None));

        Assert.True(Directory.Exists(transactionPath));
    }

    [Theory]
    [InlineData((int)PackageStoreFaultPoint.JournalPrepared, false)]
    [InlineData((int)PackageStoreFaultPoint.PayloadsCommitting, false)]
    [InlineData((int)PackageStoreFaultPoint.PayloadsCommitted, false)]
    [InlineData((int)PackageStoreFaultPoint.CatalogReplacing, false)]
    [InlineData((int)PackageStoreFaultPoint.CatalogReplaced, true)]
    [InlineData((int)PackageStoreFaultPoint.CatalogCommitRecording, true)]
    [InlineData((int)PackageStoreFaultPoint.CatalogCommitted, true)]
    [InlineData((int)PackageStoreFaultPoint.Cleanup, true)]
    public async Task RuntimeRebind_FaultRecoveryUsesCatalogReplacementAsCommitPoint(
        int faultPointValue,
        bool expectedRebound)
    {
        var faultPoint = (PackageStoreFaultPoint)faultPointValue;
        var initialBinding = CreateRuntimeBinding();
        var desiredBinding = CreateRuntimeBinding(
            runtimeVersion: "11.0.2",
            artifactOrdinal: 2,
            manifestHash: 'c',
            artifactHash: 'd',
            runtimePolicyRevision: 2);
        var fixture = await CreateInstalledFixtureAsync(
            initialBinding,
            new OneShotFaultInjector(faultPoint, simulatedCrash: true));
        var before = Assert.Single(await fixture.Store.ListAsync());
        var filesBefore = SnapshotPackageFiles(before.InstallPath);
        var preparation = await fixture.Coordinator.PrepareStageAsync([
            new PackageExecutionRuntimeRebindMutation(
                before.PackageId,
                before,
                [desiredBinding]),
        ]);
        Assert.True(preparation.Success, preparation.Failure?.Message);
        Assert.Empty(preparation.Stage!.PreparationSourcePaths);

        if (faultPoint == PackageStoreFaultPoint.Cleanup)
        {
            var result = await fixture.Coordinator.CommitStageAsync(preparation.Stage.StageId);
            Assert.True(result.Success, string.Join(Environment.NewLine, result.Errors));
        }
        else
        {
            await Assert.ThrowsAsync<PackageStoreSimulatedCrashException>(
                () => fixture.Coordinator.CommitStageAsync(preparation.Stage.StageId));
        }

        var recovery = CreateCoordinator(fixture.Paths, fixture.Store);
        await recovery.InitializeAsync();

        var recovered = Assert.Single(await fixture.Store.ListAsync());
        AssertPackageFieldsExceptBindingsEqual(before, recovered);
        Assert.Equal(
            expectedRebound ? desiredBinding : initialBinding,
            Assert.Single(recovered.ExecutionRuntimeBindings));
        AssertPackageFilesEqual(filesBefore, SnapshotPackageFiles(recovered.InstallPath));
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.TransactionRootPath));
    }

    [Theory]
    [InlineData((int)PackageStoreFaultPoint.DirectoryMoveBefore, 1)]
    [InlineData((int)PackageStoreFaultPoint.DirectoryMoveAfter, 1)]
    [InlineData((int)PackageStoreFaultPoint.DirectoryMoveBefore, 2)]
    [InlineData((int)PackageStoreFaultPoint.DirectoryMoveAfter, 2)]
    public async Task SameVersionReinstall_WhenCommitMoveCrashes_RecoveryPreservesOriginal(
        int faultPointValue,
        int occurrence)
    {
        var fixture = await CreateFixtureAsync();
        var original = CreatePackageArchive(fixture.Root, "test.package", "1.0.0", payloadContent: "original");
        Assert.True((await fixture.Coordinator.ExecuteAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: original),
        ])).Success);
        var crashing = CreateCoordinator(
            fixture.Paths,
            fixture.Store,
            new NthFaultInjector((PackageStoreFaultPoint)faultPointValue, occurrence));
        await crashing.InitializeAsync();
        var replacement = CreatePackageArchive(fixture.Root, "test.package", "1.0.0", payloadContent: "replacement");
        var preparation = await crashing.PrepareStageAsync([
            new PackageStoreMutation(
                PackageStoreMutationKind.Upgrade,
                PackageId: "test.package",
                ArchiveFilePath: replacement,
                Reinstall: true),
        ]);

        await Assert.ThrowsAsync<PackageStoreSimulatedCrashException>(
            () => crashing.CommitStageAsync(preparation.Stage!.StageId));

        var recovery = CreateCoordinator(fixture.Paths, fixture.Store);
        await recovery.InitializeAsync();
        await recovery.InitializeAsync();

        Assert.Equal("original", ReadPackagePayload(fixture.Paths, "test.package", "1.0.0"));
        Assert.Single(await fixture.Store.ListAsync());
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.TransactionRootPath));
    }

    [Theory]
    [InlineData((int)PackageStoreFaultPoint.DirectoryMoveBefore, 1)]
    [InlineData((int)PackageStoreFaultPoint.DirectoryMoveAfter, 1)]
    [InlineData((int)PackageStoreFaultPoint.DirectoryMoveBefore, 2)]
    [InlineData((int)PackageStoreFaultPoint.DirectoryMoveAfter, 2)]
    public async Task SameVersionReinstall_WhenRecoveryMoveCrashes_RepeatedRecoveryPreservesOriginal(
        int faultPointValue,
        int occurrence)
    {
        var fixture = await CreateFixtureAsync();
        var original = CreatePackageArchive(fixture.Root, "test.package", "1.0.0", payloadContent: "original");
        Assert.True((await fixture.Coordinator.ExecuteAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: original),
        ])).Success);
        var replacement = CreatePackageArchive(fixture.Root, "test.package", "1.0.0", payloadContent: "replacement");
        var crashingCommit = CreateCoordinator(
            fixture.Paths,
            fixture.Store,
            new NthFaultInjector(PackageStoreFaultPoint.DirectoryMoveAfter, 2));
        await crashingCommit.InitializeAsync();
        var preparation = await crashingCommit.PrepareStageAsync([
            new PackageStoreMutation(
                PackageStoreMutationKind.Upgrade,
                PackageId: "test.package",
                ArchiveFilePath: replacement,
                Reinstall: true),
        ]);
        await Assert.ThrowsAsync<PackageStoreSimulatedCrashException>(
            () => crashingCommit.CommitStageAsync(preparation.Stage!.StageId));
        var crashingRecovery = CreateCoordinator(
            fixture.Paths,
            fixture.Store,
            new NthFaultInjector((PackageStoreFaultPoint)faultPointValue, occurrence));

        await Assert.ThrowsAsync<PackageStoreSimulatedCrashException>(() => crashingRecovery.InitializeAsync());

        var recovery = CreateCoordinator(fixture.Paths, fixture.Store);
        await recovery.InitializeAsync();
        await recovery.InitializeAsync();
        Assert.Equal("original", ReadPackagePayload(fixture.Paths, "test.package", "1.0.0"));
        Assert.Single(await fixture.Store.ListAsync());
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.TransactionRootPath));
    }

    [Theory]
    [InlineData((int)PackageStoreFaultPoint.DirectoryMoveBefore, 1)]
    [InlineData((int)PackageStoreFaultPoint.DirectoryMoveAfter, 1)]
    [InlineData((int)PackageStoreFaultPoint.DirectoryMoveBefore, 2)]
    [InlineData((int)PackageStoreFaultPoint.DirectoryMoveAfter, 2)]
    public async Task MultiPackageCommit_WhenMoveCrashes_RepeatedRecoveryRollsBackWholeTransaction(
        int faultPointValue,
        int occurrence)
    {
        var fixture = await CreateFixtureAsync(
            new NthFaultInjector((PackageStoreFaultPoint)faultPointValue, occurrence));
        var first = CreatePackageArchive(fixture.Root, "test.first", "1.0.0");
        var second = CreatePackageArchive(fixture.Root, "test.second", "1.0.0");
        var preparation = await fixture.Coordinator.PrepareStageAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: first),
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: second),
        ]);

        await Assert.ThrowsAsync<PackageStoreSimulatedCrashException>(
            () => fixture.Coordinator.CommitStageAsync(preparation.Stage!.StageId));

        var recovery = CreateCoordinator(fixture.Paths, fixture.Store);
        await recovery.InitializeAsync();
        await recovery.InitializeAsync();
        Assert.Empty(await fixture.Store.ListAsync());
        Assert.False(Directory.Exists(fixture.Paths.GetInstalledPackagePath("test.first", "1.0.0")));
        Assert.False(Directory.Exists(fixture.Paths.GetInstalledPackagePath("test.second", "1.0.0")));
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.TransactionRootPath));
    }

    [Theory]
    [InlineData((int)PackageStoreFaultPoint.DirectoryMoveBefore, 1)]
    [InlineData((int)PackageStoreFaultPoint.DirectoryMoveAfter, 1)]
    [InlineData((int)PackageStoreFaultPoint.DirectoryMoveBefore, 2)]
    [InlineData((int)PackageStoreFaultPoint.DirectoryMoveAfter, 2)]
    public async Task MultiPackageRecovery_WhenMoveCrashes_RepeatedRecoveryRollsBackWholeTransaction(
        int faultPointValue,
        int occurrence)
    {
        var fixture = await CreateFixtureAsync(
            new NthFaultInjector(PackageStoreFaultPoint.DirectoryMoveAfter, 2));
        var first = CreatePackageArchive(fixture.Root, "test.first", "1.0.0");
        var second = CreatePackageArchive(fixture.Root, "test.second", "1.0.0");
        var preparation = await fixture.Coordinator.PrepareStageAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: first),
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: second),
        ]);
        await Assert.ThrowsAsync<PackageStoreSimulatedCrashException>(
            () => fixture.Coordinator.CommitStageAsync(preparation.Stage!.StageId));
        var crashingRecovery = CreateCoordinator(
            fixture.Paths,
            fixture.Store,
            new NthFaultInjector((PackageStoreFaultPoint)faultPointValue, occurrence));

        await Assert.ThrowsAsync<PackageStoreSimulatedCrashException>(() => crashingRecovery.InitializeAsync());

        var recovery = CreateCoordinator(fixture.Paths, fixture.Store);
        await recovery.InitializeAsync();
        await recovery.InitializeAsync();
        Assert.Empty(await fixture.Store.ListAsync());
        Assert.False(Directory.Exists(fixture.Paths.GetInstalledPackagePath("test.first", "1.0.0")));
        Assert.False(Directory.Exists(fixture.Paths.GetInstalledPackagePath("test.second", "1.0.0")));
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.TransactionRootPath));
    }

    [Theory]
    [InlineData("before")]
    [InlineData("queued")]
    [InlineData("prepared")]
    public async Task Commit_WhenCancelledBeforeJournal_LeavesCatalogAndPayloadUntouched(string phase)
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = await CreateFixtureAsync(new CallbackFaultInjector(point =>
        {
            if (phase == "prepared" && point == PackageStoreFaultPoint.JournalPrepared) cancellation.Cancel();
        }));
        var archive = CreatePackageArchive(fixture.Root, "test.package", "1.0.0", browser: true);
        var preparation = await fixture.Coordinator.PrepareStageAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archive),
        ]);
        var generation = fixture.Coordinator.CatalogGeneration;
        using (var read = phase == "queued" ? await fixture.Store.OpenReadAsync(default) : null)
        {
            if (phase == "before") cancellation.Cancel();
            var commit = fixture.Coordinator.CommitStageAsync(preparation.Stage!.StageId, cancellation.Token);
            if (phase == "queued")
            {
                Assert.False(commit.IsCompleted);
                cancellation.Cancel();
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => commit.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        Assert.False(fixture.Coordinator.HasPreparedStages);
        Assert.Equal(generation, fixture.Coordinator.CatalogGeneration);
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.TransactionRootPath));
        Assert.Empty(await fixture.Store.ListAsync());
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.StagingRootPath));
        Assert.False(Directory.Exists(fixture.Paths.LocalBrowserProjectionRootPath));
        Assert.False(Directory.Exists(fixture.Paths.GetInstalledPackagePath("test.package", "1.0.0")));
    }

    [Fact]
    public async Task Commit_WhenCatalogGenerationChanged_RejectsStaleStage()
    {
        var fixture = await CreateFixtureAsync();
        var firstArchive = CreatePackageArchive(fixture.Root, "test.first", "1.0.0");
        var secondArchive = CreatePackageArchive(fixture.Root, "test.second", "1.0.0");
        var stale = await fixture.Coordinator.PrepareStageAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: firstArchive),
        ]);
        var committed = await fixture.Coordinator.ExecuteAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: secondArchive),
        ]);

        var staleResult = await fixture.Coordinator.CommitStageAsync(stale.Stage!.StageId);

        Assert.True(committed.Success);
        Assert.False(staleResult.Success);
        Assert.Contains("stale", staleResult.Errors[0], StringComparison.OrdinalIgnoreCase);
        Assert.Equal("test.second", Assert.Single(await fixture.Store.ListAsync()).PackageId);
    }

    [Fact]
    public async Task CleanupFailure_LeavesTombstoneForRetryWithoutResurrectingPackage()
    {
        var fixture = await CreateFixtureAsync();
        var archive = CreatePackageArchive(fixture.Root, "test.package", "1.0.0");
        Assert.True((await fixture.Coordinator.ExecuteAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archive),
        ])).Success);
        var failingCoordinator = CreateCoordinator(
            fixture.Paths,
            fixture.Store,
            new OneShotFaultInjector(PackageStoreFaultPoint.Cleanup, simulatedCrash: false));
        await failingCoordinator.InitializeAsync();

        var result = await failingCoordinator.ExecuteAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Uninstall, "test.package"),
        ]);

        Assert.True(result.Success);
        Assert.Empty(await fixture.Store.ListAsync());
        Assert.NotEmpty(Directory.EnumerateDirectories(fixture.Paths.TombstoneRootPath));

        await CreateCoordinator(fixture.Paths, fixture.Store).InitializeAsync();
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.TombstoneRootPath));
        Assert.Empty(await fixture.Store.ListAsync());
    }

    [Theory]
    [InlineData((int)PackageStoreFaultPoint.CatalogReplaced)]
    [InlineData((int)PackageStoreFaultPoint.CatalogCommitRecording)]
    [InlineData((int)PackageStoreFaultPoint.CatalogCommitted)]
    public async Task CatalogWriteReportedFailure_WhenDesiredCatalogIsAuthoritative_RollsForward(
        int faultPointValue)
    {
        var fixture = await CreateFixtureAsync(
            new OneShotFaultInjector((PackageStoreFaultPoint)faultPointValue, simulatedCrash: false));
        var archive = CreatePackageArchive(fixture.Root, "test.package", "1.0.0");

        var result = await fixture.Coordinator.ExecuteAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archive),
        ]);

        Assert.True(result.Success, string.Join(Environment.NewLine, result.Errors));
        Assert.Contains(result.Warnings, warning =>
            warning.Contains("desired catalog became authoritative", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("test.package", Assert.Single(await fixture.Store.ListAsync()).PackageId);
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.TransactionRootPath));
    }

    [Fact]
    public async Task CatalogWriteFailure_WhenAuthoritativeCatalogCannotBeRead_IsIndeterminate()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var faultInjector = new CallbackFaultInjector(point =>
        {
            if (point != PackageStoreFaultPoint.CatalogReplacing)
            {
                return;
            }

            Directory.CreateDirectory(paths.CatalogRootPath);
            File.WriteAllText(paths.StateFilePath, "{invalid");
            throw new IOException("Injected ambiguous catalog write failure.");
        });
        var coordinator = CreateCoordinator(paths, store, faultInjector);
        await coordinator.InitializeAsync();
        var generation = coordinator.CatalogGeneration;
        var archive = CreatePackageArchive(root, "test.package", "1.0.0");
        var preparation = await coordinator.PrepareStageAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archive),
        ]);

        var commit = await coordinator.CommitStageWithOutcomeAsync(preparation.Stage!.StageId);

        Assert.True(
            commit.Disposition == PackageStoreCommitDisposition.Indeterminate,
            $"Expected an indeterminate outcome, got {commit.Disposition}: {commit.OperationResult.Message}");
        Assert.False(commit.OperationResult.Success);
        Assert.Contains("could not be verified", commit.OperationResult.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("startup recovery", commit.OperationResult.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(generation, coordinator.CatalogGeneration);
        Assert.NotEmpty(Directory.EnumerateDirectories(paths.TransactionRootPath));
    }

    [Fact]
    public async Task CatalogDurabilityUnconfirmed_RemainsIndeterminateUntilStartupRecovery()
    {
        var fixture = await CreateFixtureAsync(new CallbackFaultInjector(point =>
        {
            if (point == PackageStoreFaultPoint.CatalogReplaced)
            {
                throw new DurableWriteIndeterminateException(
                    "installed-packages.json",
                    new IOException("Injected directory synchronization failure."));
            }
        }));
        var archive = CreatePackageArchive(fixture.Root, "test.package", "1.0.0");

        var result = await fixture.Coordinator.ExecuteAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archive),
        ]);

        Assert.False(result.Success);
        Assert.Contains(result.Errors, error =>
            error.Contains("durability could not be confirmed", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("test.package", Assert.Single(await fixture.Store.ListAsync()).PackageId);
        Assert.NotEmpty(Directory.EnumerateDirectories(fixture.Paths.TransactionRootPath));

        await CreateCoordinator(fixture.Paths, fixture.Store).InitializeAsync();

        Assert.Equal("test.package", Assert.Single(await fixture.Store.ListAsync()).PackageId);
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.TransactionRootPath));
    }

    [Fact]
    public async Task Recovery_WhenJournalUsesSchema3_RejectsBeforeMutationAndPreservesEvidence()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var transactionId = Guid.NewGuid().ToString("N");
        var transactionDirectory = Path.Combine(paths.TransactionRootPath, transactionId);
        Directory.CreateDirectory(transactionDirectory);
        var journalPath = Path.Combine(transactionDirectory, "journal.json");
        var journalJson = $$"""
            {
              "SchemaVersion": 3,
              "TransactionId": "{{transactionId}}",
              "CutoverPhase": 0,
              "RequiresRuntimePublication": false,
              "Phase": 0,
              "PreviousPackages": [],
              "DesiredPackages": [],
              "Actions": [],
              "StorageSnapshots": []
            }
            """;
        await File.WriteAllTextAsync(journalPath, journalJson);
        var transactionEvidencePath = Path.Combine(transactionDirectory, "evidence.txt");
        await File.WriteAllTextAsync(transactionEvidencePath, "preserve-transaction");
        var stagingEvidencePath = Path.Combine(paths.StagingRootPath, "evidence", "staged.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(stagingEvidencePath)!);
        await File.WriteAllTextAsync(stagingEvidencePath, "preserve-staging");
        Assert.False(Directory.Exists(paths.InstalledRootPath));
        Assert.False(Directory.Exists(paths.TombstoneRootPath));

        var failure = await Assert.ThrowsAsync<InvalidDataException>(
            () => CreateCoordinator(paths, new InstalledPackageStore(paths)).InitializeAsync());

        Assert.Contains("unsupported pre-release schema version 3", failure.Message, StringComparison.Ordinal);
        Assert.Contains("No migration or reinterpretation is supported", failure.Message, StringComparison.Ordinal);
        Assert.Contains("sunder runtime reset --yes", failure.Message, StringComparison.Ordinal);
        Assert.Contains("data-safe reset preserves package data", failure.Message, StringComparison.Ordinal);
        Assert.Equal(journalJson, await File.ReadAllTextAsync(journalPath));
        Assert.Equal("preserve-transaction", await File.ReadAllTextAsync(transactionEvidencePath));
        Assert.Equal("preserve-staging", await File.ReadAllTextAsync(stagingEvidencePath));
        Assert.False(Directory.Exists(paths.InstalledRootPath));
        Assert.False(Directory.Exists(paths.TombstoneRootPath));
    }

    [Fact]
    public async Task Recovery_WhenJournalContainsUnsafePath_RejectsWithoutDeletingOutsideDirectory()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var transactionId = Guid.NewGuid().ToString("N");
        var transactionDirectory = Path.Combine(paths.TransactionRootPath, transactionId);
        var outsidePath = Path.Combine(root, "outside");
        Directory.CreateDirectory(transactionDirectory);
        Directory.CreateDirectory(outsidePath);
        var journal = new PackageStoreTransactionJournal(
            PackageStoreTransactionManager.JournalSchemaVersion,
            transactionId,
            PackageStoreCutoverPhase.DurableCommitStarted,
            RequiresRuntimePublication: false,
            PackageStoreTransactionPhase.PayloadsCommitting,
            [],
            [],
            [new PackageStoreJournalAction(
                PackageStoreJournalActionKind.Remove,
                null,
                outsidePath,
                null,
                Path.Combine(paths.TombstoneRootPath, "unsafe"))]);
        await DurableJsonDocument.WriteAsync(
            Path.Combine(transactionDirectory, "journal.json"),
            journal,
            InstalledPackageStore.JsonOptions);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => CreateCoordinator(paths, store).InitializeAsync());

        Assert.True(Directory.Exists(outsidePath));
    }

    [Fact]
    public async Task Recovery_DoesNotInspectOrRemovePrivatePackageData()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var packageData = Path.Combine(paths.PackageDataRootPath, "test.package");
        var workspaceBackup = Path.Combine(packageData, ".workspace.sunder-activation-" + Guid.NewGuid().ToString("N"));
        var filesBackup = Path.Combine(packageData, ".files.sunder-activation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspaceBackup);
        Directory.CreateDirectory(filesBackup);
        await File.WriteAllTextAsync(Path.Combine(workspaceBackup, "workspace.txt"), "preserve-workspace");
        await File.WriteAllTextAsync(Path.Combine(filesBackup, "files.txt"), "preserve-files");

        await CreateCoordinator(paths, new InstalledPackageStore(paths)).InitializeAsync();

        Assert.Equal("preserve-workspace", await File.ReadAllTextAsync(Path.Combine(workspaceBackup, "workspace.txt")));
        Assert.Equal("preserve-files", await File.ReadAllTextAsync(Path.Combine(filesBackup, "files.txt")));
    }

    [Fact]
    public async Task Recovery_WhenJournalMetadataIsMalformed_RejectsBeforeFilesystemMutation()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var transactionId = Guid.NewGuid().ToString("N");
        var transactionDirectory = Path.Combine(paths.TransactionRootPath, transactionId);
        Directory.CreateDirectory(transactionDirectory);
        await File.WriteAllTextAsync(Path.Combine(transactionDirectory, "journal.json"), $$"""
            {
              "SchemaVersion": {{PackageStoreTransactionManager.JournalSchemaVersion}},
              "TransactionId": "{{transactionId}}",
              "CutoverPhase": 0,
              "RequiresRuntimePublication": false,
              "Phase": 999,
              "PreviousPackages": [],
              "DesiredPackages": [],
              "Actions": [],
              "RuntimePolicyUpdates": []
            }
            """);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => CreateCoordinator(paths, new InstalledPackageStore(paths)).InitializeAsync());

        Assert.True(File.Exists(Path.Combine(transactionDirectory, "journal.json")));
    }

    [Fact]
    public async Task Recovery_IgnoresInterruptedJournalTempAndRemovesUnpreparedTransaction()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var transactionDirectory = Path.Combine(paths.TransactionRootPath, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(transactionDirectory);
        await File.WriteAllTextAsync(Path.Combine(transactionDirectory, "journal.json.tmp-interrupted"), "{truncated");

        await CreateCoordinator(paths, new InstalledPackageStore(paths)).InitializeAsync();

        Assert.False(Directory.Exists(transactionDirectory));
    }

    [Fact]
    public async Task ConcurrentRecovery_OfInterruptedPayloadMoveIsSerializedAndIdempotent()
    {
        var fixture = await CreateFixtureAsync(
            new OneShotFaultInjector(PackageStoreFaultPoint.PayloadMoved, simulatedCrash: true));
        var archive = CreatePackageArchive(fixture.Root, "test.package", "1.0.0");
        var preparation = await fixture.Coordinator.PrepareStageAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archive),
        ]);
        await Assert.ThrowsAsync<PackageStoreSimulatedCrashException>(
            () => fixture.Coordinator.CommitStageAsync(preparation.Stage!.StageId));
        var first = CreateCoordinator(fixture.Paths, fixture.Store);
        var second = CreateCoordinator(fixture.Paths, fixture.Store);

        await Task.WhenAll(first.InitializeAsync(), second.InitializeAsync());

        Assert.Empty(await fixture.Store.ListAsync());
        Assert.Empty(Directory.EnumerateDirectories(fixture.Paths.TransactionRootPath));
        Assert.False(Directory.Exists(fixture.Paths.GetInstalledPackagePath("test.package", "1.0.0")));
    }

    [SymbolicLinkTheory(directory: true, file: true)]
    [InlineData(false)]
    [InlineData(true)]
    public void PathGuard_AllowsMissingEntriesButRejectsDanglingLinks(bool directory)
    {
        var root = Directory.CreateTempSubdirectory("sunder-store-links-");
        try
        {
            var link = Path.Combine(root.FullName, "entry");
            var path = directory ? Path.Combine(link, "child") : link;
            var missing = Path.Combine(root.FullName, "missing");
            PackageStorePathGuard.EnsureSafe(path, root.FullName);
            if (directory) Directory.CreateSymbolicLink(link, missing);
            else File.CreateSymbolicLink(link, missing);

            Assert.Throws<InvalidDataException>(() => PackageStorePathGuard.EnsureSafe(path, root.FullName));
        }
        finally { root.Delete(recursive: true); }
    }

    [SymbolicLinkFact(directory: true)]
    public async Task Commit_WhenTransactionDirectoryIsSymbolicLink_RejectsWithoutWritingOutsideRoot()
    {
        var fixture = await CreateFixtureAsync();
        var archive = CreatePackageArchive(fixture.Root, "test.package", "1.0.0");
        var preparation = await fixture.Coordinator.PrepareStageAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archive),
        ]);
        var outsidePath = Path.Combine(fixture.Root, "outside-transaction");
        Directory.CreateDirectory(outsidePath);
        var transactionPath = Path.Combine(fixture.Paths.TransactionRootPath, preparation.Stage!.StageId);
        Directory.Delete(transactionPath, recursive: true);
        Directory.CreateSymbolicLink(transactionPath, outsidePath);

        var result = await fixture.Coordinator.CommitStageAsync(preparation.Stage.StageId);

        Assert.False(result.Success);
        Assert.Empty(Directory.EnumerateFileSystemEntries(outsidePath));
        Assert.Empty(await fixture.Store.ListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InstalledReadsDuringRemoval_SeeOnlyCommittedOrRestoredPayloads(bool rollBack)
    {
        var moved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var fixture = await CreateInstalledFixtureAsync(CreateRuntimeBinding(), new CallbackFaultInjector(point =>
        {
            if (point != PackageStoreFaultPoint.CatalogReplacing) return;
            moved.SetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            if (rollBack) throw new IOException("Roll back after the directory move.");
        }));
        var store = fixture.Store;
        var before = Assert.Single(await store.ListAsync());
        var plan = PackageStorePolicy.CreateUninstallPlan(before.PackageId, [before]);
        Assert.NotNull(await store.ReadForPresentationAsync(before.PackageId, default));
        Assert.Single(await store.ListDescriptorsAsync(default));
        var prepared = await fixture.Coordinator.PrepareStageAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Uninstall, before.PackageId, ConfirmationToken: plan.ConfirmationToken),
        ]);
        Task<PackageOperationResult>? commit = null;
        try
        {
            Task<IReadOnlyList<InstalledPackageRecord>> later;
            using (await store.OpenReadAsync(default))
            {
                commit = fixture.Coordinator.CommitStageAsync(prepared.Stage!.StageId);
                // Later readers queue behind the writer even with free permits.
                later = store.ListAsync();
                Assert.False(later.IsCompleted);
                Assert.False(moved.Task.IsCompleted);
                Assert.True(Directory.Exists(before.InstallPath));
            }
            await moved.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(Directory.Exists(before.InstallPath));
            Assert.False(later.IsCompleted);
            var packages = store.ListDescriptorsAsync(default);
            var presentation = store.ReadForPresentationAsync(before.PackageId, default);
            using var cancel = new CancellationTokenSource();
            var cancelled = store.ListAsync(cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            Assert.False(packages.IsCompleted);
            Assert.False(presentation.IsCompleted);
            resume.Set();
            var result = await commit.WaitAsync(TimeSpan.FromSeconds(10));
            var next = await later.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(!rollBack, result.Success);
            Assert.Equal(rollBack ? before.ContentIdentity : null, next.SingleOrDefault()?.ContentIdentity);
            Assert.Equal(rollBack, Directory.Exists(before.InstallPath));
            Assert.Equal(rollBack ? before.ContentIdentity : null, (await presentation)?.ContentIdentity);
            Assert.Equal(rollBack ? before.PackageId : null, (await packages).SingleOrDefault()?.PackageId);
        }
        finally
        {
            resume.Set();
            if (commit is not null) await commit.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task ConcurrentFacadeMutations_AreSerializedByOneOperationGate()
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var installer = new SunderPackageArchiveInstaller(paths);
        var gate = new RuntimeOperationGate();
        var coordinator = new PackageStoreCoordinator(paths, store, installer);
        var service = new RuntimePackageSessionTestHost(
            NullLogger<RuntimePackageSessionTestHost>.Instance,
            store,
            installer,
            gate,
            coordinator);
        await service.InitializeAsync();
        var first = CreatePackageArchive(root, "test.first", "1.0.0");
        var second = CreatePackageArchive(root, "test.second", "1.0.0");

        var results = await Task.WhenAll(
            service.InstallPackageFromRuntimePathAsync(first),
            service.InstallPackageFromRuntimePathAsync(second));

        Assert.All(results, result => Assert.True(result.Success, string.Join(Environment.NewLine, result.Errors)));
        Assert.Equal(2, (await store.ListAsync()).Count);
        await service.ShutdownAsync();
    }

    [Fact]
    public async Task OperationGate_ShutdownCancellationReachesActiveOperation()
    {
        var gate = new RuntimeOperationGate();
        await using var operation = await gate.EnterAsync();
        var cancellationObserved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = operation.CancellationToken.Register(() => cancellationObserved.TrySetResult(true));
        var cleaned = false;
        var shutdown = gate.ShutdownAsync(() =>
        {
            cleaned = true;
            return Task.CompletedTask;
        });

        await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<RuntimeOperationRejectedException>(async () => await gate.EnterAsync());
        Assert.True(operation.CancellationToken.IsCancellationRequested);
        Assert.False(shutdown.IsCompleted);

        await operation.DisposeAsync();
        await shutdown;
        Assert.True(cleaned);
    }

    [Fact]
    public async Task OperationGate_ShutdownDrainsAfterCanceledOperationReleasesLease()
    {
        var gate = new RuntimeOperationGate();
        var operationEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOperation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeOperation = Task.Run(async () =>
        {
            await using var operation = await gate.EnterAsync();
            operationEntered.SetResult(true);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, operation.CancellationToken);
            }
            catch (OperationCanceledException) when (operation.CancellationToken.IsCancellationRequested)
            {
                cancellationObserved.SetResult(true);
                await releaseOperation.Task;
            }
        });
        await operationEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var cleanupStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var shutdown = gate.ShutdownAsync(() =>
        {
            cleanupStarted.SetResult(true);
            return Task.CompletedTask;
        });

        await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(cleanupStarted.Task.IsCompleted);
        Assert.False(shutdown.IsCompleted);
        releaseOperation.SetResult(true);
        await activeOperation.WaitAsync(TimeSpan.FromSeconds(2));
        await shutdown.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(cleanupStarted.Task.IsCompletedSuccessfully);
        await Assert.ThrowsAsync<RuntimeOperationRejectedException>(async () => await gate.EnterAsync());
    }

    [Fact]
    public async Task OperationGate_ShutdownIsBoundedWhenActiveOperationIgnoresCancellation()
    {
        var gate = new RuntimeOperationGate(
            lifecyclePolicy: new RuntimeLifecyclePolicyOptions
            {
                ShutdownTimeout = TimeSpan.FromMilliseconds(50),
            });
        var operation = await gate.EnterAsync();
        var cleanupCalled = false;

        var shutdown = gate.ShutdownAsync(() =>
        {
            cleanupCalled = true;
            return Task.CompletedTask;
        });

        await Assert.ThrowsAsync<TimeoutException>(() => shutdown).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(operation.CancellationToken.IsCancellationRequested);
        Assert.False(cleanupCalled);

        await operation.DisposeAsync();
        await gate.DisposeAsync();
    }

    [Fact]
    public async Task OperationGate_ShutdownIsBoundedWhenCleanupIgnoresCancellation()
    {
        var gate = new RuntimeOperationGate(
            lifecyclePolicy: new RuntimeLifecyclePolicyOptions
            {
                ShutdownTimeout = TimeSpan.FromMilliseconds(50),
            });
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var shutdown = gate.ShutdownAsync(async _ =>
        {
            cleanupStarted.TrySetResult();
            await releaseCleanup.Task;
        });

        await cleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<TimeoutException>(() => shutdown).WaitAsync(TimeSpan.FromSeconds(2));

        releaseCleanup.TrySetResult();
        await gate.DisposeAsync();
    }

    [Fact]
    public async Task OperationGate_CanceledShutdownDeadlineDoesNotRestartBudgetDuringDispose()
    {
        var gate = new RuntimeOperationGate(
            lifecyclePolicy: new RuntimeLifecyclePolicyOptions
            {
                ShutdownTimeout = TimeSpan.FromSeconds(5),
            });
        var operation = await gate.EnterAsync();
        using var deadline = new CancellationTokenSource();
        deadline.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => gate.ShutdownAsync(static _ => Task.CompletedTask, deadline.Token));
        await gate.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromMilliseconds(200));

        await operation.DisposeAsync();
    }

    [Fact]
    public async Task OperationGate_ShutdownPhaseIsNotOverwrittenByLeaseRelease()
    {
        var events = new RuntimeEventStreamService();
        var gate = new RuntimeOperationGate(events);
        await using var operation = await gate.EnterAsync();

        var shutdown = gate.ShutdownAsync(static () => Task.CompletedTask);
        await operation.DisposeAsync();
        await shutdown;

        var phases = events.GetSnapshot().Events
            .Where(item => item.Kind == RuntimeEventKind.OperationPhaseChanged)
            .Select(item => item.OperationPhase)
            .ToArray();
        Assert.Equal([RuntimeOperationPhase.PackageOperation, RuntimeOperationPhase.ShuttingDown], phases);
    }

    [Fact]
    public void RuntimeRootLease_WhenRootIsAlreadyOwned_ReturnsClearContentionError()
    {
        var paths = new RuntimePackagePaths(Path.Combine(CreateTempDirectory(), "store"));
        using var first = RuntimeRootLease.Acquire(paths);

        var error = Assert.Throws<InvalidOperationException>(() => RuntimeRootLease.Acquire(paths));

        Assert.Contains("Another Sunder Runtime", error.Message, StringComparison.Ordinal);
        Assert.Contains(paths.RootPath, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RuntimeRootLease_AvailabilityTracksOwnershipRelease()
    {
        var paths = new RuntimePackagePaths(Path.Combine(CreateTempDirectory(), "store"));
        var lease = RuntimeRootLease.Acquire(paths);

        Assert.False(RuntimeLocalState.IsLeaseAvailable(paths.RootPath));

        lease.Dispose();

        Assert.True(RuntimeLocalState.IsLeaseAvailable(paths.RootPath));
    }

    private static async Task<Fixture> CreateFixtureAsync(IPackageStoreFaultInjector? faultInjector = null)
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        var store = new InstalledPackageStore(paths);
        var coordinator = CreateCoordinator(paths, store, faultInjector);
        await coordinator.InitializeAsync();
        return new Fixture(root, paths, store, coordinator);
    }

    private static async Task<Fixture> CreateInstalledFixtureAsync(
        InstalledPackageExecutionRuntimeBindingRecord binding,
        IPackageStoreFaultInjector? faultInjector = null)
    {
        var root = CreateTempDirectory();
        var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
        const string packageId = "test.bound";
        const string version = "1.0.0";
        var installPath = paths.GetInstalledPackagePath(packageId, version);
        CanonicalPackageTestBuilder.WriteExplodedPackage(
            installPath,
            packageId,
            version,
            typeof(PackageSessionOverlayTestPackageModule).Assembly.Location);
        var package = CanonicalPackageTestBuilder.CreateInstalledRecord(
            installPath,
            packageId,
            version,
            isEnabled: false,
            executionRuntimeBindings: [binding]) with
        {
            InstalledAtUtc = DateTimeOffset.Parse("2026-07-11T09:00:00Z"),
            Provenance = InstalledPackageProvenanceRecord.LocalArchive(new string('f', 64)),
        };
        var store = new InstalledPackageStore(paths);
        await store.WriteAsync([package]);
        var coordinator = CreateCoordinator(paths, store, faultInjector);
        await coordinator.InitializeAsync();
        return new Fixture(root, paths, store, coordinator);
    }

    private static PackageStoreCoordinator CreateCoordinator(
        RuntimePackagePaths paths,
        InstalledPackageStore store,
        IPackageStoreFaultInjector? faultInjector = null)
    {
        var installer = new SunderPackageArchiveInstaller(paths);
        return new PackageStoreCoordinator(paths, store, installer, faultInjector);
    }

    private static PackageStoreTransactionJournal ReadJournal(RuntimePackagePaths paths, string transactionId)
        => JsonSerializer.Deserialize<PackageStoreTransactionJournal>(
               File.ReadAllText(Path.Combine(paths.TransactionRootPath, transactionId, "journal.json")),
               InstalledPackageStore.JsonOptions)
           ?? throw new InvalidDataException("The package transaction journal is invalid.");

    private static string CreatePackageArchive(
        string root,
        string packageId,
        string version,
        IReadOnlyList<InstalledPackageDependencyRecord>? dependencies = null,
        string payloadContent = "test",
        bool browser = false)
    {
        var sourceRoot = Path.Combine(root, "package-source-" + Guid.NewGuid().ToString("N"));
        CanonicalPackageTestBuilder.WriteExplodedPackage(
            sourceRoot,
            packageId,
            version,
            typeof(PackageSessionOverlayTestPackageModule).Assembly.Location,
            dependencies: dependencies);
        Directory.CreateDirectory(Path.Combine(sourceRoot, "payload", "shared", "assets"));
        File.WriteAllText(Path.Combine(sourceRoot, "payload", "shared", "assets", "test-content.txt"), payloadContent);
        if (browser)
        {
            var path = Path.Combine(sourceRoot, SunderPackageFormat.ManifestPath);
            var manifest = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            CanonicalPackageTestBuilder.AddBrowserPresentation(sourceRoot, manifest);
            File.WriteAllText(path, manifest.ToJsonString());
        }
        CanonicalPackageTestBuilder.WriteContentIndex(sourceRoot);
        var archivePath = Path.Combine(root, $"{packageId}.{version}.{Guid.NewGuid():N}.sunderpkg");
        ZipFile.CreateFromDirectory(sourceRoot, archivePath);
        return archivePath;
    }

    private static string ReadPackagePayload(
        RuntimePackagePaths paths,
        string packageId,
        string version) =>
        File.ReadAllText(Path.Combine(
            paths.GetInstalledPackagePath(packageId, version),
            "payload",
            "shared",
            "assets",
            "test-content.txt"));

    private static InstalledPackageExecutionRuntimeBindingRecord CreateRuntimeBinding(
        string runtimeVersion = "11.0.1",
        int artifactOrdinal = 1,
        char manifestHash = 'a',
        char artifactHash = 'b',
        long runtimePolicyRevision = 1)
    {
        _ = manifestHash;
        _ = runtimePolicyRevision;
        var artifactSha256 = new string(artifactHash, 64);
        var retrievedAtUtc = DateTimeOffset.Parse("2026-07-11T10:00:00Z").AddMinutes(artifactOrdinal);
        var identity = new RuntimeExecutionRuntimeIdentity(
            ConfiguredOfficialSourceId.DotNet,
            SunderPackageFormat.DotNetExecutionRuntimeId,
            runtimeVersion,
            PackageTargetSelection.GetCurrentRuntimeIdentifier(),
            SunderPackageFormat.DotNetWorkerModuleAbi,
            RuntimeExecutionRuntimeChecksumAlgorithm.Sha512,
            new string((char)('a' + Math.Clamp(artifactOrdinal, 0, 25)), 128));
        var distribution = new RuntimeExecutionRuntimeDistribution(
            $"https://builds.dotnet.microsoft.com/dotnet/Runtime/{runtimeVersion}/dotnet-runtime-{runtimeVersion}-{identity.Rid}{(identity.Rid.StartsWith("win-", StringComparison.Ordinal) ? ".zip" : ".tar.gz")}",
            OfficialRuntimeSourcePolicy.DotNetMetadata,
            new string('c', 64),
            null,
            null,
            identity.Rid.StartsWith("win-", StringComparison.Ordinal) ? RuntimeExecutionRuntimeArchiveFormat.Zip : RuntimeExecutionRuntimeArchiveFormat.TarGzip,
            OfficialRuntimeSourcePolicy.Profile(ConfiguredOfficialSourceId.DotNet),
            4096 + artifactOrdinal);
        var installed = new RuntimeExecutionRuntimeInstalledArtifact(
            artifactSha256,
            4096 + artifactOrdinal,
            new string('e', 64),
            new RuntimeExecutionRuntimeProvenance(distribution, distribution.DownloadUrl, retrievedAtUtc));
        return new(
            SunderPackageFormat.RuntimeHostRole,
            identity.Rid,
            new RuntimeExecutionRuntimeRequirement(identity.RuntimeId, ">=11.0.0 <12.0.0", identity.ModuleAbi),
            identity,
            installed,
            retrievedAtUtc.AddMinutes(1));
    }

    private static IReadOnlyDictionary<string, string> SnapshotPackageFiles(string packagePath)
        => Directory.EnumerateFiles(packagePath, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .ToDictionary(
                path => Path.GetRelativePath(packagePath, path).Replace('\\', '/'),
                path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant(),
                StringComparer.Ordinal);

    private static void AssertPackageFilesEqual(
        IReadOnlyDictionary<string, string> expected,
        IReadOnlyDictionary<string, string> actual)
    {
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        foreach (var (path, hash) in expected)
        {
            Assert.Equal(hash, actual[path]);
        }
    }

    private static void AssertPackageFieldsExceptBindingsEqual(
        InstalledPackageRecord expected,
        InstalledPackageRecord actual)
    {
        Assert.Equal(expected.PackageId, actual.PackageId);
        Assert.Equal(expected.Name, actual.Name);
        Assert.Equal(expected.Summary, actual.Summary);
        Assert.Equal(expected.Version, actual.Version);
        Assert.Equal(expected.Icon, actual.Icon);
        Assert.Equal(expected.InstallPath, actual.InstallPath);
        Assert.Equal(expected.ManifestPath, actual.ManifestPath);
        Assert.Equal(expected.ContentIdentity, actual.ContentIdentity);
        Assert.Equal(expected.ContentInventory, actual.ContentInventory);
        Assert.Equal(expected.DependsOn, actual.DependsOn);
        Assert.Equal(expected.IsEnabled, actual.IsEnabled);
        Assert.Equal(expected.InstalledAtUtc, actual.InstalledAtUtc);
        Assert.Equal(expected.Provenance, actual.Provenance);
        Assert.Equal(expected.CapabilityGrants, actual.CapabilityGrants);
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "sunder-runtime-host-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed record Fixture(
        string Root,
        RuntimePackagePaths Paths,
        InstalledPackageStore Store,
        PackageStoreCoordinator Coordinator);

    private sealed class OneShotFaultInjector(PackageStoreFaultPoint point, bool simulatedCrash)
        : IPackageStoreFaultInjector
    {
        private int _hit;

        public void Hit(PackageStoreFaultPoint candidate)
        {
            if (candidate != point || Interlocked.Exchange(ref _hit, 1) != 0)
            {
                return;
            }

            if (simulatedCrash)
            {
                throw new PackageStoreSimulatedCrashException(point);
            }

            throw new IOException($"Injected cleanup failure at {point}.");
        }
    }

    private sealed class NthFaultInjector(PackageStoreFaultPoint point, int occurrence) : IPackageStoreFaultInjector
    {
        private int _hits;

        public void Hit(PackageStoreFaultPoint candidate)
        {
            if (candidate == point && Interlocked.Increment(ref _hits) == occurrence)
            {
                throw new PackageStoreSimulatedCrashException(point);
            }
        }
    }

    private sealed class RecordingFaultInjector : IPackageStoreFaultInjector
    {
        public List<PackageStoreFaultPoint> Points { get; } = [];

        public void Hit(PackageStoreFaultPoint point) => Points.Add(point);
    }

    private sealed class CallbackFaultInjector(Action<PackageStoreFaultPoint> callback)
        : IPackageStoreFaultInjector
    {
        public void Hit(PackageStoreFaultPoint point) => callback(point);
    }

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MkFifo(string path, uint mode);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int CreateHardLinkUnix(string existingPath, string newPath);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkWindows(string newPath, string existingPath, nint securityAttributes);
}
