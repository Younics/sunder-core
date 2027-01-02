using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.Host.TestSupport;
using Sunder.Sdk.Compatibility;
using Xunit;
using Request = Sunder.Runtime.Contracts.RuntimeCompanionManagementRequest;
using Result = Sunder.Runtime.Contracts.RuntimeCompanionManagementResult;

namespace Sunder.Runtime.Host.Tests;

public sealed partial class RegistryRuntimeArchitectureTests
{
    [Fact]
    public async Task CompanionManagement_PreviewsAndAppliesOnlyTheSelectedHostPlanOnce()
    {
        const string address = "https://registry.example/";
        HttpMessageHandler? browse = null;
        var clock = new ManagementClock();
        await using var fixture = await ExecutionRuntimeFixture.ManagementFixture.CreateAsync(timeProvider: clock, configure: services =>
        {
            services.AddSingleton<IExecutionRuntimeLaunchResolver>(TestExecutionRuntimeLaunchResolver.Instance);
            services.AddSingleton(new CompanionMarketplaceOrigin(address));
            services.AddHttpClient("companion-marketplace").ConfigurePrimaryHttpMessageHandler(() => browse!);
        });
        var root = fixture.Paths.RootPath;
        var provider = fixture.Provider;
        try
        {
            const string id = "test.remote";
            const string version = "1.0.0";
            var original = await CreateRegistryArtifactAsync(root, "original", address, id, null, version,
                SunderPackageFormat.SupportedRuntimeIdentifiers,
                [SunderSdkCapabilities.CoreV1, SunderSdkCapabilities.DockerEnvironmentV1,
                    SunderSdkCapabilities.RpcV1, SunderWorkerProtocol.V2Capability]);
            var next = await CreateRegistryArtifactAsync(root, "updated", address, id, version, "1.1.0",
                SunderPackageFormat.SupportedRuntimeIdentifiers);
            var registry = provider.GetRequiredService<ExecutionRuntimeFixture.PackagePolicyHandler>();
            var authority = ActivePolicyTestContext.Allowed(new("", [], [], null));
            registry.Plan = new(true, [original.PlanItem], [], [], [], [], new('a', 64), ExecutionRuntimeFixture.Now.AddMinutes(5))
            {
                PackagePolicy = authority.PackagePolicy,
                ResolutionPolicy = new(authority.PackagePolicy, [], [], [], []),
            };
            registry.Artifacts = original.ContentByUrl;
            var compatible = true;
            var icon = new byte[RuntimeBrowserChunk.MaxBytes + 3];
            browse = new DelegateHandler(request =>
            {
                Assert.Null(request.Headers.Authorization);
                Assert.Equal(HttpMethod.Get, request.Method);
                var url = request.RequestUri!;
                Assert.Equal("registry.example", url.Host);
                if (url.AbsolutePath == RegistryApiRoutes.PackageVersionIcon(id, version))
                {
                    Assert.Equal("?thumbnail=true", url.Query);
                    return new(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent(icon) };
                }
                Assert.Contains("rid=" + PackageTargetSelection.GetCurrentRuntimeIdentifier(), url.Query);
                Assert.Contains("profiles=", url.Query);
                var device = new RegistryPackageDeviceCompatibility(version, version);
                if (url.AbsolutePath.EndsWith("/packages", StringComparison.Ordinal))
                {
                    Assert.Contains("query=hello%20%26%20world", url.Query);
                    return new(HttpStatusCode.OK)
                    {
                        RequestMessage = request,
                        Content = JsonContent.Create(new RegistryPackageSummary[]
                        {
                            new(id, "Remote", "Test", version, null, false, default, default) { DeviceCompatibility = device },
                        }),
                    };
                }
                Assert.EndsWith("/packages/" + id, url.AbsolutePath);
                return new(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = JsonContent.Create(new RegistryPackageDetails(id, "Remote", "Test", version, null,
                        [new(version, false, null, default) { DeviceCompatibility = new(compatible) }], default, default)
                        { DeviceCompatibility = device }),
                };
            });
            var lifecycle = provider.GetRequiredService<InstalledPackageLifecycleService>();
            await lifecycle.InitializeAsync();
            provider.GetRequiredService<RuntimeSessionOwner>().MarkReady();
            var management = provider.GetRequiredService<CompanionManagement>();
            var instance = lifecycle.Stamp.RuntimeInstanceId;
            var channel = Guid.NewGuid();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            async Task<Result> Send(Request request, bool manage = true, Guid? connection = null)
            {
                while (true)
                {
                    var result = await management.ExchangeAsync(new(connection ?? channel, manage, request), timeout.Token);
                    Assert.Equal(request, result.Request);
                    if (result.State != "working") return result;
                    request = new(instance, "status", Ticket: result.Ticket);
                }
            }
            async Task Confirm(Result review)
            {
                Assert.True(review.State == "review", review.Description);
                var confirmation = new Request(instance, "confirm", Ticket: review.Ticket);
                await Assert.ThrowsAsync<RuntimeValidationException>(() => Send(confirmation, connection: Guid.NewGuid()));
                await Assert.ThrowsAsync<RuntimeValidationException>(() =>
                    management.ExchangeAsync(new(channel, true, confirmation), timeout.Token, desktop: true));
                var applied = await Send(confirmation);
                Assert.True(applied.State == "done", applied.Description);
                await Assert.ThrowsAsync<RuntimeValidationException>(() => Send(confirmation));
            }
            Assert.Equal(id, Assert.Single((await Send(new(instance, "packages", Query: "hello & world"), false)).Items).Id);
            var artwork = new Request(instance, "package-icon", id, version);
            var first = (await Send(artwork, false)).Icon!;
            var last = (await Send(artwork with { Page = 1 }, false)).Icon!;
            Assert.Equal(first.Sha256, last.Sha256);
            Assert.Equal(icon.Length, first.Size);
            Assert.Equal(RuntimeBrowserChunk.MaxBytes, first.Bytes.Length);
            Assert.Equal(3, last.Bytes.Length);
            icon = new byte[RuntimeCompanionMenuPage.MaxIconBytes + 1];
            await Assert.ThrowsAsync<InvalidDataException>(() => Send(artwork));
            var select = new Request(instance, "track", id, version);
            await Assert.ThrowsAsync<RuntimeValidationException>(() => Send(select, false));
            await Assert.ThrowsAsync<RuntimeValidationException>(() => Send(select with { Id = ".." }));
            await Assert.ThrowsAsync<RuntimeValidationException>(() => Send(select with { Version = "1.0.01" }));
            await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() => Send(select with { RuntimeInstanceId = Guid.NewGuid() }));
            compatible = false;
            Assert.Equal("incompatible", Assert.Single((await Send(new(instance, "package", id))).Items).Kind);
            Assert.Equal("error", (await Send(select)).State);
            compatible = true;
            var stale = await Send(select);
            Assert.Contains(SunderSdkCapabilities.DockerEnvironmentV1, stale.Description);
            Assert.Contains("Download and retain", stale.Description);
            registry.Plan = registry.Plan with { ResolutionFingerprint = new('b', 64) };
            Assert.Equal("error", (await Send(new(instance, "confirm", Ticket: stale.Ticket))).State);
            Assert.Equal(0, registry.Downloads);
            Assert.Empty((await fixture.ManagementState.ReadAsync(default)).ManualInstalls);
            Assert.Empty(await lifecycle.GetInstalledAsync());
            await Confirm(await Send(select));
            Assert.Single((await fixture.ManagementState.ReadAsync(default)).ManualInstalls);
            Assert.True(registry.Downloads > 0);
            Assert.Equal("enabled", Assert.Single((await Send(new(instance, "installed"))).Items).Kind);
            Assert.Contains((await Send(new(instance, "details", id), false)).Items, i => i.Kind == "versions");
            var old = await Send(new(instance, "uninstall", id, version), connection: Guid.NewGuid());
            Assert.Equal("review", old.State);
            var expired = await Send(new(instance, "disable", id, version));
            clock.Now = clock.Now.AddMinutes(2);
            await Assert.ThrowsAsync<RuntimeValidationException>(() => Send(new(instance, "confirm", Ticket: expired.Ticket)));
            var other = Guid.NewGuid();
            var concurrent = await Send(new(instance, "uninstall", id, version), connection: other);
            var disable = await Send(new(instance, "disable", id, version));
            Assert.True(Assert.Single(await lifecycle.GetInstalledAsync()).IsEnabled);
            await Confirm(disable);
            Assert.Equal("error", (await Send(new(instance, "confirm", Ticket: concurrent.Ticket), connection: other)).State);
            Assert.Equal("disabled", Assert.Single((await Send(new(instance, "installed"))).Items).Kind);
            await Confirm(await Send(new(instance, "enable", id, version)));
            registry.Plan = registry.Plan with { Items = [next.PlanItem], ResolutionFingerprint = new('c', 64) };
            registry.Artifacts = next.ContentByUrl;
            var one = await Send(new(instance, "update", id, version));
            Assert.Equal("review", one.State);
            Assert.Contains("1.0.0 → 1.1.0", one.Description);
            Assert.Equal("done", (await Send(new(instance, "discard", Ticket: one.Ticket))).State);
            await Assert.ThrowsAsync<RuntimeValidationException>(() => Send(new(instance, "confirm", Ticket: one.Ticket)));
            await Confirm(await Send(new(instance, "update-all")));
            Assert.Equal("1.1.0", Assert.Single(await lifecycle.GetInstalledAsync()).Version);
            Assert.Equal("error", (await Send(new(instance, "uninstall", id, version))).State);

            // Pin the previous build, even though it is also the latest tag.
            // The tag must not become the update policy after confirmation.
            registry.Plan = registry.Plan with
            {
                Items = [original.PlanItem with { CurrentVersion = "1.1.0", ActionKind = RegistryPackageActionKinds.PackageUpdate }],
                ResolutionFingerprint = new('d', 64),
            };
            registry.Artifacts = original.ContentByUrl;
            var pin = select with { Operation = "install" };
            var downgrade = await Send(pin);
            Assert.Equal("Downgrade and pin version", downgrade.Title);
            Assert.Contains("1.1.0 → 1.0.0", downgrade.Description);
            Assert.Equal("1.1.0", Assert.Single(await lifecycle.GetInstalledAsync()).Version);
            await Confirm(downgrade);
            var pinned = Assert.Single(await fixture.InstalledPackages.ListAsync());
            Assert.Equal(version, pinned.Version);
            Assert.Equal(InstalledPackageVersionPolicy.ExplicitVersion, pinned.Provenance.VersionPolicy);
            Assert.Equal(version, pinned.Provenance.RequestedVersion);
            Assert.Null(pinned.Provenance.RequestedTag);
            Assert.Equal("install", Assert.Single((await Send(new(instance, "package", id))).Items).Kind);
            Assert.Equal("error", (await Send(select)).State);
            Assert.DoesNotContain((await Send(new(instance, "details", id))).Items, item => item.Kind == "update");
            var removal = new Request(instance, "uninstall", id, version);
            var review = await Send(removal);
            await management.ExchangeAsync(new(channel, false, null), timeout.Token);
            await Assert.ThrowsAsync<RuntimeValidationException>(() => Send(new(instance, "confirm", Ticket: review.Ticket)));
            await Confirm(await Send(removal));
            Assert.Empty(await lifecycle.GetInstalledAsync());
        }
        finally
        {
            await ShutdownPackageLifecycleAsync(provider);
        }
    }

    private sealed class ManagementClock : TimeProvider
    {
        internal DateTimeOffset Now = ExecutionRuntimeFixture.Now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task CompanionManagement_InstalledArtworkRequiresTheExactInventoryAndUnchangedBytes()
    {
        await using var fixture = await ExecutionRuntimeFixture.ManagementFixture.CreateAsync();
        var provider = fixture.Provider;
        var lifecycle = provider.GetRequiredService<InstalledPackageLifecycleService>();
        await lifecycle.InitializeAsync();
        try
        {
            const string id = "test.artwork";
            const string version = "1.0.0";
            var root = fixture.Paths.GetInstalledPackagePath(id, version);
            CanonicalPackageTestBuilder.WriteExplodedPackage(root, id, version, typeof(ExecutionRuntimeFixture).Assembly.Location,
                roles: ["app"]);
            var path = Path.Combine(root, SunderPackageFormat.ManifestPath);
            var manifest = JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
            manifest["icon"] = "icon.png";
            File.WriteAllText(path, manifest.ToJsonString());
            var file = Path.Combine(root, "payload", "shared", "icon.png");
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFAgH/VscvDQAAAABJRU5ErkJggg==");
            File.WriteAllBytes(file, png);
            CanonicalPackageTestBuilder.WriteContentIndex(root);
            var record = CanonicalPackageTestBuilder.CreateInstalledRecord(root, id, version, isEnabled: false);
            await fixture.InstalledPackages.WriteAsync([record]);
            provider.GetRequiredService<RuntimeSessionOwner>().MarkReady();
            var management = provider.GetRequiredService<CompanionManagement>();
            var channel = Guid.NewGuid();
            Task<Result> Read(Request request) => management.ExchangeAsync(new(channel, false, request), default);
            var request = new Request(lifecycle.Stamp.RuntimeInstanceId, "installed-icon", id, version);
            Assert.Null((await Read(request with { Version = "1.0.1" })).Icon);
            var icon = Assert.IsType<RuntimeCompanionIcon>((await Read(request)).Icon);
            Assert.Equal(png, icon.Bytes.ToArray());
            Assert.Equal(record.ContentInventory.Single(f => f.Path == "payload/shared/icon.png").Sha256, icon.Sha256);
            png[^1] ^= 1;
            File.WriteAllBytes(file, png);
            await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() => Read(request));
        }
        finally { await ShutdownPackageLifecycleAsync(provider); }
    }

    [Fact]
    public async Task CompanionManagement_AdoptsLocalSourceAndReviewsEveryCascadingRemoval()
    {
        const string address = "https://registry.example/";
        const string id = "test.adoption";
        const string consumerId = "test.consumer";
        const string version = "1.0.0";
        await using var fixture = await ExecutionRuntimeFixture.ManagementFixture.CreateAsync(configure: services =>
        {
            services.AddSingleton(new CompanionMarketplaceOrigin(address));
            services.AddSingleton<IExecutionRuntimeLaunchResolver>(TestExecutionRuntimeLaunchResolver.Instance);
        });
        var provider = fixture.Provider;
        var lifecycle = provider.GetRequiredService<InstalledPackageLifecycleService>();
        await lifecycle.InitializeAsync();
        try
        {
            await fixture.EnsureAndBindPackageAsync(id);
            var artifact = await CreateRegistryArtifactAsync(fixture.Paths.RootPath, "adoption", address, id,
                version, version, [PackageTargetSelection.GetCurrentRuntimeIdentifier()], roles: ["runtime"]);
            var registry = provider.GetRequiredService<ExecutionRuntimeFixture.PackagePolicyHandler>();
            var authority = ActivePolicyTestContext.Allowed(new("", [], [], null));
            registry.Plan = new(true, [artifact.PlanItem], [], [], [], [], new('a', 64), ExecutionRuntimeFixture.Now.AddMinutes(5))
            {
                PackagePolicy = authority.PackagePolicy, ResolutionPolicy = new(authority.PackagePolicy, [], [], [], []),
            };
            registry.Artifacts = artifact.ContentByUrl;
            provider.GetRequiredService<RuntimeSessionOwner>().MarkReady();
            var management = provider.GetRequiredService<CompanionManagement>();
            var instance = lifecycle.Stamp.RuntimeInstanceId;
            var channel = Guid.NewGuid();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            async Task<Result> Send(Request request)
            {
                while (true)
                {
                    var reply = await management.ExchangeAsync(new(channel, true, request), timeout.Token);
                    if (reply.State != "working") return reply;
                    request = new(instance, "status", Ticket: reply.Ticket);
                }
            }
            var adoption = await Send(new(instance, "adopt", id, version));
            Assert.True(adoption.State == "review", adoption.Description);
            Assert.Contains(address, adoption.Description);
            Assert.Contains("follow latest", adoption.Description);
            Assert.Equal(0, registry.Downloads);
            var applied = await Send(new(instance, "confirm", Ticket: adoption.Ticket));
            Assert.True(applied.State == "done", applied.Description);
            var adopted = Assert.Single(await fixture.InstalledPackages.ListAsync());
            Assert.Equal(InstalledPackageSourceKind.Registry, adopted.Provenance.SourceKind);
            Assert.Equal(InstalledPackageVersionPolicy.FollowTag, adopted.Provenance.VersionPolicy);
            Assert.Equal("error", (await Send(new(instance, "adopt", id, version))).State);

            var path = fixture.Paths.GetInstalledPackagePath(consumerId, version);
            InstalledPackageDependencyRecord[] dependencies = [new(id, version)];
            CanonicalPackageTestBuilder.WriteExplodedPackage(path, consumerId, version, typeof(ExecutionRuntimeFixture).Assembly.Location,
                roles: ["app"], dependencies: dependencies);
            var consumer = CanonicalPackageTestBuilder.CreateInstalledRecord(path, consumerId, version,
                isEnabled: false, dependencies: dependencies);
            await fixture.InstalledPackages.WriteAsync([adopted, consumer]);
            var review = await Send(new(instance, "uninstall", id, version));
            Assert.Equal("review", review.State);
            Assert.Contains(id + " " + version, review.Description);
            Assert.Contains(consumerId + " " + version, review.Description);
            Assert.Equal(2, (await lifecycle.GetInstalledAsync()).Count);
            Assert.Equal("done", (await Send(new(instance, "confirm", Ticket: review.Ticket))).State);
            Assert.Empty(await lifecycle.GetInstalledAsync());
        }
        finally { await ShutdownPackageLifecycleAsync(provider); }
    }
}
