using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Core.TestSupport;
using Sunder.Package.Format;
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
    public async Task CompanionPackages_ProjectOnlyCurrentInstalledSourcesAndFollowTheOperationCursor()
    {
        using var temporary = TemporaryDirectoryScope.Create("sunder-companion-packages");
        await using var server = await RuntimeHttpServer.StartAsync(
            app => app.MapGroup("/api/v1").MapPackageSessionEndpoints(),
            services => services.AddRuntimeHostServices(new RuntimePackagePaths(temporary.RootPath),
                new RuntimeBearerTokenValidator(RuntimeHttpServer.Token)));
        var owner = server.Services.GetRequiredService<RuntimeSessionOwner>();
        var events = server.Services.GetRequiredService<RuntimeEventStreamService>();
        var connection = new RuntimeConnectionInfo(server.BaseUri, RuntimeHttpServer.Token);
        using var client = new RuntimeManagementClient(() => connection, new HttpClientHandler());
        using var http = new HttpClient { BaseAddress = server.BaseUri };
        const string path = "api/v1/packages/companion/0";
        using var anonymous = await http.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", RuntimeHttpServer.Token);
        var invalid = await Assert.ThrowsAsync<RuntimeClientException>(() => client.GetCompanionPackagesAsync(-1));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var initial = await client.GetCompanionPackagesAsync(0);
        Assert.Equal(events.RuntimeInstanceId, initial.RuntimeInstanceId);
        Assert.Empty(initial.Packages);
        var packages = new Dictionary<string, SessionPackageDescriptor>();
        var sources = new List<RuntimePackageSource>();
        void Add(string id, PackageSourceKind kind, bool enabled = true, string version = "1.2.3")
        {
            packages.Add(id, new(id, id.EndsWith('0') ? "Bad\u202ename" : "Studio", "1.2.3", PackageHostRoles.App,
                null, enabled, enabled ? PackageReadinessState.Ready : PackageReadinessState.Disabled, [],
                null, "private-fault", null, 0));
            sources.Add(new(id, kind, "private-path", HostRoles: PackageHostRoles.App, ContentIdentity: new string('a', 64),
                Manifest: new SunderPackageManifest { Id = id, Version = version }) { RegistryPolicyOrigin = "private-origin" });
        }
        const int size = RuntimeCompanionPackagePage.PageSize;
        for (var i = size; i >= 0; --i) Add($"pkg.{i:D2}", PackageSourceKind.Installed);
        Add("private-dev", PackageSourceKind.Dev);
        Add("private-disabled", PackageSourceKind.Installed, enabled: false);
        Add("private-stale", PackageSourceKind.Installed, version: "1.0.0");
        await owner.PublishAsync(new ActivePackageSession(null, new Dictionary<string, ActiveLoadedPackage>(),
            packages, readySources: sources), owner.Sources.Snapshot(), ["private-warning"], ["private-error"], owner.Generation);
        try
        {
            owner.MarkReady();
            using var acquisition = events.BeginPackageOperation();
            var gate = server.Services.GetRequiredService<RuntimeOperationGate>();
            await using (await gate.EnterAsync())
            {
                events.PublishOperationPhase(RuntimeOperationPhase.DevReloading, ["private-operation"]);
                Assert.True((await client.GetCompanionPackagesAsync(0)).PackageOperationActive);
                events.PublishOperationPhase(RuntimeOperationPhase.Idle);
            }
            var before = events.GetSnapshot().SequenceId;
            var first = await client.GetCompanionPackagesAsync(0);
            Assert.Equal(RuntimeBootstrapState.Ready, first.BootstrapState);
            Assert.True(first.PackageOperationActive);
            Assert.Equal(owner.Generation, first.SessionGeneration);
            // The automatic runtime check can publish an invalidation while
            // the HTTP response is in flight. Its event must remain replayable.
            var after = events.GetSnapshot(first.SequenceId);
            Assert.InRange(first.SequenceId, before, after.SequenceId);
            Assert.False(after.HistoryGap);
            Assert.Equal(after.SequenceId - first.SequenceId, after.Events.Count);
            Assert.All(after.Events, item => Assert.Equal(RuntimeEventKind.ExecutionRuntimesChanged, item.Kind));
            Assert.Equal(size + 1, first.TotalPackages);
            Assert.Equal(Enumerable.Range(0, size).Select(i => $"pkg.{i:D2}"), first.Packages.Select(p => p.PackageId));
            Assert.Equal("", first.Packages[0].DisplayName);
            Assert.Equal(new RuntimeCompanionPackage("pkg.01", "Studio", "1.2.3", new string('a', 64),
                PackageReadinessState.Ready, true), first.Packages[1]);
            using var raw = await http.GetAsync(path);
            Assert.True(raw.Headers.CacheControl!.NoStore);
            var body = await raw.Content.ReadAsStringAsync();
            Assert.Contains("pkg.00", body);
            Assert.DoesNotContain("private-", body);
            events.PublishOperationPhase(RuntimeOperationPhase.DevReloadDebounce, ["private-operation"]);
            acquisition.Dispose();
            Assert.Equal(RuntimeOperationPhase.DevReloadDebounce, events.GetSnapshot().OperationPhase);
            var last = await client.GetCompanionPackagesAsync(int.MaxValue);
            Assert.Equal(1, last.Page);
            Assert.Equal($"pkg.{size:D2}", Assert.Single(last.Packages).PackageId);
            Assert.False(last.PackageOperationActive);
            Assert.True(last.SequenceId > first.SequenceId);
            await owner.PublishAsync(ActivePackageSession.CreateEmpty(), owner.Sources.Snapshot(), [], [], owner.Generation);
            var replaced = await client.GetCompanionPackagesAsync(last.Page);
            Assert.True(replaced.SessionGeneration > last.SessionGeneration);
            Assert.Equal(0, replaced.Page);
            Assert.Equal(0, replaced.TotalPackages);
            Assert.Empty(replaced.Packages);
        }
        finally { await owner.State.ClearActiveSessionAsync(); }
    }
}
