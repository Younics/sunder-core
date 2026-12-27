using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Core.TestSupport;
using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Endpoints;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.LocalState;
using Xunit;

namespace Sunder.Runtime.Host.Tests;

public sealed partial class RuntimeProtocolHttpIntegrationTests
{
    [Fact]
    public async Task CompanionBrowser_RechecksLiveAuthorityAndGenerationForCachedRanges()
    {
        using var temporary = TemporaryDirectoryScope.Create("sunder-companion-browser");
        using var policy = new ActivePolicyTestContext();
        RuntimeLocalState.EnsureInitialized(policy.Paths.RootPath);
        const string id = "example.browser";
        const string version = "1.0.0";
        var source = CanonicalPackageTestBuilder.WriteExplodedPackage(temporary.GetPath("source"),
            id, version, typeof(RuntimeProtocolHttpIntegrationTests).Assembly.Location, roles: ["app"]);
        var path = Path.Combine(source, SunderPackageFormat.ManifestPath);
        var manifest = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        CanonicalPackageTestBuilder.AddBrowserPresentation(source, manifest);
        File.WriteAllText(path, manifest.ToJsonString());
        var payload = Path.Combine(source, "payload", "app", "browser-wasm");
        var bytes = Enumerable.Range(0, RuntimeBrowserChunk.MaxBytes + 7).Select(i => (byte)(i % 251)).ToArray();
        File.WriteAllBytes(Path.Combine(payload, "app.wasm"), bytes);
        for (var i = 1; i < RuntimeBrowserPage.PageSize; ++i)
            File.WriteAllText(Path.Combine(payload, $"data-{i}.js"), $"/* {i} */");
        CanonicalPackageTestBuilder.WriteContentIndex(source);
        var archive = temporary.GetPath("presentation.sunderpkg");
        ZipFile.CreateFromDirectory(source, archive);
        var subject = new RegistryPackageVersionIdentity(id, version, PackageSessionPreparer.ComputeContentIdentity(source));

        await using var server = await RuntimeHttpServer.StartAsync(
            app => app.MapGroup("/api/v1").MapPackageSessionEndpoints().MapInstalledPackageEndpoints().MapContentTransferEndpoints(),
            services =>
            {
                services.AddRuntimeHostServices(policy.Paths, new RuntimeBearerTokenValidator(RuntimeHttpServer.Token));
                services.AddSingleton(policy.Cache);
                services.AddSingleton(policy.Client);
                services.AddSingleton<IPolicyContinuousClock>(policy.Clock);
            });
        var owner = server.Services.GetRequiredService<RuntimeSessionOwner>();
        using var client = new RuntimeManagementClient(() => new(server.BaseUri, RuntimeHttpServer.Token), new HttpClientHandler());
        using var http = new HttpClient { BaseAddress = server.BaseUri };
        try
        {
            owner.MarkReady();
            var installed = await client.ApplyLocalPackageAsync(archive, id, false, false);
            Assert.True(installed.Success, installed.Message);
            File.Delete(archive);
            var catalog = await client.GetCompanionPackagesAsync(0);
            var package = Assert.Single(catalog.Packages);
            Assert.True(package.HasBrowserPresentation);
            var key = new RuntimeBrowserPresentationKey(catalog.RuntimeInstanceId, catalog.SessionGeneration,
                id, version, package.SourceContentIdentity);
            var request = new RuntimeBrowserPageRequest(key, null, 0);
            const string endpoint = "api/v1/packages/companion/browser/page";
            using var anonymous = await http.PostAsJsonAsync(endpoint, request);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            var store = server.Services.GetRequiredService<InstalledPackageStore>();
            var record = Assert.Single(await store.ListAsync());
            Assert.Equal(subject, InstalledPackagePolicyRecord.Subject(record));
            Assert.Null(record.Policy);
            var local = await client.ReadBrowserPageAsync(request);
            Assert.Equal(id + ".main", Assert.Single(local.Views).ViewId);
            await store.WriteAsync([record with { Policy = policy.Cache.CaptureInstalled(record) }]);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadBrowserPageAsync(request))).StatusCode);
            await policy.RefreshAsync([subject]);
            await store.WriteAsync([record with { Policy = policy.Cache.CaptureInstalled(record) }]);
            var first = await client.ReadBrowserPageAsync(request);
            Assert.Equal(local.ProjectionIdentity, first.ProjectionIdentity);
            Assert.Equal(id + ".main", Assert.Single(first.Views).ViewId);
            Assert.Equal(RuntimeBrowserPage.PageSize, first.Files.Count);
            var last = await client.ReadBrowserPageAsync(new(key, first.ProjectionIdentity, 1));
            Assert.Empty(last.Views);
            Assert.Equal("index.html", Assert.Single(last.Files).Name);
            var asset = first.Files[0];
            Assert.Equal("app.wasm", asset.Name);
            var range = new RuntimeBrowserChunkRequest(key, first.ProjectionIdentity, asset.Sha256, 0);
            var chunk = await client.ReadBrowserChunkAsync(range);
            Assert.Equal(range, chunk.Request);
            Assert.Equal(bytes[..RuntimeBrowserChunk.MaxBytes], chunk.Data.ToArray());
            var resume = range with { Offset = chunk.Data.Length };
            Assert.Equal(bytes[resume.Offset..], (await client.ReadBrowserChunkAsync(resume)).Data.ToArray());
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", RuntimeHttpServer.Token);
            using var page = await http.PostAsJsonAsync(endpoint, request);
            using var raw = await http.PostAsJsonAsync("api/v1/packages/companion/browser/chunk", resume);
            Assert.True(page.IsSuccessStatusCode && page.Headers.CacheControl!.NoStore);
            Assert.True(raw.IsSuccessStatusCode && raw.Headers.CacheControl!.NoStore);
            Assert.Equal(HttpStatusCode.BadRequest, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadBrowserPageAsync(request with { Page = 1 }))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadBrowserChunkAsync(range with { Offset = bytes.Length }))).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadBrowserChunkAsync(range with { ProjectionIdentity = new string('0', 64) }))).StatusCode);
            policy.Clock.Advance(TimeSpan.FromHours(25));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadBrowserChunkAsync(resume))).StatusCode);
            await policy.RefreshAsync([subject]);
            Assert.Equal(bytes[resume.Offset..], (await client.ReadBrowserChunkAsync(resume)).Data.ToArray());
            // Rebind the same manifest to a Registry installation in a new
            // generation. A range miss must never renew distribution approval.
            const string origin = ActivePolicyTestContext.Origin + "/";
            var registry = record with
            {
                LocalBrowserArchiveSha256 = null,
                Provenance = new(InstalledPackageSourceKind.Registry, InstalledPackageVersionPolicy.ExplicitVersion,
                    origin, id, RequestedVersion: version, SourceIdentity: subject.PackageContentIdentity),
            };
            await store.WriteAsync([registry]);
            var prior = owner.State.ActiveSession;
            var active = Assert.Single(prior.GetActivePackageSources()) with { RegistryPolicyOrigin = origin };
            await owner.PublishAsync(new ActivePackageSession(null, new Dictionary<string, ActiveLoadedPackage>(),
                prior.GetSessionPackages().ToDictionary(p => p.PackageId), readySources: [active]),
                owner.Sources.Snapshot(), [], [], owner.Generation);
            Assert.Equal(HttpStatusCode.Conflict, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadBrowserChunkAsync(resume))).StatusCode);
            var current = key with { SessionGeneration = owner.Generation };
            var access = server.Services.GetRequiredService<CompanionBrowserAccess>();
            await access.RequireAsync(current, default);
            var refreshes = 0;
            policy.Response = sync =>
            {
                Assert.Equal(subject, Assert.Single(sync.Packages));
                refreshes++;
                return ActivePolicyTestContext.Allowed(sync);
            };
            policy.Clock.Advance(TimeSpan.FromHours(25));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadBrowserChunkAsync(resume with { Key = current }))).StatusCode);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadBrowserPageAsync(new(current, first.ProjectionIdentity, 0)))).StatusCode);
            Assert.Equal(0, refreshes);
            await access.AuthorizeAcquisitionAsync(current, default);
            await access.RequireAsync(current, default);
            Assert.Equal(1, refreshes);
            await store.WriteAsync([registry with { Policy = new("PolicyBlocked", "blocked", ActivePolicyTestContext.Origin, subject, []) }]);
            await Assert.ThrowsAsync<RuntimeUnavailableException>(() => access.AuthorizeAcquisitionAsync(current, default));
            Assert.Equal(1, refreshes);
        }
        finally { await owner.State.ClearActiveSessionAsync(); }
    }
}
