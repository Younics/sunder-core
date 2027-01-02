using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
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
    public async Task CompanionStacks_UsesOnlyTheReviewedRevisionAndRequiresBothGrantsForPackageChanges()
    {
        const string address = "https://registry.example/";
        const string id = "shared.notes";
        const string package = "test.notes";
        HttpMessageHandler? handler = null;
        await using var fixture = await ExecutionRuntimeFixture.ManagementFixture.CreateAsync(configure: services =>
        {
            services.AddSingleton<IExecutionRuntimeLaunchResolver>(TestExecutionRuntimeLaunchResolver.Instance);
            services.AddSingleton(new CompanionMarketplaceOrigin(address));
            services.AddHttpClient("companion-marketplace").ConfigurePrimaryHttpMessageHandler(() => handler!);
        });
        var provider = fixture.Provider;
        try
        {
            var path = Path.Combine(fixture.Paths.RootPath, "review.sunderstack");
            await SunderStackArchiveWriter.WriteAsync(new SunderStackManifest
            {
                SchemaVersion = 1, MinReaderVersion = 1, StackId = id, Name = "Shared notes",
                CreatedAtUtc = ExecutionRuntimeFixture.Now, UpdatedAtUtc = ExecutionRuntimeFixture.Now,
                Packages = [new() { PackageId = package, Required = true, InstallTag = "latest" }],
            }, path, new Dictionary<string, string>());
            var bytes = await File.ReadAllBytesAsync(path);
            var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var revision = new RegistryStackRevisionIdentity(id, 2, digest);
            var policy = new RegistryStackPolicySnapshot(id, "owner", revision, "Listed", null, new(1, new('a', 64)));
            var details = new RegistryStackDetails(id, "Shared notes", null, [], [], [],
                new(digest, bytes.Length, "https://other.example/untrusted"), default, default) { Policy = policy };
            var downloads = 0;
            var content = bytes;
            handler = new DelegateHandler(request =>
            {
                Assert.Equal("registry.example", request.RequestUri!.Host);
                Assert.Null(request.Headers.Authorization);
                if (request.RequestUri.AbsolutePath == RegistryApiRoutes.Stack(id))
                    return new(HttpStatusCode.OK) { RequestMessage = request, Content = JsonContent.Create(details) };
                Assert.Equal(RegistryApiRoutes.StackRevisionDownload(id, 2), request.RequestUri.AbsolutePath);
                downloads++;
                return new(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent(content) };
            });
            var artifact = await CreateRegistryArtifactAsync(fixture.Paths.RootPath, "stack-package", address, package, null,
                "1.0.0", SunderPackageFormat.SupportedRuntimeIdentifiers,
                [SunderSdkCapabilities.CoreV1, SunderSdkCapabilities.DockerEnvironmentV1,
                    SunderSdkCapabilities.RpcV1, SunderWorkerProtocol.V2Capability]);
            var registry = provider.GetRequiredService<ExecutionRuntimeFixture.PackagePolicyHandler>();
            var authority = ActivePolicyTestContext.Allowed(new("", [], [], null));
            registry.Plan = new(true, [artifact.PlanItem], [], [], [], [], new('a', 64), ExecutionRuntimeFixture.Now.AddMinutes(5))
            {
                PackagePolicy = authority.PackagePolicy,
                ResolutionPolicy = new(authority.PackagePolicy, [], [], [], []),
            };
            registry.Artifacts = artifact.ContentByUrl;
            var lifecycle = provider.GetRequiredService<InstalledPackageLifecycleService>();
            await lifecycle.InitializeAsync();
            provider.GetRequiredService<RuntimeSessionOwner>().MarkReady();
            var management = provider.GetRequiredService<CompanionManagement>();
            var local = provider.GetRequiredService<StackLibraryOperations>();
            var instance = lifecycle.Stamp.RuntimeInstanceId;
            var channel = Guid.NewGuid();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            async Task<Result> Send(string operation, Result? from = null, bool packages = false, bool desktop = false)
            {
                var request = new Request(instance, operation, from is null ? id : null, Ticket: from?.Ticket);
                while (true)
                {
                    var result = await management.ExchangeAsync(new(channel, packages, request) { ManageStacks = true }, timeout.Token, desktop);
                    if (result.State != "working") return result;
                    request = new(instance, "stack-status", Ticket: result.Ticket);
                }
            }
            var review = await Send("stack-save");
            Assert.Equal("review", review.State);
            Assert.Contains(digest, review.Description);
            details = details with { Policy = policy with { CurrentRevision = revision with { Revision = 3 } } };
            Assert.Equal("error", (await Send("stack-confirm", review)).State);
            details = details with { Policy = policy with { Visibility = "SecurityBlocked" } };
            Assert.Equal("error", (await Send("stack-save")).State);
            Assert.Equal(0, downloads);
            details = details with { Policy = policy };
            content = bytes.ToArray();
            content[^1] ^= 1;
            Assert.Equal("error", (await Send("stack-confirm", await Send("stack-save"))).State);
            content = bytes[..^1];
            Assert.Equal("error", (await Send("stack-confirm", await Send("stack-save"))).State);
            Assert.Empty((await local.ListAsync(default)).Items);
            content = bytes;
            Assert.Equal("done", (await Send("stack-confirm", await Send("stack-save"))).State);
            Assert.Equal(3, downloads);
            var saved = Assert.Single((await local.ListAsync(default)).Items);
            Assert.Equal(2, saved.MarketplaceRevision);
            Assert.Equal(digest, saved.Sha256);
            Assert.Empty(await lifecycle.GetInstalledAsync());
            await Assert.ThrowsAsync<RuntimeValidationException>(() => Send("stack-packages"));
            // Both paired management grants still leave standalone execution to the local Desktop.
            var source = PortableTestPackage.Standalone(Path.Combine(fixture.Root, "standalone"), package, "1.1.0",
                PackageTargetSelection.GetCurrentRuntimeIdentifier());
            var validation = await SunderPackageArchiveInspector.InspectDevelopmentAsync(source);
            Assert.True(validation.Success, string.Join("; ", validation.Errors));
            var native = await RegistryArtifactFixture.FromSourceAsync(fixture.Root, source, validation, "native", address, new('c', 64));
            var original = registry.Plan;
            registry.Plan = original with { Items = [native.PlanItem], ResolutionFingerprint = new('b', 64) };
            var denied = await Send("stack-packages", packages: true);
            Assert.Equal("error", denied.State);
            Assert.Contains("Desktop", denied.Description);
            Assert.Null(denied.Ticket);
            var localReview = await Send("stack-packages", packages: true, desktop: true);
            Assert.Equal("review", localReview.State);
            Assert.Contains(validation.SourceContentIdentity!, localReview.Description);
            await Assert.ThrowsAsync<RuntimeValidationException>(() => Send("stack-confirm", localReview, packages: true));
            Assert.Equal("done", (await Send("stack-discard", localReview, packages: true, desktop: true)).State);
            registry.Plan = original;
            var install = await Send("stack-packages", packages: true);
            Assert.True(install.State == "review", install.Description);
            Assert.Contains(SunderSdkCapabilities.DockerEnvironmentV1, install.Description);
            Assert.Contains("Download and retain", install.Description);
            await Assert.ThrowsAsync<RuntimeValidationException>(() => Send("stack-confirm", install));
            Assert.Equal(0, registry.Downloads);
            Assert.Equal("done", (await Send("stack-confirm", install, packages: true)).State);
            Assert.Equal(package, Assert.Single(await lifecycle.GetInstalledAsync()).PackageId);
            await Assert.ThrowsAsync<RuntimeValidationException>(() => Send("stack-confirm", install, packages: true));
        }
        finally { await ShutdownPackageLifecycleAsync(provider); }
    }
}
