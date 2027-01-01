using System.Net.Security;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.LocalState;
using Xunit;

namespace Sunder.Runtime.Host.Tests;

public sealed class LiveRegistryInstallationTests
{
    [ExternalArtifactFact("SUNDER_REQUIRE_LIVE_INSTALLATION", "SUNDER_LIVE_INSTALLATION_INPUT", "SUNDER_LIVE_INSTALLATION_PHASE")]
    [Trait("Category", "ExternalArtifact")]
    public async Task RealRegistryTransactionsPreserveReadinessAndLocalExecutionAfterWithdrawal()
    {
        var inputPath = Environment.GetEnvironmentVariable("SUNDER_LIVE_INSTALLATION_INPUT")!;
        Assert.InRange(new FileInfo(inputPath).Length, 1, 32_768);
        var input = JsonSerializer.Deserialize<Input>(await File.ReadAllBytesAsync(inputPath), RegistryActivePolicyClient.Json)!;
        var phase = Environment.GetEnvironmentVariable("SUNDER_LIVE_INSTALLATION_PHASE")!;
        Assert.Contains(phase, new[] { "matrix", "install", "update", "offline", "denied", "offline-denied", "ui", "ui-offline" });
        Assert.Equal("https", new Uri(input.RegistryOrigin).Scheme); Assert.Equal("localhost", new Uri(input.RegistryOrigin).Host);
        if (phase == "matrix") foreach (var scenario in input.Matrices) await Exercise(scenario.PackageId, scenario);
        else if (phase is "ui" or "ui-offline") await Exercise("example.install.ui", null);
        else await Exercise("available", null);

        async Task Exercise(string name, Scenario? scenario)
        {
            var root = Path.Combine(input.RuntimeRoot, name); RuntimeLocalState.EnsureInitialized(root); var paths = new RuntimePackagePaths(root);
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, ServerCertificateCustomValidationCallback = (_, certificate, _, errors) => certificate is not null
                && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 && Convert.ToHexStringLower(certificate.GetCertHash(HashAlgorithmName.SHA256)) == input.CertificateSha256 };
            using var network = new NetworkGate(handler, phase is "offline" or "offline-denied" or "ui-offline");
            var services = new ServiceCollection(); services.AddRuntimeHostServices(paths, new RuntimeBearerTokenValidator("installation-test"));
            services.AddSingleton<IHttpClientFactory>(new Factory(network));
            services.AddSingleton(new CompanionMarketplaceOrigin(input.RegistryOrigin));
            await using var provider = services.BuildServiceProvider();
            var lifecycle = provider.GetRequiredService<InstalledPackageLifecycleService>(); await lifecycle.InitializeAsync();
            var installed = provider.GetRequiredService<InstalledPackageStore>(); var changes = provider.GetRequiredService<RegistryPackageChangeOrchestrator>();
            try
            {
                if (scenario is not null)
                {
                    if (scenario.Optional && scenario.Required)
                    {
                        var denied = await Assert.ThrowsAsync<RuntimeRequiredProviderException>(() => changes.InstallAsync(Request(scenario.PackageId, "1.0.0"), default));
                        Assert.Equal(RpcReadinessErrorCodes.RequiredProviderUnsatisfied, denied.Code);
                        Assert.Empty(await installed.ListAsync()); Assert.False(provider.GetRequiredService<PackageStoreCoordinator>().HasPreparedStages); return;
                    }
                    var request = Request(scenario.PackageId, "1.0.0");
                    if (scenario.Optional && !scenario.Required) request = await Ready(request);
                    var result = await changes.InstallAsync(request, default);
                    Assert.Equal(scenario.Optional && !scenario.Required, result.Success);
                    var records = await installed.ListAsync();
                    if (result.Success)
                    {
                        var consumer = Assert.Single(records); Assert.Equal(scenario.PackageId, consumer.PackageId); Assert.Empty(consumer.DependsOn);
                        Assert.Equal("omitted", Assert.Single(consumer.Compatibility!.Resolution.OptionalPackages).Disposition);
                        Assert.Equal(InstalledPackageSourceKind.Registry, consumer.Provenance.SourceKind);
                        Assert.Null(consumer.Policy);
                    }
                    else
                    {
                        Assert.Empty(records);
                        if (scenario.Optional) Assert.Contains(RpcReadinessErrorCodes.RequiredProviderUnsatisfied, JsonSerializer.Serialize(result));
                    }
                    Assert.False(provider.GetRequiredService<PackageStoreCoordinator>().HasPreparedStages); return;
                }
                if (phase is "ui" or "ui-offline")
                {
                    // This acquisition has no native target. Exercise the real
                    // Registry plan, then reopen the same UI with the server gone.
                    var owner = provider.GetRequiredService<RuntimeSessionOwner>();
                    owner.MarkReady();
                    if (phase == "ui")
                    {
                        var result = await changes.InstallAsync(await Ready(Request(name, "1.0.0")), default);
                        Assert.True(result.Success, result.Message);
                        Assert.True(result.RuntimeSessionApplied);
                        Assert.True(network.Requests > 0);

                        // Desktop and paired clients use this same Host review.
                        // The damaged payload cannot be kept or read by the repair.
                        var original = Assert.Single(await installed.ListAsync());
                        var row = Assert.Single(original.ContentInventory, file => file.Path.StartsWith(SunderUiInventory.ObjectRoot, StringComparison.Ordinal));
                        var entry = LocalBrowserProjectionStore.ObjectPath(paths, row.Sha256);
                        File.Delete(entry);
                        var instance = owner.GetSnapshot().RuntimeInstanceId;
                        var versions = await provider.GetRequiredService<CompanionMarketplace>()
                            .ReadAsync(new(instance, "package", name), default);
                        var choice = Assert.Single(versions.Items);
                        Assert.Equal("install", choice.Kind);
                        Assert.Contains("Reinstall", choice.Description);
                        var review = await provider.GetRequiredService<CompanionPackageChanges>()
                            .PreviewAsync(new(instance, choice.Kind, choice.Id, choice.Version), default);
                        Assert.Contains($"Reinstall {name} 1.0.0", review.Description);
                        Assert.NotNull(review.Apply);
                        Assert.False(File.Exists(entry));
                        var restored = await review.Apply(default);
                        Assert.False(restored.Failed, restored.Description);
                        Assert.True(File.Exists(entry));
                        Assert.Equal(original.Provenance, Assert.Single(await installed.ListAsync()).Provenance);
                    }
                    else
                    {
                        var loaded = await lifecycle.LoadInstalledPackagesAsync();
                        Assert.True(loaded.Success, string.Join(" | ", loaded.Errors));
                    }
                    var record = Assert.Single(await installed.ListAsync());
                    Assert.Empty(record.AcquiredTargets!);
                    Assert.Equal(InstalledPackageSourceKind.Registry, record.Provenance.SourceKind);
                    Assert.Equal(record.ContentIdentity, record.Provenance.SourceIdentity);
                    Assert.Equal(PackageHostRoles.Ui, Assert.Single(owner.GetSnapshot().SessionPackages).HostRoles);
                    var key = new RuntimeBrowserPresentationKey(owner.GetSnapshot().RuntimeInstanceId, owner.Generation,
                        name, "1.0.0", record.ContentIdentity);
                    var delivery = provider.GetRequiredService<CompanionBrowserDelivery>();
                    var page = await delivery.PageAsync(new(key, null, 0), default);
                    Assert.Equal(RuntimeBrowserUi.ProtocolV1, page.Ui!.Protocol);
                    Assert.Equal(name + ".settings", Assert.Single(page.Views).ViewId);
                    var file = Assert.Single(page.Files);
                    Assert.Equal(file.Name, page.Ui.Entry);
                    var chunk = await delivery.ChunkAsync(new(key, page.ProjectionIdentity, file.Sha256, 0), default, desktop: true);
                    Assert.Equal(file.Sha256, Convert.ToHexStringLower(SHA256.HashData(chunk.Data.Span)));
                    if (phase == "ui-offline") Assert.Equal(0, network.Requests);
                    return;
                }
                if (phase == "install")
                {
                    var result = await changes.InstallAsync(await Ready(Request("example.install.consumer", "1.0.0")), default);
                    Assert.True(result.Success, JsonSerializer.Serialize(result)); Assert.True(result.RuntimeSessionApplied);
                    Assert.Equal(2, (await installed.ListAsync()).Count);
                }
                if (phase == "update")
                {
                    var result = await changes.InstallAsync(await Ready(Request("example.install.authority", "1.1.0")), default);
                    Assert.True(result.Success, JsonSerializer.Serialize(result));
                    var before = File.ReadAllBytes(paths.StateFilePath);
                    var rejected = await changes.InstallAsync(Request("example.install.authority", "2.0.0"), default);
                    Assert.False(rejected.Success); Assert.Equal(before, File.ReadAllBytes(paths.StateFilePath));
                }
                var state = await installed.ListAsync(); var imported = Assert.Single(state, value => value.PackageId == "example.install.consumer");
                Assert.NotNull(imported.Compatibility);
                Assert.Equal("1.0.0", Assert.Single(imported.Compatibility.Resolution.RestoreProvenance).Artifact.Inventory.PackageVersion);
                if (phase != "install") Assert.Equal("1.1.0", Assert.Single(state, value => value.PackageId == "example.install.authority").Version);
                if (phase == "denied")
                {
                    var before = await File.ReadAllBytesAsync(paths.StateFilePath);
                    var reacquisition = await changes.InstallAsync(Request(imported.PackageId, imported.Version) with { Reinstall = true }, default);
                    Assert.False(reacquisition.Success, reacquisition.Message);
                    Assert.Contains("block", reacquisition.Message, StringComparison.OrdinalIgnoreCase);
                    Assert.Equal(before, await File.ReadAllBytesAsync(paths.StateFilePath));
                }
                if (phase is "denied" or "offline" or "offline-denied")
                {
                    var loaded = await lifecycle.LoadInstalledPackagesAsync(); Assert.True(loaded.Success, string.Join(" | ", loaded.Errors));
                    Assert.Contains(provider.GetRequiredService<PackageSessionState>().GetActivePackageSources(), value => value.PackageId == imported.PackageId);
                }
                if (phase is "offline" or "offline-denied") Assert.Equal(0, network.Requests);
            }
            finally { await provider.GetRequiredService<RuntimeSessionOwner>().State.ClearActiveSessionAsync(); }

            async Task<RuntimeRegistryPackageRequest> Ready(RuntimeRegistryPackageRequest request)
            {
                var before = await installed.ListAsync();
                var source = new RuntimeRegistryPackageBatchRequest(request.RegistryOrigin,
                    [new(request.PackageId, request.Version, request.DesiredTargets ?? [], request.Version is null ? request.Tag : null, request.VersionRange, request.Required)],
                    request.IncludePrerelease, request.AllowDowngrade, request.Reinstall, request.CapabilityConsents, request.ExpectedResolutionFingerprint);
                var preview = await provider.GetRequiredService<PackageRuntimePrerequisiteService>()
                    .PreviewAsync(new(Registry: source), default);
                Assert.True(preview.Success, preview.Message);
                Assert.True(preview.Satisfied, preview.Message);
                Assert.Empty(preview.Requirements); // No Worker means no runtime-install prompt.
                Assert.Equal(PackageTargetSelection.GetCurrentRuntimeIdentifier(), preview.Rid);
                Assert.Matches("^[0-9a-f]{64}$", preview.SourceFingerprint);
                Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await installed.ListAsync()));
                Assert.False(provider.GetRequiredService<PackageStoreCoordinator>().HasPreparedStages);
                return request with { RuntimePrerequisiteExpectation = new(preview.SourceFingerprint, preview.Rid) };
            }
        }
        RuntimeRegistryPackageRequest Request(string id, string version) => new(input.RegistryOrigin, id, Version: version,
            DesiredTargets: [new("app", PackageTargetSelection.GetCurrentRuntimeIdentifier())]);
    }
    private sealed record Scenario(string PackageId, bool Optional, bool Required);
    private sealed record Input(string RegistryOrigin, string CertificateSha256, string RuntimeRoot, IReadOnlyList<Scenario> Matrices);
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    }
    private sealed class NetworkGate(HttpMessageHandler inner, bool offline) : DelegatingHandler(inner)
    {
        internal int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.False(offline, "Restarted installed packages must load from verified local state without HTTP.");
            Requests++; return base.SendAsync(request, token);
        }
    }
}
