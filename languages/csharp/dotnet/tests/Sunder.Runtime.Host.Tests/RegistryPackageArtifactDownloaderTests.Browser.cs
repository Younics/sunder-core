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
            using (var open = await presentations.OpenAsync(package, default))
            {
                Assert.Equal("index.html", Assert.Single(open.Files).Name);
                Assert.Equal("<!doctype html>", Encoding.UTF8.GetString(await open.ReadAsync("index.html", default)));
                await Assert.ThrowsAsync<InvalidDataException>(() => open.ReadAsync(SunderPackageFormat.ManifestPath, default));
                await Assert.ThrowsAsync<InvalidDataException>(() => open.ReadAsync("../index.html", default));
                var staged = Assert.Single(Directory.GetFiles(paths.StagingRootPath, "index.html", SearchOption.AllDirectories));
                await File.WriteAllTextAsync(staged, "X!doctype html>");
                await Assert.ThrowsAsync<InvalidDataException>(() => open.ReadAsync("index.html", default));
            }
            Assert.Empty(Directory.EnumerateDirectories(paths.StagingRootPath));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.WriteAsync([package with { LocalBrowserArchiveSha256 = "../browser" }]));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.WriteAsync([package with { Provenance = InstalledPackageProvenanceRecord.Unknown }]));
            var unsupported = package with { LocalBrowserArchiveSha256 = null, Provenance = InstalledPackageProvenanceRecord.Unknown };
            await store.WriteAsync([unsupported]);
            await Assert.ThrowsAsync<InvalidDataException>(() => presentations.OpenAsync(unsupported, default));
            await store.WriteAsync([package]);
            var archive = Assert.Single(Directory.GetFiles(paths.LocalBrowserProjectionRootPath));
            await File.AppendAllTextAsync(archive, "changed");
            await Assert.ThrowsAsync<InvalidDataException>(() => presentations.OpenAsync(package, default));
            Assert.True((await InstalledPackageProjection.ValidateAsync(package)).Success);
            var removed = await coordinator.ExecuteAsync([new PackageStoreMutation(PackageStoreMutationKind.Uninstall, PackageId)]);
            Assert.True(removed.Success, removed.Message);
            await coordinator.InitializeAsync();
            Assert.False(File.Exists(archive));
            Assert.Empty(Directory.EnumerateDirectories(paths.StagingRootPath));
        }
        finally { await Sunder.Core.TestSupport.TemporaryDirectoryScopeOptions.Default.DeleteDirectory(root, default); }
    }

    [Fact]
    public async Task BrowserLookupChecksExactInstalledReleaseAndRechecksCatalogAfterDownload()
    {
        var root = CreateTempDirectory();
        try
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
            var plan = CreatePlanItem(fixture.SharedArtifact, fixture.RuntimeArtifact, fixture.Targets);
            var version = new RegistryPackageVersionDetails(PackageId, PackageId, null, Version, null, false, null,
                [], new(sourceSha, 12345, "canonical"), fixture.Targets,
                [fixture.SharedArtifact, fixture.RuntimeArtifact, fixture.AppArtifact!, browser],
                [], [], [], 2, 1, DateTimeOffset.UtcNow, [])
            {
                Information = new(plan.PackageContentIdentity, [], [], [], []),
            };
            var versionUrl = new Uri(new Uri(Origin), RegistryApiRoutes.PackageVersion(PackageId, Version)).AbsoluteUri;
            var responses = new Dictionary<string, byte[]>(fixture.ContentByUrl) { [browser.DownloadUrl] = content };
            var requested = new List<string>();
            Func<Task>? onDownload = null;
            await using var provider = CreateProvider(Path.Combine(root, "state"), responses, async (request, _) =>
            {
                Assert.Null(request.Headers.Authorization);
                var url = request.RequestUri!.AbsoluteUri;
                lock (requested) requested.Add(url);
                if (url == browser.DownloadUrl && onDownload is not null) await onDownload();
            });
            var paths = provider.GetRequiredService<RuntimePackagePaths>();
            RuntimeLocalState.EnsureInitialized(paths.RootPath);
            var store = provider.GetRequiredService<InstalledPackageStore>();
            var coordinator = new PackageStoreCoordinator(paths, store, new(paths));
            await coordinator.InitializeAsync();
            var transfer = provider.GetRequiredService<RuntimeContentTransferStore>();
            var upload = await provider.GetRequiredService<RegistryPackageArtifactDownloader>()
                .DownloadAsync(new(Origin), plan, RuntimeSelection(), [], default);
            var lease = transfer.AcquireUpload(upload.UploadId, RuntimeUploadKind.Package,
                provider.GetRequiredService<PackageSessionLifecycleService>().Generation, consume: false)!;
            var provenance = new InstalledPackageProvenanceRecord(InstalledPackageSourceKind.Registry,
                InstalledPackageVersionPolicy.FollowTag, Origin, PackageId, RequestedTag: "latest", SourceIdentity: plan.PackageContentIdentity)
            {
                ProjectionFingerprint = PackageRuntimePrerequisiteService.ProjectionFingerprint(plan),
            };
            var result = await coordinator.ExecuteAsync([new PackageStoreMutation(PackageStoreMutationKind.Install,
                ArchiveFilePath: lease.FilePath, Provenance: provenance, ConsentManifestSha256: browser.ManifestSha256)
                { RegistryProjectionTargets = RuntimeKeys() }]);
            transfer.DiscardUpload(upload.UploadId);
            Assert.True(result.Success, result.Message);
            var package = Assert.Single(await store.ListAsync());
            Assert.Null(package.LocalBrowserArchiveSha256);
            Assert.DoesNotContain(browser.DownloadUrl, requested);
            var presentations = provider.GetRequiredService<BrowserPresentationSource>();
            void Respond(RegistryPackageVersionDetails details)
            {
                requested.Clear();
                responses[versionUrl] = JsonSerializer.SerializeToUtf8Bytes(details, JsonSerializerOptions.Web);
            }
            Respond(version);
            using (var open = await presentations.OpenAsync(package, default))
            {
                Assert.Equal([versionUrl, browser.DownloadUrl], requested);
                Assert.Equal(browser.ProjectionContentIdentity, open.Identity);
                Assert.Equal(PackageId + ".main", Assert.Single(open.Target.Views!)!.ViewId);
                Assert.Equal("<!doctype html>", Encoding.UTF8.GetString(await open.ReadAsync("index.html", default)));
            }
            foreach (var wrong in new[]
            {
                version with { Version = "1.0.1" },
                version with { Information = null },
                version with { Information = version.Information with { PackageContentIdentity = sourceSha } },
                version with { CanonicalArtifact = version.CanonicalArtifact with { Sha256 = plan.PackageContentIdentity } },
                version with { Projections = version.Projections.Select(p => p with { SourceArchiveSha256 = new('c', 64) }).ToArray(),
                    CanonicalArtifact = version.CanonicalArtifact with { Sha256 = new('c', 64) } },
                version with { Targets = version.Targets.Select(t => t.Kind == "browser" ? t with { Views = [] } : t).ToArray() },
                ReplaceBrowser(browser with { ManifestSha256 = new('d', 64) }),
                ReplaceBrowser(browser with { Sha256 = "" }),
                ReplaceBrowser(browser with { Size = long.MaxValue }),
                ReplaceBrowser(browser with { DownloadUrl = "https://other.invalid/replacement" }),
                ReplaceBrowser(fixture.SharedArtifact),
            })
            {
                Respond(wrong);
                await Assert.ThrowsAsync<InvalidDataException>(() => presentations.OpenAsync(package, default));
                Assert.Equal([versionUrl], requested);
            }
            Respond(ReplaceBrowser(browser with { ProjectionContentIdentity = new('e', 64) }));
            await Assert.ThrowsAsync<InvalidDataException>(() => presentations.OpenAsync(package, default));
            Assert.Equal([versionUrl, browser.DownloadUrl], requested);
            Respond(ReplaceBrowser(browser with { Sha256 = new('f', 64) }));
            await Assert.ThrowsAsync<RuntimeValidationException>(() => presentations.OpenAsync(package, default));
            var legacy = package with { Provenance = package.Provenance with { ProjectionFingerprint = null } };
            await store.WriteAsync([legacy]);
            requested.Clear();
            await Assert.ThrowsAsync<InvalidDataException>(() => presentations.OpenAsync(legacy, default));
            Assert.Empty(requested);
            await store.WriteAsync([package]);
            // A policy update does not change catalog binding identity or IsEnabled.
            var denial = new InstalledPackagePolicyRecord("PolicyBlocked", "blocked",
                RegistryActivePolicyClient.Origin(Origin), InstalledPackagePolicyRecord.Subject(package), []);
            Respond(version);
            onDownload = () => store.WriteAsync([package with { Policy = denial }]);
            await Assert.ThrowsAsync<InvalidDataException>(() => presentations.OpenAsync(package, default));
            Assert.Equal([versionUrl, browser.DownloadUrl], requested);
            requested.Clear();
            await Assert.ThrowsAsync<InvalidDataException>(() => presentations.OpenAsync(package, default));
            Assert.Empty(requested);
            await store.WriteAsync([package]);
            Respond(version);
            onDownload = () => store.WriteAsync([package with { IsEnabled = false }]);
            await Assert.ThrowsAsync<InvalidDataException>(() => presentations.OpenAsync(package, default));
            Assert.Equal([versionUrl, browser.DownloadUrl], requested);
            requested.Clear();
            await Assert.ThrowsAsync<InvalidDataException>(() => presentations.OpenAsync(package, default));
            Assert.Empty(requested);
            Assert.Empty(Directory.EnumerateDirectories(paths.StagingRootPath));
            Assert.Empty(Directory.EnumerateFiles(paths.TransferRootPath));
            Assert.False(Directory.Exists(paths.LocalBrowserProjectionRootPath));
            Assert.True((await InstalledPackageProjection.ValidateAsync(package)).Success);

            RegistryPackageVersionDetails ReplaceBrowser(RegistryPackageProjectionArtifact replacement)
                => version with { Projections = [.. version.Projections.Take(3), replacement] };
        }
        finally { await Sunder.Core.TestSupport.TemporaryDirectoryScopeOptions.Default.DeleteDirectory(root, default); }
    }
}
