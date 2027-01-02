using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sunder.Package.Format;
using Sunder.Package.Projections;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.Host.TestSupport;
using Sunder.Sdk.Rpc;
using Xunit;
using Xunit.Abstractions;
using Request = Sunder.Runtime.Contracts.RuntimeCompanionManagementRequest;
using Result = Sunder.Runtime.Contracts.RuntimeCompanionManagementResult;

namespace Sunder.Runtime.Host.Tests;

public sealed partial class RegistryRuntimeArchitectureTests
{
    private readonly ITestOutputHelper _output;

    public RegistryRuntimeArchitectureTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public Task CompanionManagement_NativeExecutionRequiresDesktopReviewOfTheCompleteRelease()
        => ReviewStandaloneAsync(null, null);

    [ExternalArtifactFact("SUNDER_REQUIRE_NATIVE_TEMPLATE_HOST_SMOKE",
        "SUNDER_NATIVE_TEMPLATE_ARCHIVE", "SUNDER_NATIVE_TEMPLATE_ARCHIVE_SHA256")]
    [Trait("Category", "ExternalArtifact")]
    public Task GeneratedNativeTemplate_ActivatesRecoversAndRetiresThroughTheHost()
        => ReviewStandaloneAsync(Environment.GetEnvironmentVariable("SUNDER_NATIVE_TEMPLATE_ARCHIVE")!,
            Environment.GetEnvironmentVariable("SUNDER_NATIVE_TEMPLATE_ARCHIVE_SHA256")!);

    private async Task ReviewStandaloneAsync(string? input, string? approvedArchive)
    {
        const string address = "https://registry.example/";
        RegistryPackageDetails? details = null;
        var log = new ExecutionRuntimeFixture.CapturingLogger<InstalledPackageLifecycleService>();
        await using var fixture = await ExecutionRuntimeFixture.ManagementFixture.CreateAsync(configure: services =>
        {
            services.AddSingleton<ILogger<InstalledPackageLifecycleService>>(log);
            services.AddSingleton(new CompanionMarketplaceOrigin(address));
            services.AddHttpClient("companion-marketplace").ConfigurePrimaryHttpMessageHandler(() => new DelegateHandler(
                request => new(HttpStatusCode.OK) { RequestMessage = request, Content = JsonContent.Create(details) }));
        });
        var provider = fixture.Provider;
        var lifecycle = fixture.PackageLifecycle;
        var management = provider.GetRequiredService<CompanionManagement>();
        var runtime = provider.GetRequiredService<RuntimeSessionOwner>();
        var instance = lifecycle.Stamp.RuntimeInstanceId;
        var channel = Guid.NewGuid();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        async Task<Result> Send(Request request, bool desktop)
        {
            while (true)
            {
                var result = await management.ExchangeAsync(new(channel, true, request), token, desktop);
                if (result.State != "working") return result;
                request = new(instance, "status", Ticket: result.Ticket);
            }
        }

        await lifecycle.InitializeAsync(token);
        runtime.MarkReady();
        try
        {
            var source = Path.Combine(fixture.Root, "source");
            var archive = Path.Combine(fixture.Root, "standalone.sunderpkg");
            var rid = PackageTargetSelection.GetCurrentRuntimeIdentifier();
            if (input is null)
            {
                // Inert loader tables only. This branch ends before any execution.
                PortableTestPackage.Standalone(source, "test.native", "1.0.0", rid);
                await SunderArchive.WriteDeterministicAsync(source, archive);
            }
            else
            {
                File.Copy(input, archive);
                Assert.Equal(approvedArchive, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(archive))));
                await SunderArchive.ExtractAtomicAsync(archive, source);
            }
            var validation = await SunderPackageArchiveInspector.InspectDevelopmentAsync(source, token);
            Assert.True(validation.Success, string.Join("; ", validation.Errors));
            var manifest = validation.Manifest!;
            var id = manifest.Id!;
            var version = manifest.Version!;
            var identity = validation.SourceContentIdentity!;
            Assert.NotEmpty(manifest.Targets!);
            Assert.All(manifest.Targets!, target => Assert.Equal(SunderPackageFormat.NativeWorkerTargetKind, target!.Kind));
            var artifact = await RegistryArtifactFixture.FromSourceAsync(fixture.Root, source, validation,
                "native", address, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(archive))));
            var device = new RegistryPackageDeviceCompatibility(version, version);
            details = new(id, id, "Test", version, null,
                [new(version, false, null, default) { DeviceCompatibility = new(true) }], default, default) { DeviceCompatibility = device };
            var registry = provider.GetRequiredService<ExecutionRuntimeFixture.PackagePolicyHandler>();
            var authority = ActivePolicyTestContext.Allowed(new("", [], [], null));
            registry.Plan = new(true, [artifact.PlanItem], [], [], [], [], new('a', 64), ExecutionRuntimeFixture.Now.AddMinutes(5))
            {
                PackagePolicy = authority.PackagePolicy, ResolutionPolicy = new(authority.PackagePolicy, [], [], [], []),
            };
            registry.Artifacts = artifact.ContentByUrl;
            async Task<Request> Review(string operation)
            {
                var request = new Request(instance, operation, id, version);
                var denied = await Send(request, desktop: false);
                Assert.Equal("error", denied.State);
                Assert.Contains("Desktop", denied.Description);
                Assert.Null(denied.Ticket);
                var review = await Send(request, desktop: true);
                Assert.True(review.State == "review", review.Description);
                Assert.Contains(identity, review.Description);
                Assert.Contains("no sandbox", review.Description);
                Assert.Contains(SunderPackageFormat.NativeWorkerV1Capability, review.Description);
                Assert.DoesNotContain("Download and retain", review.Description);
                var confirm = new Request(instance, "confirm", Ticket: review.Ticket);
                await Assert.ThrowsAsync<RuntimeValidationException>(() => Send(confirm, desktop: false));
                return confirm;
            }
            var selection = await Review("install");
            Assert.Equal(0, registry.Downloads);
            Assert.Empty(await lifecycle.GetInstalledAsync(token));
            if (input is null)
            {
                Assert.Equal("done", (await Send(selection with { Operation = "discard" }, desktop: true)).State);
                return;
            }

            var installed = await Send(selection, desktop: true);
            Assert.True(installed.State == "done", $"{installed.Description} {log.LastException}");
            Assert.True(runtime.State.ActiveSession.LoadedPackageMap.ContainsKey(id), $"{installed.Description} {log.LastException}");
            Assert.Equal(2, registry.Downloads);
            Assert.Empty((await fixture.ManagementState.ReadAsync(token)).ManualInstalls);
            var record = Assert.Single(await fixture.InstalledPackages.ListAsync(token));
            Assert.Empty(record.ExecutionRuntimeBindings);
            Assert.Equal(identity, Assert.Single(record.CapabilityGrants).SourcePackageContentIdentity);
            var process = await CheckNativeWorkerAsync(fixture, identity, token);
            var disabled = await lifecycle.SetEnabledAsync(id, false, token);
            Assert.True(disabled.Success, disabled.Message);
            await CurrentRidRuntimeHostTestSupport.AssertProcessesStoppedAsync([process]);
            var enable = await Review("enable");
            Assert.False(Assert.Single(await lifecycle.GetInstalledAsync(token)).IsEnabled);
            var enabled = await Send(enable, desktop: true);
            Assert.True(enabled.State == "done", $"{enabled.Description} {log.LastException}");
            await RecoverNativeWorkerAsync(provider, token);
            process = await CheckNativeWorkerAsync(fixture, identity, token);
            var uninstall = await Send(new(instance, "uninstall", id, version), desktop: true);
            Assert.Equal("review", uninstall.State);
            var removed = await Send(new(instance, "confirm", Ticket: uninstall.Ticket), desktop: true);
            Assert.True(removed.State == "done", removed.Description);
            await CurrentRidRuntimeHostTestSupport.AssertProcessesStoppedAsync([process]);
            Assert.Empty(await lifecycle.GetInstalledAsync(token));

            var owners = provider.GetRequiredService<DevPackageOwnerLeaseService>();
            var ownerToken = Guid.NewGuid().ToString("N");
            var folder = new DevPackageOwnerFolder(source, false) { ApprovedNativeContentIdentity = identity };
            DevPackageOwnerMutationRequest Mutation(DevPackageOwnerFolder value)
                => new(fixture.Store.HostInstanceId, ownerToken, "start", 1, [value]);
            await Assert.ThrowsAsync<RuntimeValidationException>(() => owners.ReplaceAsync("cli", Mutation(folder with { Watch = true }), token));
            var missing = Mutation(folder with { ApprovedNativeContentIdentity = null });
            await Assert.ThrowsAsync<RuntimePackageValidationException>(() => owners.ReplaceAsync("cli", missing, token));
            Assert.Empty(runtime.State.ActiveSession.LoadedPackageMap);
            await owners.ReplaceAsync("cli", Mutation(folder), token);
            await Assert.ThrowsAsync<RuntimeConflictException>(() => owners.ReplaceAsync("cli", missing, token));
            await Assert.ThrowsAsync<RuntimeConflictException>(() => owners.ReplaceAsync("other", missing, token));
            process = await CheckNativeWorkerAsync(fixture, identity, token);
            await owners.ReleaseAsync("cli", new(fixture.Store.HostInstanceId, ownerToken), token);
            await CurrentRidRuntimeHostTestSupport.AssertProcessesStoppedAsync([process]);
            Assert.Empty(runtime.State.ActiveSession.LoadedPackageMap);
            Assert.Empty(Directory.GetFiles(fixture.Store.Layout.LeaseRootPath, "*.json"));
            Assert.Equal(0, (await fixture.Projections.CollectGarbageAsync(new HashSet<string>(), token)).ActiveLeaseCount);
            // The collector checks this against the exact generated archive.
            // Each language exercises this same declaration in a separate run.
            _output.WriteLine($"Sunder native template: {rid} {approvedArchive} {identity}");
        }
        finally { await ShutdownPackageLifecycleAsync(provider); }
    }

    private static async Task<int> CheckNativeWorkerAsync(ExecutionRuntimeFixture.ManagementFixture fixture,
        string identity, CancellationToken token)
    {
        var package = Assert.Single(fixture.Provider.GetRequiredService<PackageSessionState>().ActiveSession.LoadedPackageMap.Values);
        Assert.Null(package.ExecutionRuntimeBinding);
        var worker = Assert.IsType<ProcessRuntimeWorker>(package.Worker);
        var process = WorkerReleaseMetrics.GetProcess(worker);
        var leases = new ExecutionRuntimeLeaseRegistry(fixture.Store.Layout, fixture.Store.HostInstanceId, TimeProvider.System);
        var lease = Assert.Single(await leases.ReadLeasesUnderFenceAsync(token));
        Assert.True(lease.HasContainment && lease.IsAttached);
        Assert.Equal(package.RuntimeActivationId, lease.ActivationId);
        Assert.Equal(process.Id, lease.ProcessId);
        Assert.Equal(identity, lease.ContentIdentity);
        var root = PackageProjectionCache.GetRuntimeProjectionRoot(fixture.Paths.RootPath, lease.NativeProjectionKey!);
        Assert.Equal(root, lease.RuntimeRootPath);
        var entry = Path.Combine(root, NativeWorkerProfile.EntryPoint(PackageTargetSelection.GetCurrentRuntimeIdentifier()));
        Assert.Equal(Path.GetFullPath(entry), process.MainModule!.FileName);
        Assert.Equal(1, (await fixture.Projections.CollectGarbageAsync(new HashSet<string>(), token)).ActiveLeaseCount);
        var provider = Assert.Single(fixture.Provider.GetRequiredService<RuntimeRpcCatalog>().GetSnapshot().Providers);
        var registration = Assert.Single(package.RpcProviders.Values);
        Assert.Equal(package.Source.PackageId + ".greetings", provider.ContractId);
        var context = new SunderRpcInvocationContext(provider.PackageId, provider.PackageVersion, provider,
            DateTimeOffset.UtcNow.AddSeconds(15), 1, token);
        foreach (var name in new[] { "Sunder App", "Ada", "A & B: \"C\"", "Český  日本語", "🌻  Noor", "a\0b", string.Concat(Enumerable.Repeat("🌻", 256)) })
        {
            var reply = await registration.Handler.InvokeUnaryAsync(context, "greetings", "greet",
                JsonSerializer.SerializeToElement(new { name }), token);
            Assert.Equal($"Hello from {package.Source.Manifest!.Name}: {name}", reply.GetString());
        }
        return process.Id;
    }

    private static async Task RecoverNativeWorkerAsync(IServiceProvider provider, CancellationToken token)
    {
        var recovery = provider.GetRequiredService<RuntimePackageRecoveryCoordinator>();
        await recovery.StartAsync(token);
        try
        {
            var events = provider.GetRequiredService<RuntimeEventStreamService>();
            await using var changes = events.Subscribe(events.GetSnapshot().SequenceId);
            var session = provider.GetRequiredService<PackageSessionState>();
            var original = Assert.Single(session.ActiveSession.LoadedPackageMap.Values);
            WorkerReleaseMetrics.GetProcess(Assert.IsType<ProcessRuntimeWorker>(original.Worker)).Kill();
            await foreach (var item in changes.Reader.ReadAllAsync(token))
            {
                if (item.Kind != RuntimeEventKind.PackageRecoverySucceeded || !item.PackageIds.Contains(original.Source.PackageId)) continue;
                Assert.True(item.Success);
                var current = Assert.Single(session.ActiveSession.LoadedPackageMap.Values);
                Assert.NotEqual(original.RuntimeActivationId, current.RuntimeActivationId);
                return;
            }
            Assert.Fail("Worker recovery ended before publishing a new activation.");
        }
        finally { await recovery.StopAsync(CancellationToken.None); }
    }
}
