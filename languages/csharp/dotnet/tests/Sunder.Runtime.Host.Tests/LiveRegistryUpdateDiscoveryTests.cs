using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Core.TestSupport;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.Host.TestSupport;
using Sunder.Runtime.LocalState;
using Xunit;

namespace Sunder.Runtime.Host.Tests;

public sealed class LiveRegistryUpdateDiscoveryTests
{
    [ExternalArtifactFact("SUNDER_REQUIRE_REGISTRY_UPDATE_REVIEW", "SUNDER_REGISTRY_UPDATE_INVENTORY", "SUNDER_REGISTRY_UPDATE_PHASE")]
    [Trait("Category", "ExternalArtifact")]
    public async Task DiscoveryAndReviewUseIndependentBulkAndAuthorityRequests()
    {
        var file = Environment.GetEnvironmentVariable("SUNDER_REGISTRY_UPDATE_INVENTORY")!;
        var phase = Environment.GetEnvironmentVariable("SUNDER_REGISTRY_UPDATE_PHASE")!;
        Assert.Contains(phase, new[] { "review", "offline", "rate-limit" });
        var input = JsonSerializer.Deserialize<Input>(await File.ReadAllBytesAsync(file), RegistryActivePolicyClient.Json)!;
        Assert.Equal("https", input.Origin.Scheme);
        Assert.Equal("localhost", input.Origin.Host);
        using var temporary = TemporaryDirectoryScope.Create("registry-update-review");
        RuntimeLocalState.EnsureInitialized(temporary.RootPath);
        var paths = new RuntimePackagePaths(temporary.RootPath);
        var store = new InstalledPackageStore(paths);
        var packages = input.Packages.Select(package =>
        {
            var path = paths.GetInstalledPackagePath(package.PackageId, "1.0.0");
            ZipFile.ExtractToDirectory(package.Archive, path);
            return CanonicalPackageTestBuilder.CreateInstalledRecord(path, package.PackageId, "1.0.0") with
            {
                Provenance = new(InstalledPackageSourceKind.Registry,
                    package.Pinned ? InstalledPackageVersionPolicy.ExplicitVersion : InstalledPackageVersionPolicy.FollowTag,
                    input.Origin.AbsoluteUri, package.PackageId, RequestedVersion: package.Pinned ? "1.0.0" : null,
                    RequestedTag: package.Pinned ? null : "latest", VersionRange: package.Pinned ? null : ">=1.0.0 <2.0.0", SourceIdentity: package.PackageContentIdentity),
            };
        }).ToArray();
        await store.WriteAsync(packages);
        var before = await File.ReadAllBytesAsync(paths.StateFilePath);
        var calls = new List<string>();
        var services = new ServiceCollection();
        services.AddRuntimeHostServices(paths, new RuntimeBearerTokenValidator("update-test"));
        services.AddHttpClient("registry").ConfigurePrimaryHttpMessageHandler(() => new Requests(input, calls));
        var retryClock = new ManualTimeProvider();
        if (phase == "rate-limit")
            services.AddSingleton(provider => ActivatorUtilities.CreateInstance<RegistryPackagePlanResolver>(provider, retryClock));
        await using var provider = services.BuildServiceProvider();
        var changes = provider.GetRequiredService<RegistryPackageChangeOrchestrator>();
        var request = new RuntimeRegistryUpdateRequest(DryRun: true) { ReviewDependents = true };
        if (phase == "rate-limit")
        {
            using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient("registry");
            await ExhaustPlanningQuotaAsync(http, input.Origin);
            calls.Clear();
            var preview = changes.UpdateAsync(request, default);
            await WaitForRetry();
            retryClock.Advance(TimeSpan.FromMinutes(1));
            var rejection = await preview.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(RuntimeRegistryErrorCode.RegistryUnavailable, rejection.ErrorCode);
            Assert.Contains("Retry after 60 seconds", rejection.Message);
            Assert.Equal([RegistryApiRoutes.PackageDiscoverUpdates, RegistryApiRoutes.PackageDiscoverUpdates], calls);

            using var stop = new CancellationTokenSource();
            var pending = changes.UpdateAsync(request, stop.Token);
            await WaitForRetry();
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(3, calls.Count);
            Assert.Equal(before, await File.ReadAllBytesAsync(paths.StateFilePath));
            return;
        }
        if (phase == "offline")
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var failure = await changes.UpdateAsync(request, default);
                Assert.False(failure.Success);
                Assert.Equal(RuntimeRegistryErrorCode.RegistryUnavailable, failure.ErrorCode);
            }
            Assert.Equal([RegistryApiRoutes.PackageDiscoverUpdates, RegistryApiRoutes.PackageDiscoverUpdates], calls);
            Assert.Equal(before, await File.ReadAllBytesAsync(paths.StateFilePath));
            return;
        }
        var discovery = await changes.UpdateAsync(request with { DiscoverUpdates = true }, default);
        var observations = Assert.IsAssignableFrom<IReadOnlyList<RuntimePackageUpdateObservation>>(discovery.UpdateObservations);
        Assert.Equal(12, observations.Count);
        Assert.All(observations, item => Assert.True(item.AvailableVersion == "1.1.0", $"{item.PackageId}: {item.Reason}"));
        var followers = input.Packages.Where(package => !package.Pinned).Select(package => package.PackageId).ToArray();
        Assert.Equal(3, followers.Length);
        Assert.Equal(followers, observations.Where(item => item.BulkEligible).Select(item => item.PackageId));
        Assert.Equal([RegistryApiRoutes.PackageDiscoverUpdates], calls);
        calls.Clear();
        var review = await changes.UpdateAsync(request, default);
        Assert.True(review.Success, review.Message);
        Assert.Equal(followers, review.PlanItems.Select(item => item.PackageId));
        Assert.Equal([RegistryApiRoutes.PackageDiscoverUpdates, RegistryApiRoutes.PackageResolvePackageChanges, RegistryApiRoutes.PolicySynchronization], calls);
        var expected = Assert.Single(review.PlanExpectations);
        Assert.True(PackageSensitiveCapabilityPolicy.IsSha256(expected.ExpectedResolutionFingerprint));
        Assert.Equal(before, await File.ReadAllBytesAsync(paths.StateFilePath));

        Task WaitForRetry() => Eventually.ObserveAsync(_ => ValueTask.FromResult(retryClock.PendingTimerCount), count => count == 1, TimeSpan.FromSeconds(10));
    }

    private static async Task ExhaustPlanningQuotaAsync(HttpClient http, Uri origin)
    {
        var endpoint = new Uri(origin, RegistryApiRoutes.PackageDiscoverUpdates);
        for (var i = 0; i < 120; i++)
        {
            using var response = await http.PostAsJsonAsync(endpoint, new { });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        using var rejected = await http.PostAsJsonAsync(endpoint, new { });
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(60), rejected.Headers.RetryAfter?.Delta);
    }

    private sealed record Input(Uri Origin, string CertificateSha256, IReadOnlyList<Package> Packages);
    private sealed record Package(string PackageId, string Archive, string PackageContentIdentity, bool Pinned);

    private sealed class Requests(Input input, List<string> calls) : DelegatingHandler(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        ServerCertificateCustomValidationCallback = (_, certificate, _, errors) => certificate is not null
            && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0
            && Convert.ToHexStringLower(certificate.GetCertHash(HashAlgorithmName.SHA256)) == input.CertificateSha256,
    })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(input.Origin.Authority, request.RequestUri!.Authority);
            Assert.Equal(HttpMethod.Post, request.Method);
            calls.Add(request.RequestUri.AbsolutePath);
            return base.SendAsync(request, token);
        }
    }
}
