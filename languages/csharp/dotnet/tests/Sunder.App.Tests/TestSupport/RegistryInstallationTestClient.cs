using Sunder.App.Services;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;

namespace Sunder.App.Tests.TestSupport;

internal sealed class RegistryInstallationTestClient : RuntimeManagementTestClient, IRuntimeRegistryPackageClient, IRuntimeHandshakeClient
{
    public IReadOnlyList<string> Features { get; init; } = [];
    public Task<RuntimeHandshakeResponse> GetRuntimeHandshakeAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new RuntimeHandshakeResponse(RuntimeProtocol.Identity, 1, 1, 1, Guid.Empty, Features, new("Test Host", "1", "1")));
    public bool RuntimeReady { get; set; }
    public RuntimeExecutionRuntimeIdentity SelectedRuntime { get; set; } = Identity;
    public Func<RuntimeRegistryResolveInstallPlanResponse, RuntimeRegistryResolveInstallPlanResponse>? TransformPreview { get; set; }
    public string PackageVersion { get; set; } = "1.0.0";
    public string PackageHash { get; set; } = Hash;
    public IReadOnlyList<string> PackageIds { get; set; } = ["demo"];
    public IReadOnlyList<string> SkippedPackageIds { get; init; } = [];
    public IReadOnlyList<PackageCapabilityConsent> Consents { get; set; } = [new("demo", "1.0.0", Hash, ["docker.environment.v1"])];
    public List<RuntimeRegistryPackageRequest> Installs { get; } = [];
    public List<RuntimeRegistryPackageBatchRequest> Batches { get; } = [];
    public List<RuntimeRegistryUpdateRequest> Updates { get; } = [];
    public List<RuntimeRegistrySourceAdoptionRequest> Adoptions { get; } = [];
    public Func<Task>? BeforePackageApply { get; set; }
    public Func<RuntimeRegistryPackageChangeResult>? PackageApplyResult { get; set; }
    public int PreviewCount { get; private set; }

    public RegistryInstallationTestClient()
    {
        Inventory = [];
        PreviewPrerequisites = (_, _) => Task.FromResult(RuntimePreview());
        InstallHandler = (_, _) =>
        {
            RuntimeReady = true;
            Inventory = [Installed()];
            return Task.FromResult(new RuntimeExecutionRuntimeOperationResult(true, null, "Runtime installed", "install", Installed(), false));
        };
    }

    public RuntimePackageRuntimePrerequisitePlan RuntimePreview()
    {
        var result = Prerequisites(RuntimeReady);
        var requirement = result.Requirements[0] with
        {
            InstalledRuntime = RuntimeReady ? SelectedRuntime : null,
            Installation = RuntimeReady ? null : InstallPlan() with
            { Resolution = Resolution() with { Artifact = Resolution().Artifact with { Identity = SelectedRuntime } } },
        };
        return new(result.Success, result.Satisfied, result.ErrorCode, result.Message, result.SourceFingerprint, result.Rid, [requirement], []);
    }
    public RuntimeRegistryResolveInstallPlanResponse PackagePreview(bool queueReview = false, IReadOnlyList<string>? roots = null)
    {
        PreviewCount++;
        var result = new RuntimeRegistryResolveInstallPlanResponse(true, PackageIds.Select(id => new RuntimeRegistryPackageInstallPlanItem(id, null, PackageVersion, PackageHash,
            RegistryPackageActionKinds.PackageInstall, null, [], [],
            [new("shared", null, PackageHash, 42, "package.zip", PackageHash, PackageHash, PackageHash, 1)])).ToArray(),
            [], [], [], [], Consents, new string((char)('a' + PreviewCount % 6), 64), DateTimeOffset.UtcNow.AddMinutes(5))
        {
            RuntimePrerequisites = RuntimePreview(),
            QueueReview = queueReview ? new(PackageIds.Select(id => new RuntimeRegistryReviewedPackage(id, Origin,
                roots?.Contains(id) ?? true, true, PackageHash)).ToArray(), []) : null,
        };
        return TransformPreview?.Invoke(result) ?? result;
    }
    public Task<RuntimeRegistryResolveInstallPlanResponse> ResolveRegistryPackagePlanAsync(RuntimeRegistryPackageBatchRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(PackagePreview(request.IncludeQueueReview, request.Packages.Select(root => root.PackageId).ToArray()));
    public async Task<RuntimeRegistryPackageChangeResult> InstallRegistryPackageAsync(RuntimeRegistryPackageRequest request, CancellationToken cancellationToken = default)
    {
        if (BeforePackageApply is not null) await BeforePackageApply();
        Installs.Add(request);
        return PackageApplyResult?.Invoke() ?? Result();
    }
    public Task<RuntimeRegistryPackageChangeResult> ApplyRegistryPackagePlanAsync(RuntimeRegistryPackageBatchRequest request, CancellationToken cancellationToken = default)
    { Batches.Add(request); return Task.FromResult(Result()); }
    public Task<RuntimeRegistryPackageChangeResult> UpdateRegistryPackagesAsync(RuntimeRegistryUpdateRequest request, CancellationToken cancellationToken = default)
    {
        if (request.DryRun) return Task.FromResult(PreviewResult(request.IncludeQueueReview, request.PackageId is { } id ? [id] : request.ReviewedRoots));
        Updates.Add(request);
        return Task.FromResult(Result());
    }
    public Task<RuntimeRegistryPackageChangeResult> AdoptRegistryPackageSourceAsync(RuntimeRegistrySourceAdoptionRequest request, CancellationToken cancellationToken = default)
    {
        if (request.DryRun) return Task.FromResult(PreviewResult());
        Adoptions.Add(request);
        return Task.FromResult(Result());
    }
    public Task<RegistryPackageStarResponse> SetRegistryPackageStarAsync(RuntimeRegistryStarRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    private RuntimeRegistryPackageChangeResult PreviewResult(bool queueReview = false, IReadOnlyList<string>? roots = null)
    {
        var preview = PackagePreview(queueReview, roots);
        return new(true, RuntimeRegistryErrorCode.None, "Preview", false, false, preview.Warnings, [], [], preview.Items, preview.RequiredCapabilityConsents)
        { RuntimePrerequisites = preview.RuntimePrerequisites, PlanExpectations = [new(Origin, false, preview.ResolutionFingerprint)],
            SkippedPackageIds = SkippedPackageIds, QueueReview = preview.QueueReview };
    }
    private RuntimeRegistryPackageChangeResult Result()
        => new(true, RuntimeRegistryErrorCode.None, "Installed", true, false, [], [], PackageIds, []);
}
