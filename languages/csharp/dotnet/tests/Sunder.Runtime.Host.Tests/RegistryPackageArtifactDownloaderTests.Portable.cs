using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.LocalState;
using Xunit;

namespace Sunder.Runtime.Host.Tests;

public sealed partial class RegistryPackageArtifactDownloaderTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task PortableAcquisitionRetainsExactReleaseAndReopensWithoutDistributionAuthority(bool ui, bool worker)
    {
        var root = CreateTempDirectory();
        try
        {
            var rid = PackageTargetSelection.GetCurrentRuntimeIdentifier();
            var other = AlternateRid();
            var artifacts = Path.Combine(root, "artifacts");
            var source = CanonicalPackageTestBuilder.WriteExplodedPackage(Path.Combine(artifacts, "source"),
                PackageId, Version, typeof(RegistryPackageArtifactDownloaderTests).Assembly.Location,
                roles: worker ? ["runtime"] : [], runtimeIdentifiers: [rid, other]);
            if (!worker) Directory.Delete(Path.Combine(source, "payload/shared/lib"), recursive: true);
            PortableTestPackage.Complete(source, ui);
            var validation = await SunderPackageArchiveInspector.InspectDevelopmentAsync(source);
            Assert.True(validation.Success, string.Join("; ", validation.Errors));
            var identity = PackageSessionPreparer.ComputeContentIdentity(source);
            var responses = new Dictionary<string, byte[]>();
            var layers = new List<RegistryPackageProjectionArtifact>();
            async Task AddLayer(SunderPackageProjectionKey key)
            {
                var (artifact, content) = await WriteProjectionAsync(artifacts, "portable", source, validation, new('b', 64), key);
                Assert.Equal(2, artifact.ProjectionFormatVersion);
                layers.Add(artifact);
                responses.Add(artifact.DownloadUrl, content);
            }
            await AddLayer(SunderPackageProjectionKey.Shared);
            if (worker) await AddLayer(SunderPackageProjectionKey.Runtime(rid));
            var targets = validation.Manifest!.Targets!.Select(t => ToRegistryTarget(t!)).ToArray();
            var plan = new RegistryPackageInstallPlanItem(PackageId, null, Version, identity,
                RegistryPackageActionKinds.PackageInstall, null, [], targets, layers);
            await using var provider = CreateProvider(Path.Combine(root, "state"), responses);
            var paths = provider.GetRequiredService<RuntimePackagePaths>();
            RuntimeLocalState.EnsureInitialized(paths.RootPath);
            var store = provider.GetRequiredService<InstalledPackageStore>();
            using var policy = new ActivePolicyTestContext();
            var subject = new RegistryPackageVersionIdentity(PackageId, Version, identity);
            await policy.RefreshAsync([subject]);
            var coordinator = new PackageStoreCoordinator(paths, store, new(paths), packagePolicies: policy.Cache);
            await coordinator.InitializeAsync();
            var transfers = provider.GetRequiredService<RuntimeContentTransferStore>();
            var downloader = provider.GetRequiredService<RegistryPackageArtifactDownloader>();
            Task<RegistryPackageDownload> Download(RegistryPackageInstallPlanItem item)
                => downloader.DownloadAsync(new(Origin), item, RuntimeSelection(), [], default);
            await Assert.ThrowsAsync<InvalidDataException>(() => Download(plan with { PackageContentIdentity = new('c', 64) }));
            await Assert.ThrowsAsync<InvalidDataException>(() => Download(plan with
                { Artifacts = [layers[0] with { ProjectionFormatVersion = 1 }, .. layers.Skip(1)] }));
            if (worker)
                await Assert.ThrowsAsync<InvalidDataException>(() => downloader.DownloadAsync(new(Origin),
                    plan with { Artifacts = [layers[0]] }, [new("app", rid)], [], default));
            Assert.Empty(Directory.GetFiles(paths.TransferRootPath));

            var provenance = new InstalledPackageProvenanceRecord(InstalledPackageSourceKind.Registry,
                InstalledPackageVersionPolicy.FollowTag, Origin, PackageId, RequestedTag: "latest", SourceIdentity: identity)
            {
                ProjectionFingerprint = PackageRuntimePrerequisiteService.ProjectionFingerprint(plan),
            };
            string UploadPath(RegistryPackageDownload download) => transfers.AcquireUpload(download.UploadId,
                RuntimeUploadKind.Package, provider.GetRequiredService<PackageSessionLifecycleService>().Generation, consume: false)!.FilePath;
            var upload = await Download(plan);
            Assert.Null(upload.Browser);
            var install = new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: UploadPath(upload),
                Provenance: provenance, ConsentManifestSha256: layers[0].ManifestSha256,
                ExecutionRuntimeBindings: worker ? [InstalledPackageExecutionRuntimeBindingTests.Binding(rid)] : [])
            {
                RegistryProjectionTargets = worker ? [new("runtime", rid)] : [],
            };
            if (worker)
            {
                // A projected Worker archive must never pass as a complete local release.
                Assert.False((await SunderPackageArchiveInspector.InspectArchiveAsync(install.ArchiveFilePath!)).Success);
                Assert.False((await coordinator.ExecuteAsync([install with { RegistryProjectionTargets = [] }])).Success);
            }
            Assert.False((await coordinator.ExecuteAsync([install with { RegistryProjectionTargets = [new("runtime", other)] }])).Success);
            Assert.False((await coordinator.ExecuteAsync([install with { ConsentManifestSha256 = new('f', 64) }])).Success);
            Assert.False((await coordinator.ExecuteAsync([install with { Provenance = provenance with { ProjectionFingerprint = null } }])).Success);
            Assert.Empty(await store.ListAsync());
            var result = await coordinator.ExecuteAsync([install]);
            Assert.True(result.Success, result.Message);
            upload.Discard(transfers);
            var installed = Assert.Single(await store.ListAsync());
            Assert.Equal(identity, installed.ContentIdentity);
            Assert.Equal(identity, installed.SourcePackageContentIdentity);
            Assert.Equal(provenance, installed.Provenance);
            Assert.Equal(worker ? [new InstalledPackageTargetRecord("runtime", rid)] : Array.Empty<InstalledPackageTargetRecord>(),
                installed.AcquiredTargets);
            Assert.False(Directory.Exists(Path.Combine(installed.InstallPath, "payload/runtime", other)));
            foreach (var name in new[] { SunderPackageFormat.ManifestPath, SunderPackageFormat.ContentIndexPath })
                Assert.Equal(File.ReadAllBytes(Path.Combine(source, name)), File.ReadAllBytes(Path.Combine(installed.InstallPath, name)));
            Directory.Delete(artifacts, true);
            policy.Clock.Advance(TimeSpan.FromHours(25));
            Assert.Throws<PackagePolicyDeniedException>(() => policy.Require(subject));

            await using var offline = CreateProvider(paths.RootPath, new Dictionary<string, byte[]>());
            store = offline.GetRequiredService<InstalledPackageStore>();
            coordinator = new PackageStoreCoordinator(paths, store, new(paths), packagePolicies: policy.Cache);
            await coordinator.InitializeAsync();
            var retained = Assert.Single(await store.ListAsync());
            var manifest = await store.VerifyRetainedManifestAsync(retained, default);
            Assert.Equal(ui, manifest.Ui is not null);
            Assert.Equal(worker ? 2 : 0, manifest.Targets!.Count);
            await Assert.ThrowsAsync<InvalidDataException>(() => store.VerifyRetainedManifestAsync(retained with
                { Provenance = provenance with { SourceIdentity = new('d', 64) } }, default));
            if (manifest.Ui is { } presentation)
            {
                var presentations = offline.GetRequiredService<BrowserPresentationSource>();
                var admission = new CompanionBrowserAccess.Admission(
                    new(PackageId, PackageSourceKind.Installed, retained.InstallPath, Manifest: manifest), retained);
                var inventory = await presentations.InventoryAsync(admission, presentation, default);
                var row = Assert.Single(inventory.Files);
                var file = new RuntimeBrowserFile(row.Path, row.Size, row.Sha256);
                var original = await presentations.ObjectAsync(admission, file, default);
                var path = Path.Combine(retained.InstallPath, SunderUiInventory.ObjectRoot, row.Sha256);
                await File.WriteAllBytesAsync(path, new byte[original.Length]);
                await Assert.ThrowsAsync<InvalidDataException>(() => presentations.ObjectAsync(admission, file, default));
                var replacement = plan with { CurrentVersion = Version, ActionKind = RegistryPackageActionKinds.PackageUpdate };
                var resolver = new RegistryPackagePlanResolver(provider.GetRequiredService<RegistryHttpClient>(),
                    store, NullLogger<RegistryPackagePlanResolver>.Instance, TimeProvider.System);
                var request = new RuntimeRegistryPackageBatchRequest(Origin, [new(PackageId, Version, [])], Reinstall: true);
                var url = new Uri(new Uri(Origin), RegistryApiRoutes.PackageResolvePackageChanges).AbsoluteUri;
                void Reply(RegistryPackageInstallPlanItem item) => responses[url] = JsonSerializer.SerializeToUtf8Bytes(
                    new RegistryResolveInstallPlanResponse(true, [item], [], [], [], []), JsonSerializerOptions.Web);

                // Reinstall must replace this exact release. A verified receipt
                // alone is insufficient to keep, update or discover it.
                Reply(replacement with { ActionKind = RegistryPackageActionKinds.Keep });
                Assert.False((await resolver.ResolveAsync(request, default)).Plan.Success);
                Reply(replacement with { PackageContentIdentity = new('c', 64) });
                Assert.False((await resolver.ResolveAsync(request, default)).Plan.Success);
                Reply(replacement with { Artifacts = [layers[0] with { Sha256 = new('a', 64) }, .. layers.Skip(1)] });
                Assert.False((await resolver.ResolveAsync(request, default)).Plan.Success);
                Reply(replacement);
                Assert.False((await resolver.ResolveAsync(request with { Reinstall = false }, default)).Plan.Success);
                Assert.False((await resolver.ResolveAsync(new(Origin,
                    [new(PackageId, null, [], "other")], Reinstall: true), default)).Plan.Success);
                Assert.True((await resolver.ResolveAsync(new(Origin,
                    [new(PackageId, null, [], "latest")], Reinstall: true), default)).Plan.Success);
                var indexPath = Path.Combine(retained.InstallPath, SunderPackageFormat.ContentIndexPath);
                var index = await File.ReadAllBytesAsync(indexPath);
                await File.AppendAllTextAsync(indexPath, " ");
                Assert.False((await resolver.ResolveAsync(request, default)).Plan.Success);
                await File.WriteAllBytesAsync(indexPath, index);
                var resolved = (await resolver.ResolveAsync(request, default)).Plan;
                Assert.True(resolved.Success, string.Join(" | ", resolved.Errors));
                upload = await Download(Assert.Single(resolved.Items));
                var repair = install with
                {
                    Kind = PackageStoreMutationKind.Upgrade, PackageId = PackageId, Reinstall = true, ArchiveFilePath = UploadPath(upload),
                };
                Assert.False((await coordinator.ExecuteAsync([repair])).Success);
                Assert.True(PackageStorePolicy.CatalogsEqual([retained], await store.ListAsync()));
                await policy.RefreshAsync([subject]);
                var repaired = await coordinator.ExecuteAsync([repair]);
                Assert.True(repaired.Success, repaired.Message);
                upload.Discard(transfers);
                Assert.Equal(original, await presentations.ObjectAsync(admission with { Installed = Assert.Single(await store.ListAsync()) }, file, default));
            }
            Assert.True((await coordinator.ExecuteAsync([new PackageStoreMutation(PackageStoreMutationKind.Uninstall, PackageId)])).Success);
            Assert.Empty(await store.ListAsync());
            Assert.Empty(Directory.GetFiles(paths.TransferRootPath));
            Assert.Empty(Directory.GetFileSystemEntries(paths.StagingRootPath));
        }
        finally { await Sunder.Core.TestSupport.TemporaryDirectoryScopeOptions.Default.DeleteDirectory(root, default); }
    }
}
