using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.LocalState;
using Xunit;

namespace Sunder.Runtime.Host.Tests;

public sealed partial class RegistryPackageArtifactDownloaderTests
{
    [Fact]
    public async Task LocalBrowserFilesSurviveUploadRemovalButNeverFallBackToRegistry()
    {
        var root = CreateTempDirectory();
        try
        {
            var source = Path.Combine(root, "artifacts", "local-browser", "source");
            await CreateProjectionFixtureAsync(root, "local-browser", new('a', 64), "local browser",
                configureManifest: (manifest, _) => CanonicalPackageTestBuilder.AddBrowserPresentation(source, manifest));
            var original = Path.Combine(root, "input.sunderpkg");
            ZipFile.CreateFromDirectory(source, original);
            await using var provider = CreateProvider(Path.Combine(root, "state"), new Dictionary<string, byte[]>());
            var paths = provider.GetRequiredService<RuntimePackagePaths>();
            RuntimeLocalState.EnsureInitialized(paths.RootPath);
            var store = provider.GetRequiredService<InstalledPackageStore>();
            var coordinator = new PackageStoreCoordinator(paths, store, new(paths));
            await coordinator.InitializeAsync();
            var result = await coordinator.ExecuteAsync([new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: original)]);
            Assert.True(result.Success, result.Message);
            var package = Assert.Single(await store.ListAsync());
            File.Delete(original);
            Directory.Delete(source, true);

            var presentations = provider.GetRequiredService<BrowserPresentationSource>();
            var open = await presentations.OpenAsync(package, default);
            Assert.Empty(Directory.EnumerateFileSystemEntries(paths.StagingRootPath));
            var asset = Assert.Single(open.Files);
            Assert.Equal("index.html", asset.Name);
            Assert.Equal("<!doctype html>", Encoding.UTF8.GetString(asset.Bytes.Span));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.WriteAsync([package with { LocalBrowserArchiveSha256 = "../browser" }]));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.WriteAsync([package with { Provenance = InstalledPackageProvenanceRecord.Unknown }]));
            var unsupported = package with { LocalBrowserArchiveSha256 = null, Provenance = InstalledPackageProvenanceRecord.Unknown };
            await store.WriteAsync([unsupported]);
            await Assert.ThrowsAsync<InvalidDataException>(() => presentations.OpenAsync(unsupported, default));
            await store.WriteAsync([package]);
            var archive = Assert.Single(Directory.GetFiles(paths.LocalBrowserProjectionRootPath));
            // An open view owns verified buffers, with no mutable files to reopen.
            // A new acquisition must still reject any change to the retained ZIP.
            await File.AppendAllTextAsync(archive, "changed");
            await Assert.ThrowsAsync<InvalidDataException>(() => presentations.OpenAsync(package, default));
            Assert.Equal("<!doctype html>", Encoding.UTF8.GetString(asset.Bytes.Span));
            Assert.Empty(Directory.EnumerateFileSystemEntries(paths.StagingRootPath));
            Assert.True((await InstalledPackageProjection.ValidateAsync(package)).Success);
            var removed = await coordinator.ExecuteAsync([new PackageStoreMutation(PackageStoreMutationKind.Uninstall, PackageId)]);
            Assert.True(removed.Success, removed.Message);
            await coordinator.InitializeAsync();
            Assert.False(File.Exists(archive));
            Assert.Empty(Directory.EnumerateDirectories(paths.StagingRootPath));
        }
        finally { await Sunder.Core.TestSupport.TemporaryDirectoryScopeOptions.Default.DeleteDirectory(root, default); }
    }

    private static async Task<(RegistryArtifactAcquisition Acquisition, RegistryPackageVersionDetails Version,
        Dictionary<string, byte[]> Responses)> CreateBrowserReleaseAsync(string root)
    {
        const string name = "browser-version";
        var artifactRoot = Path.Combine(root, "artifacts", name);
        var source = Path.Combine(artifactRoot, "source");
        var sourceSha = new string('b', 64);
        var fixture = await CreateProjectionFixtureAsync(root, name, sourceSha, "registry browser",
            configureManifest: (manifest, _) => CanonicalPackageTestBuilder.AddBrowserPresentation(source, manifest));
        var validation = await SunderPackageArchiveInspector.ValidateExtractedPackageAsync(source);
        var (browser, content) = await WriteProjectionAsync(artifactRoot, name, source, validation, sourceSha,
            SunderPackageProjectionKey.App(SunderPackageFormat.BrowserRid));
        var plan = CreatePlanItem(fixture.SharedArtifact, fixture.AppArtifact!, fixture.Targets);
        var selected = new RegistryPackageTargetRequest("app", fixture.AppArtifact!.Rid!);
        var version = new RegistryPackageVersionDetails(PackageId, PackageId, null, Version, null, false, null,
            [], new(sourceSha, 12345, "canonical"), fixture.Targets,
            [fixture.SharedArtifact, fixture.RuntimeArtifact, fixture.AppArtifact!, browser],
            [], [], [], 2, 1, DateTimeOffset.UtcNow, [])
        {
            Information = new(plan.PackageContentIdentity, [], [], [], []),
        };
        var versionUrl = new Uri(new Uri(Origin), RegistryApiRoutes.PackageVersion(PackageId, Version)).AbsoluteUri;
        var responses = new Dictionary<string, byte[]>(fixture.ContentByUrl)
        {
            [browser.DownloadUrl] = content,
            [versionUrl] = JsonSerializer.SerializeToUtf8Bytes(version, JsonSerializerOptions.Web),
        };
        return (new(new(Origin), plan, [selected], []), version, responses);
    }

    [Fact]
    public async Task BrowserBatchReusesTransferSlotsAndDiscardsBothUploadsOnGenerationChange()
    {
        var root = CreateTempDirectory();
        try
        {
            var (acquisition, version, responses) = await CreateBrowserReleaseAsync(root);
            var browser = version.Projections.Single(p => p.Rid == SunderPackageFormat.BrowserRid);
            var requests = 0;
            PackageSessionState? replace = null;
            var changeAt = browser.DownloadUrl;
            await using var provider = CreateProvider(root, responses, async (request, token) =>
            {
                Interlocked.Increment(ref requests);
                if (request.RequestUri!.AbsoluteUri == changeAt && replace is not null)
                    await replace.PublishSessionAsync(ActivePackageSession.CreateEmpty(), token);
            });
            var downloader = provider.GetRequiredService<RegistryPackageArtifactDownloader>();
            var transfer = provider.GetRequiredService<RuntimeContentTransferStore>();
            var limit = provider.GetRequiredService<RuntimeTransportPolicyOptions>().MaxPendingContentTransfers;
            var directory = provider.GetRequiredService<RuntimePackagePaths>().TransferRootPath;
            var batch = Enumerable.Repeat(acquisition, limit / 2).ToArray();
            await Assert.ThrowsAsync<RegistryArtifactTooLargeException>(() =>
                downloader.DownloadBatchAsync([.. batch, acquisition], Guid.Empty, null, default));
            Assert.Equal(0, requests);
            var uploads = await downloader.DownloadBatchAsync(batch, Guid.Empty, null, default);
            Assert.Equal(limit, uploads.SelectMany(u => new[] { u.UploadId, u.Browser!.Upload.UploadId }).Distinct().Count());
            Assert.Equal(limit, Directory.GetFiles(directory).Length);
            foreach (var upload in uploads) upload.Discard(transfer);
            Assert.Empty(Directory.GetFiles(directory));

            replace = provider.GetRequiredService<PackageSessionState>();
            var generation = replace.Generation;
            await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() =>
                downloader.DownloadBatchAsync([acquisition], Guid.Empty, null, default));
            Assert.Equal(generation + 1, replace.Generation);
            Assert.Empty(Directory.GetFiles(directory));

            changeAt = new Uri(new Uri(Origin), RegistryApiRoutes.PackageVersion(PackageId, Version)).AbsoluteUri;
            requests = 0;
            await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() =>
                downloader.DownloadBatchAsync([acquisition], Guid.Empty, null, default));
            Assert.Equal(1, requests);
            Assert.Equal(generation + 2, replace.Generation);
            Assert.Empty(Directory.GetFiles(directory));
        }
        finally { await Sunder.Core.TestSupport.TemporaryDirectoryScopeOptions.Default.DeleteDirectory(root, default); }
    }

    private sealed class InterruptBeforeCatalog : IPackageStoreFaultInjector
    {
        public void Hit(PackageStoreFaultPoint point)
        {
            if (point == PackageStoreFaultPoint.PayloadsCommitted) throw new PackageStoreSimulatedCrashException(point);
        }
    }

    [Fact]
    public async Task RegistryInstallVerifiesTheSelectedBrowserOnceAndReopensOfflineAfterRestart()
    {
        var root = CreateTempDirectory();
        try
        {
            var (acquisition, version, responses) = await CreateBrowserReleaseAsync(root);
            var plan = acquisition.Item;
            var selected = Assert.Single(acquisition.Targets);
            var sourceSha = version.CanonicalArtifact.Sha256;
            var browser = version.Projections.Single(p => p.Rid == SunderPackageFormat.BrowserRid);
            var content = responses[browser.DownloadUrl];
            var versionUrl = new Uri(new Uri(Origin), RegistryApiRoutes.PackageVersion(PackageId, Version)).AbsoluteUri;
            var requested = new List<string>();
            using var interrupted = new CancellationTokenSource();
            var cancel = false;
            await using var provider = CreateProvider(Path.Combine(root, "state"), responses, (request, _) =>
            {
                Assert.Null(request.Headers.Authorization);
                var url = request.RequestUri!.AbsoluteUri;
                lock (requested) requested.Add(url);
                if (url == browser.DownloadUrl && cancel) interrupted.Cancel();
                return Task.CompletedTask;
            });
            var paths = provider.GetRequiredService<RuntimePackagePaths>();
            RuntimeLocalState.EnsureInitialized(paths.RootPath);
            var store = provider.GetRequiredService<InstalledPackageStore>();
            using var policy = new ActivePolicyTestContext();
            var subject = new RegistryPackageVersionIdentity(PackageId, Version, plan.PackageContentIdentity);
            await policy.RefreshAsync([subject]);
            var coordinator = new PackageStoreCoordinator(paths, store, new(paths), packagePolicies: policy.Cache);
            await coordinator.InitializeAsync();
            var transfer = provider.GetRequiredService<RuntimeContentTransferStore>();
            var downloader = provider.GetRequiredService<RegistryPackageArtifactDownloader>();
            var events = new RuntimeEventStreamService();
            async Task<RegistryPackageDownload> Download(CancellationToken token = default)
                => Assert.Single(await downloader.DownloadBatchAsync([acquisition], Guid.NewGuid(), events, token));
            var provenance = new InstalledPackageProvenanceRecord(InstalledPackageSourceKind.Registry,
                InstalledPackageVersionPolicy.FollowTag, Origin, PackageId, RequestedTag: "latest", SourceIdentity: plan.PackageContentIdentity)
            {
                ProjectionFingerprint = PackageRuntimePrerequisiteService.ProjectionFingerprint(plan),
            };
            void Respond(RegistryPackageVersionDetails details)
            {
                requested.Clear();
                responses[versionUrl] = JsonSerializer.SerializeToUtf8Bytes(details, JsonSerializerOptions.Web);
            }
            responses[versionUrl] = "{"u8.ToArray();
            await Assert.ThrowsAsync<InvalidDataException>(() => Download());
            Assert.Equal([versionUrl], requested);
            foreach (var wrong in new[]
            {
                version with { Version = "1.0.1" },
                version with { IsYanked = true },
                version with { Information = null },
                version with { Information = version.Information! with { PackageContentIdentity = sourceSha } },
                version with { CanonicalArtifact = version.CanonicalArtifact with { Sha256 = plan.PackageContentIdentity } },
                version with { Projections = version.Projections.Select(p => p with { SourceArchiveSha256 = new('c', 64) }).ToArray(),
                    CanonicalArtifact = version.CanonicalArtifact with { Sha256 = new('c', 64) } },
                version with { Targets = version.Targets.Select(t => t.Kind == "browser" ? t with { Views = [] } : t).ToArray() },
                ReplaceBrowser(browser with { ManifestSha256 = new('d', 64) }),
                ReplaceBrowser(browser with { Sha256 = "" }),
                ReplaceBrowser(browser with { Size = long.MaxValue }),
                ReplaceBrowser(browser with { DownloadUrl = "https://[invalid" }),
                ReplaceBrowser(browser with { DownloadUrl = "https://other.invalid/replacement" }),
                ReplaceBrowser(browser with { DownloadUrl = "https://other.invalid/replacement" }) with
                    { TrustedArtifactOrigins = ["https://other.invalid"] },
                ReplaceBrowser(plan.Artifacts[0]),
            })
            {
                Respond(wrong);
                await Assert.ThrowsAsync<InvalidDataException>(() => Download());
                Assert.Equal([versionUrl], requested);
            }
            Respond(ReplaceBrowser(browser with { ProjectionContentIdentity = new('e', 64) }));
            await Assert.ThrowsAsync<InvalidDataException>(() => Download());
            Assert.Contains(browser.DownloadUrl, requested);
            Respond(ReplaceBrowser(browser with { Sha256 = new('f', 64) }));
            var failure = await Assert.ThrowsAsync<InvalidDataException>(() => Download());
            Assert.IsType<RuntimeValidationException>(failure.InnerException);
            Respond(version);
            cancel = true;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Download(interrupted.Token));
            cancel = false;
            Assert.Empty(await store.ListAsync());
            Assert.Empty(Directory.EnumerateFiles(paths.TransferRootPath));
            Assert.False(Directory.Exists(paths.LocalBrowserProjectionRootPath));
            Respond(version);
            var upload = await Download();
            Assert.Equal(versionUrl, requested[0]);
            Assert.Equal(4, requested.Count);
            Assert.Single(requested, url => url == browser.DownloadUrl);
            var report = events.GetSnapshot().Events.Last(e => e.DownloadProgress is not null).DownloadProgress!;
            var total = browser.Size + plan.Artifacts.Sum(a => a.Size);
            Assert.Equal(new RuntimePackageDownloadProgress(report.ProgressId, total, total, 1, 1)
            {
                Package = new(PackageId, RuntimePackageArtifactPhase.Ready, total, total),
            }, report);
            var lease = transfer.AcquireUpload(upload.UploadId, RuntimeUploadKind.Package,
                provider.GetRequiredService<PackageSessionLifecycleService>().Generation, consume: false)!;
            var install = new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: lease.FilePath,
                Provenance: provenance, ConsentManifestSha256: browser.ManifestSha256)
            {
                RegistryProjectionTargets = [new(selected.Role, selected.Rid)],
                RegistryBrowser = upload.Browser,
            };
            Assert.NotNull(upload.Browser);
            Assert.False((await coordinator.ExecuteAsync([install with { RegistryBrowser = null }])).Success);
            Assert.False((await coordinator.ExecuteAsync([install with
                { Provenance = provenance with { RegistryOrigin = "https://other.invalid/" } }])).Success);
            Assert.False((await coordinator.ExecuteAsync([install with
                { RegistryBrowser = upload.Browser with { NativeFingerprint = new('d', 64) } }])).Success);
            var input = upload.Browser.Upload.FilePath;
            await File.AppendAllTextAsync(input, "changed");
            Assert.False((await coordinator.ExecuteAsync([install])).Success);
            Assert.Empty(await store.ListAsync());
            Assert.Empty(Directory.EnumerateFileSystemEntries(paths.StagingRootPath));
            await File.WriteAllBytesAsync(input, content);
            // Publication happens before the catalog switch. A crash here must
            // leave no reachable UI or native package after recovery.
            var interruptedStore = new PackageStoreCoordinator(paths, store, new(paths), new InterruptBeforeCatalog(), policy.Cache);
            await Assert.ThrowsAsync<PackageStoreSimulatedCrashException>(() => interruptedStore.ExecuteAsync([install]));
            Assert.Single(Directory.GetFiles(paths.LocalBrowserProjectionRootPath));
            await coordinator.InitializeAsync();
            Assert.Empty(await store.ListAsync());
            Assert.Empty(Directory.GetFiles(paths.LocalBrowserProjectionRootPath));
            Assert.Empty(Directory.GetFileSystemEntries(paths.StagingRootPath));
            var result = await coordinator.ExecuteAsync([install]);
            upload.Discard(transfer);
            Assert.True(result.Success, result.Message);
            Assert.Empty(Directory.EnumerateFiles(paths.TransferRootPath));
            Directory.Delete(Path.Combine(root, "artifacts"), true);
            policy.Clock.Advance(TimeSpan.FromHours(25));
            Assert.Throws<PackagePolicyDeniedException>(() => policy.Require(subject));
            requested.Clear();
            await using var offline = CreateProvider(paths.RootPath, new Dictionary<string, byte[]>());
            store = offline.GetRequiredService<InstalledPackageStore>();
            coordinator = new PackageStoreCoordinator(paths, store, new(paths), packagePolicies: policy.Cache);
            await coordinator.InitializeAsync();
            var package = Assert.Single(await store.ListAsync());
            Assert.Equal(browser.Sha256, package.LocalBrowserArchiveSha256);
            Assert.Equal(sourceSha, package.RegistryBrowserSourceArchiveSha256);
            Assert.Equal(selected.Rid, Assert.Single(package.AcquiredTargets!).Rid);
            Assert.DoesNotContain(package.ContentInventory, file => file.Path.Contains("browser-wasm", StringComparison.Ordinal));
            var archive = Assert.Single(Directory.GetFiles(paths.LocalBrowserProjectionRootPath));
            Assert.Equal(content, await File.ReadAllBytesAsync(archive));
            var presentations = offline.GetRequiredService<BrowserPresentationSource>();
            var open = await presentations.OpenAsync(package, default);
            Assert.Equal(browser.ProjectionContentIdentity, open.Descriptor.ProjectionSha256);
            Assert.Equal(PackageId + ".main", Assert.Single(open.Target.Views!)!.ViewId);
            var asset = Assert.Single(open.Files);
            Assert.Equal("index.html", asset.Name);
            Assert.Equal("<!doctype html>", Encoding.UTF8.GetString(asset.Bytes.Span));
            await Assert.ThrowsAsync<InvalidDataException>(() => store.WriteAsync([package with
                { Provenance = package.Provenance with { ProjectionFingerprint = null } }]));
            await Assert.ThrowsAsync<InvalidDataException>(() => store.WriteAsync([package with { RegistryBrowserSourceArchiveSha256 = null }]));
            var changed = package with { RegistryBrowserSourceArchiveSha256 = new('f', 64) };
            await store.WriteAsync([changed]);
            await Assert.ThrowsAsync<InvalidDataException>(() => presentations.OpenAsync(changed, default));
            var denial = new InstalledPackagePolicyRecord("PolicyBlocked", "blocked",
                RegistryActivePolicyClient.Origin(Origin), InstalledPackagePolicyRecord.Subject(package), []);
            await store.WriteAsync([package with { Policy = denial }]);
            await Assert.ThrowsAsync<InvalidDataException>(() => presentations.OpenAsync(package, default));
            await store.WriteAsync([package with { IsEnabled = false }]);
            await Assert.ThrowsAsync<InvalidDataException>(() => presentations.OpenAsync(package, default));
            await store.WriteAsync([package]);
            await File.AppendAllTextAsync(archive, "changed");
            await Assert.ThrowsAsync<InvalidDataException>(() => presentations.OpenAsync(package, default));
            Assert.Empty(Directory.EnumerateFileSystemEntries(paths.StagingRootPath));
            Assert.True((await InstalledPackageProjection.ValidateAsync(package)).Success);
            File.Delete(archive);
            await Assert.ThrowsAsync<InvalidDataException>(() => presentations.OpenAsync(package, default));
            Assert.Empty(requested);

            // Exact repair requires fresh acquisition authority even when the
            // original data was usable offline. The native scope stays fixed.
            Respond(version with { IsYanked = true });
            acquisition = acquisition with { Item = plan with { CurrentVersion = Version, ActionKind = RegistryPackageActionKinds.PackageUpdate } };
            upload = await Download();
            lease = transfer.AcquireUpload(upload.UploadId, RuntimeUploadKind.Package,
                provider.GetRequiredService<PackageSessionLifecycleService>().Generation, consume: false)!;
            var repair = install with
            {
                Kind = PackageStoreMutationKind.Upgrade, PackageId = PackageId, Reinstall = true,
                ArchiveFilePath = lease.FilePath, RegistryBrowser = upload.Browser,
            };
            Assert.False((await coordinator.ExecuteAsync([repair])).Success);
            Assert.False(File.Exists(archive));
            Assert.True(PackageStorePolicy.CatalogsEqual([package], await store.ListAsync()));
            policy.Response = sync =>
            {
                var allowed = ActivePolicyTestContext.Allowed(sync, 2);
                return allowed with { Packages = [Assert.Single(allowed.Packages) with { VersionAvailability = "Yanked" }] };
            };
            await policy.RefreshAsync([subject]);
            // A repair waits for the previous read handle to close. A later
            // reader queues behind the repair and sees only the verified file.
            await File.WriteAllBytesAsync(archive, [0x42]);
            var stage = await coordinator.PrepareStageAsync([repair]);
            Assert.True(stage.Success, stage.Failure?.Message);
            var stageId = stage.Stage!.StageId;
            var next = await coordinator.ExecuteUnderPackagePolicyFenceAsync(stageId, async token =>
            {
                Task<PackageStoreCommitResult> commit;
                Task<SunderBrowserProjection> later;
                using (await store.OpenReadAsync(token))
                using (var prior = File.OpenRead(archive))
                {
                    commit = coordinator.CommitStageWithOutcomeAsync(stageId, token, packagePolicyFenceHeld: true);
                    later = LocalBrowserProjectionStore.ReadAsync(paths, store, package, Path.Combine(root, "later.zip"), token);
                    Assert.False(commit.IsCompleted);
                    Assert.False(later.IsCompleted);
                    Assert.Equal(0x42, prior.ReadByte());
                    Assert.Equal(-1, prior.ReadByte());
                }
                var committed = (await commit.WaitAsync(TimeSpan.FromSeconds(10))).OperationResult;
                Assert.True(committed.Success, committed.Message);
                return await later.WaitAsync(TimeSpan.FromSeconds(10));
            }, default);
            Assert.Equal(browser.ProjectionContentIdentity, next.Descriptor.ProjectionSha256);
            upload.Discard(transfer);
            var repaired = Assert.Single(await store.ListAsync());
            Assert.Equal(package.AcquiredTargets, repaired.AcquiredTargets);
            Assert.Equal(content, await File.ReadAllBytesAsync(archive));
            Assert.Equal(browser.ProjectionContentIdentity, (await presentations.OpenAsync(repaired, default)).Descriptor.ProjectionSha256);
            Assert.True((await coordinator.ExecuteAsync([new PackageStoreMutation(PackageStoreMutationKind.Uninstall, PackageId)])).Success);
            await coordinator.InitializeAsync();
            Assert.Empty(await store.ListAsync());
            Assert.False(File.Exists(archive));
            Assert.Empty(Directory.EnumerateFileSystemEntries(paths.StagingRootPath));
            Assert.Empty(Directory.EnumerateFileSystemEntries(paths.TransferRootPath));

            RegistryPackageVersionDetails ReplaceBrowser(RegistryPackageProjectionArtifact replacement)
                => version with { Projections = [.. version.Projections.Take(3), replacement] };
        }
        finally { await Sunder.Core.TestSupport.TemporaryDirectoryScopeOptions.Default.DeleteDirectory(root, default); }
    }
}
