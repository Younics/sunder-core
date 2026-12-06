using Sunder.App.Services;
using Sunder.App.Tests.TestSupport;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Abstractions;
using Xunit;

namespace Sunder.App.Tests;

public sealed partial class RegistryPackageInstallServiceTests
{
    private static readonly string[] QueuedFeatures = [RuntimeProtocolFeatures.ReviewedPackageUpdatesV1, RuntimeProtocolFeatures.QueuedPackageApprovalsV1];

    [Theory]
    [InlineData("approve", true)]
    [InlineData("approve", false)]
    [InlineData("decline", true)]
    [InlineData("cancel", true)]
    public async Task ChangedPlanShowsItsDeltaAndReleasesTheQueueWhileAwaitingReview(string decision, bool runtimeReady)
    {
        await using var queue = new BackgroundTaskQueueService(maxParallelism: 1);
        var client = new RegistryInstallationTestClient { Features = QueuedFeatures, RuntimeReady = runtimeReady, Consents = [] };
        var independent = new RegistryInstallationTestClient { Features = QueuedFeatures, RuntimeReady = true, PackageIds = ["other"], Consents = [] };
        var revised = new TaskCompletionSource<RegistryPackageChangePreflight>(TaskCreationOptions.RunContinuationsAsynchronously);
        var approve = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var service = new RegistryPackageInstallService((review, token) =>
        {
            if (review.ChangesSinceApproval.Count > 0)
            {
                revised.SetResult(review);
                return approve.Task.WaitAsync(token);
            }
            if (review.Plan.Items[0].PackageId == "demo")
            {
                client.PackageVersion = "1.1.0";
                client.SelectedRuntime = client.SelectedRuntime with { VendorVersion = "10.0.2" };
                client.Consents = [new("demo", "1.1.0", RuntimeManagementTestClient.Hash, ["docker.environment.v1"])];
                client.TransformPreview = plan => plan with { QueueReview = plan.QueueReview! with { Impacts =
                    [new("pinned.consumer", "demo: disable pinned.consumer 1.0.0.", new('b', 64))] } };
            }
            return Task.FromResult(true);
        }, queue);

        var first = service.InstallPackageAsync("demo", null, "latest", false, false, new Registry(), client, cancellationToken: timeout.Token);
        var nextReview = await revised.Task.WaitAsync(timeout.Token);
        Assert.Contains(nextReview.ChangesSinceApproval, line => line.Contains("1.0.0") && line.Contains("1.1.0"));
        Assert.Contains(nextReview.ChangesSinceApproval, line => line.Contains("docker.environment.v1"));
        Assert.Contains(nextReview.ChangesSinceApproval, line => line.Contains("10.0.2"));
        Assert.Contains(nextReview.ChangesSinceApproval, line => line.Contains("disable pinned.consumer"));
        Assert.Empty(client.Installs);
        Assert.True((await service.InstallPackageAsync("other", "1.0.0", null, false, false, new Registry(), independent,
            cancellationToken: timeout.Token).WaitAsync(timeout.Token)).Success);
        if (decision == "cancel") service.CancelQueuedReviews();
        else approve.SetResult(decision == "approve");
        var result = await first.WaitAsync(timeout.Token);
        Assert.Equal(decision == "approve", result.Success);
        Assert.DoesNotContain(queue.ListTasks(), task => task.State == BackgroundTaskState.Failed);
        if (result.Success) Assert.Equal(client.Consents, Assert.Single(client.Installs).CapabilityConsents);
        else Assert.Empty(client.Installs);
    }

    [Theory]
    [InlineData("files")]
    [InlineData("checksum")]
    [InlineData("policy")]
    public async Task VerificationAndPolicyFailuresCannotBeApproved(string failure)
    {
        var client = new RegistryInstallationTestClient { Features = QueuedFeatures, RuntimeReady = true };
        var prompts = 0;
        using var service = new RegistryPackageInstallService((_, _) =>
        {
            prompts++;
            client.TransformPreview = plan => failure switch
            {
                "policy" => plan with { Success = false, Errors = ["package.security-blocked"] },
                "files" => plan with { QueueReview = plan.QueueReview! with
                    { Packages = [plan.QueueReview.Packages[0] with { AcquisitionFingerprint = new('f', 64) }] } },
                _ => plan,
            };
            if (failure == "checksum") client.SelectedRuntime = client.SelectedRuntime with { VendorChecksumDigest = new('c', 128) };
            return Task.FromResult(true);
        });
        var result = await service.InstallPackageAsync("demo", "1.0.0", null, false, false, new Registry(), client);
        Assert.False(result.Success);
        Assert.Contains(failure == "policy" ? "security-blocked" : failure, result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, prompts);
        Assert.Empty(client.Installs);
    }

    [Theory]
    [InlineData(RuntimeRegistryErrorCode.StalePlan, 2)]
    [InlineData(RuntimeRegistryErrorCode.ArtifactVerificationFailed, 1)]
    [InlineData(RuntimeRegistryErrorCode.RegistryUnavailable, 1)]
    public async Task OnlyRejectedStaleApplyMayRetryWithAnotherFreshExecutionPlan(RuntimeRegistryErrorCode error, int attempts)
    {
        var client = new RegistryInstallationTestClient { Features = QueuedFeatures, RuntimeReady = true };
        var confirmations = 0;
        client.PackageApplyResult = () => client.Installs.Count == 1
            ? new(false, error, "Rejected", false, false, [], ["Rejected"], [], [])
            : new(true, RuntimeRegistryErrorCode.None, "Installed", true, false, [], [], ["demo"], []);
        using var service = new RegistryPackageInstallService((_, _) => { confirmations++; return Task.FromResult(true); });
        var result = await service.InstallPackageAsync("demo", "1.0.0", null, false, false, new Registry(), client);
        Assert.Equal(attempts == 2, result.Success);
        Assert.Equal(1, confirmations);
        Assert.Equal(attempts, client.Installs.Select(request => request.ExpectedResolutionFingerprint).Distinct().Count());
    }
}
