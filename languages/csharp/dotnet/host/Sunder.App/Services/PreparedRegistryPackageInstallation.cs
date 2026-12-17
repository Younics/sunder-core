using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Abstractions;

namespace Sunder.App.Services;

internal sealed record RegistryInstallationPreview(
    RuntimeRegistryResolveInstallPlanResponse Plan,
    RuntimePackageRuntimePrerequisitePlan Runtimes,
    IReadOnlyList<RuntimeRegistryPackagePlanExpectation> ExpectedPlans)
{
    public RuntimeRegistryResolveInstallPlanResponse? ConfirmationPlan { get; init; }
    public Guid ProgressId { get; init; }
}

internal sealed class RegistryReviewRequiredException(RegistryInstallationPreview current, IReadOnlyList<string> changes)
    : Exception("Package review required: " + string.Join(" ", changes))
{
    public RegistryInstallationPreview Current { get; } = current;
    public IReadOnlyList<string> Changes { get; } = changes;
}

internal sealed class PreparedRegistryPackageInstallation(
    IRuntimeRegistryPackageClient client,
    RegistryInstallationPreview approved,
    Func<RegistryInstallationPreview?, CancellationToken, Task<RegistryInstallationPreview>> preview,
    Func<RegistryInstallationPreview, RuntimePackageRuntimePrerequisiteExpectation, CancellationToken, Task<RuntimeRegistryPackageChangeResult>> apply,
    IReadOnlySet<string>? requestedPackages = null, bool requireReviewedPlan = false,
    Action<RegistryInstallationPreview>? validateSelection = null,
    RuntimeEventSubscriptionService? events = null)
{
    private readonly PackageInstallationApproval _runtimes = new(approved.Runtimes);
    public bool NeedsRuntimeInstallation => _runtimes.NeedsRuntimeInstallation;
    public IReadOnlyList<string> PackageIds => approved.Plan.Items.Where(item => item.ActionKind != RegistryPackageActionKinds.Keep)
        .Select(item => item.PackageId).Distinct(StringComparer.Ordinal).ToArray();

    public PreparedRegistryPackageInstallation WithApproval(RegistryInstallationPreview reviewed)
        => new(client, reviewed, preview, apply, requestedPackages, requireReviewedPlan, validateSelection, events);

    private async Task<RegistryInstallationPreview> RefreshAsync(CancellationToken token)
    {
        var current = await preview(approved, token).ConfigureAwait(false);
        validateSelection?.Invoke(current);
        if (approved.Plan.QueueReview is not null)
        {
            RegistryPackageInstallService.ValidateRuntimePreview(current.Runtimes);
            var changes = QueuedRegistryApproval.Changes(approved, current);
            if (changes.Count != 0) throw new RegistryReviewRequiredException(current, changes);
            if (current.Runtimes.SourceFingerprint != approved.Runtimes.SourceFingerprint)
                throw new InvalidDataException("The Host could not verify the same package acquisition, grants and runtime bindings for "
                    + string.Join(", ", current.Plan.Items.Select(item => item.PackageId)) + ".");
            _runtimes.Validate(current.Runtimes);
            return current;
        }
        // The Host source fingerprint covers even a Keep item's verified acquisition, grants
        // and manifest. Runtime semantics also pin each exact bound or prospective runtime.
        _runtimes.Validate(current.Runtimes);
        if (requireReviewedPlan && !approved.ExpectedPlans.ToHashSet().SetEquals(current.ExpectedPlans))
            throw PackageInstallationApproval.Changed();
        if (!approved.ExpectedPlans.Select(item => (item.RegistryOrigin, item.IncludePrerelease)).OrderBy(item => item.RegistryOrigin, StringComparer.Ordinal).ThenBy(item => item.IncludePrerelease)
                 .SequenceEqual(current.ExpectedPlans.Select(item => (item.RegistryOrigin, item.IncludePrerelease)).OrderBy(item => item.RegistryOrigin, StringComparer.Ordinal).ThenBy(item => item.IncludePrerelease)))
            throw PackageInstallationApproval.Changed();
        PackageInstallationApproval.ValidatePackageChanges(approved.Plan, current.Plan, requestedPackages);
        return current;
    }

    public Task InstallRuntimesAsync(BackgroundTaskContext context)
        => _runtimes.InstallRuntimesAsync(client, async token => (await RefreshAsync(token).ConfigureAwait(false)).Runtimes, context);

    public async Task<RuntimeRegistryPackageChangeResult> ApplyAsync(BackgroundTaskContext context)
    {
        context.ReportIndeterminate("Rechecking the approved package changes…");
        for (var attempt = 0; ; attempt++)
        {
            var current = await RefreshAsync(context.CancellationToken).ConfigureAwait(false);
            _runtimes.Validate(current.Runtimes, requireReady: true);
            context.ReportIndeterminate(current.Plan.Items.Any(item => item.ActionKind != RegistryPackageActionKinds.Keep)
                ? "Applying the approved package changes…" : "Checking installed packages…");
            var result = await ApplyWithProgressAsync(current, context).ConfigureAwait(false);
            if (result.Success) return result;
            // Only an explicit pre-commit rejection can be retried, never an uncertain delivery.
            if (attempt != 0 || approved.Plan.QueueReview is null || result.ErrorCode != RuntimeRegistryErrorCode.StalePlan
                || result.RuntimeSessionApplied || result.RequiresAppRestart || result.CommittedStamp is not null || result.ImpactedPackageIds.Count != 0)
                throw new InvalidOperationException(result.Errors.FirstOrDefault() ?? result.Message);
        }
    }

    private async Task<RuntimeRegistryPackageChangeResult> ApplyWithProgressAsync(
        RegistryInstallationPreview current, BackgroundTaskContext context)
    {
        var id = events is null ? Guid.Empty : Guid.NewGuid();
        void Report(RuntimePackageDownloadProgress progress)
        {
            if (progress.ProgressId != id || progress.TotalBytes <= 0) return;
            if (progress.PreparedPackages == progress.TotalPackages)
                context.ReportIndeterminate($"Installing {progress.TotalPackages} package(s)…");
            else
                context.ReportProgress(Math.Clamp(100d * progress.ReceivedBytes / progress.TotalBytes, 0, 100),
                    $"Downloaded {progress.ReceivedBytes / 1e6:F1} of {progress.TotalBytes / 1e6:F1} MB · "
                    + $"{progress.PreparedPackages} of {progress.TotalPackages} packages ready");
        }
        if (events is not null) events.DownloadProgress += Report;
        try
        {
            return await apply(current with { ProgressId = id }, new(current.Runtimes.SourceFingerprint, current.Runtimes.Rid),
                context.CancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (events is not null) events.DownloadProgress -= Report;
        }
    }
}
