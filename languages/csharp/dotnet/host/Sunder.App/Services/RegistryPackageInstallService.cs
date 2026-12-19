using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Abstractions;

namespace Sunder.App.Services;

public sealed record RegistryPackageInstallExecutionResult(bool Success, string Message, bool RuntimeSessionApplied,
    bool RequiresAppRestart, IReadOnlyList<string> Warnings, IReadOnlyList<string> Errors,
    IReadOnlyList<string> ImpactedPackageIds, IReadOnlyList<RuntimeRegistryPackageInstallPlanItem> PlanItems)
{
    public bool AppShellApplied { get; init; }
    public RuntimePackageStamp? CommittedStamp { get; init; }
    public IReadOnlyList<RuntimeRegistryPackageInstallPlanConflict> Conflicts { get; init; } = [];
    public IReadOnlyList<PackageCapabilityConsent> RequiredCapabilityConsents { get; init; } = [];
    public static RegistryPackageInstallExecutionResult Empty(string message) => new(true, message, true, false, [], [], [], []);
    public static RegistryPackageInstallExecutionResult Failed(string message, IReadOnlyList<string>? errors = null,
        IReadOnlyList<string>? warnings = null, IReadOnlyList<RuntimeRegistryPackageInstallPlanItem>? planItems = null)
        => new(false, message, false, false, warnings ?? [], errors ?? [message], [], planItems ?? []);
}

public sealed record RegistryPackageInstallProgress(string StatusText, double? ProgressPercent);

/// <summary>Preview and combined consent happen before either SDK queue job is submitted.</summary>
public sealed partial class RegistryPackageInstallService : IDisposable
{
    private readonly Func<RegistryPackageChangePreflight, CancellationToken, Task<bool>>? _confirmation;
    private readonly BackgroundTaskQueueService _queue;
    private readonly bool _ownsQueue;
    private readonly Func<Exception, Task>? _notifyFailure;
    private readonly RuntimeEventSubscriptionService? _events;

    internal Func<Func<CancellationToken, Task<RegistryPackageChangePreflight>>, CancellationToken, Task<bool>>? UpdateAllConfirmation
    {
        private get;
        init;
    }

    public RegistryPackageInstallService(
        Func<RegistryPackageChangePreflight, CancellationToken, Task<bool>>? confirmationPrompt = null,
        BackgroundTaskQueueService? backgroundTasks = null,
        Func<Exception, Task>? notifyFailure = null,
        RuntimeEventSubscriptionService? events = null)
    {
        _events = events;
        _confirmation = confirmationPrompt;
        _ownsQueue = backgroundTasks is null;
        _queue = backgroundTasks ?? new BackgroundTaskQueueService();
        _notifyFailure = notifyFailure;
    }

    public void Dispose()
    {
        CancelQueuedReviews(dispose: true);
        if (_ownsQueue) _queue.Dispose();
    }

    internal async Task<PreparedRegistryPackageInstallation?> PreparePackageAsync(string packageId, string? version, string? tag,
        bool allowDowngrade, bool reinstall, IRegistryClient registry, IRuntimeRegistryPackageClient client, CancellationToken token,
        string? displayedVersion = null, InstalledPackageDescriptor? current = null)
    {
        var selectedTag = version is null ? tag ?? "latest" : null;
        var keepRange = selectedTag is not null && selectedTag == current?.Provenance.RequestedTag;
        var change = new RuntimeRegistryPackageChangeRequest(packageId, version, [], selectedTag, keepRange ? current?.Provenance.VersionRange : null);
        var features = await ReviewFeaturesAsync(client, token).ConfigureAwait(false);
        var batch = new RuntimeRegistryPackageBatchRequest(registry.RegistryUrl.AbsoluteUri, [change],
            IncludePrerelease: current?.Provenance.IncludePrerelease == true, AllowDowngrade: allowDowngrade, Reinstall: reinstall)
        { ReviewDependents = features.Queued || displayedVersion is not null && features.Reviewed, IncludeQueueReview = features.Queued };
        void ValidateDisplayed(RegistryInstallationPreview preview)
        {
            if (displayedVersion is not null && !preview.Plan.Items.Any(item => item.PackageId == packageId
                && item.Version == displayedVersion && item.CurrentVersion == current?.Version))
                throw new InvalidOperationException($"The Marketplace selection for {packageId} {displayedVersion} has changed. Refresh and review it again.");
            if (!batch.ReviewDependents && displayedVersion is not null && !reinstall && preview.Plan.Items.Any(item =>
                    item.PackageId == packageId && item.Version == item.CurrentVersion && item.ActionKind != RegistryPackageActionKinds.Keep))
                throw new InvalidOperationException("Update the Runtime Host to change tracking without reinstalling this package.");
        }
        return await PrepareAsync(client, (_, cancellation) => PreviewBatchAsync(client, batch, cancellation),
            (preview, ready, cancellation) => client.InstallRegistryPackageAsync(new(batch.RegistryOrigin, packageId, version,
                selectedTag, VersionRange: change.VersionRange, IncludePrerelease: batch.IncludePrerelease, AllowDowngrade: allowDowngrade, Reinstall: reinstall,
                CapabilityConsents: preview.Plan.RequiredCapabilityConsents, ExpectedResolutionFingerprint: preview.Plan.ResolutionFingerprint)
              { ProgressId = preview.ProgressId, RuntimePrerequisiteExpectation = ready, ReviewDependents = batch.ReviewDependents }, cancellation), token,
              reinstall ? null : new HashSet<string>(StringComparer.Ordinal) { packageId }, batch.ReviewDependents, ValidateDisplayed, features.Queued);
    }

    internal async Task<PreparedRegistryPackageInstallation?> PrepareBatchAsync(IReadOnlyList<SunderStackPackageRequirement> packages,
        IRegistryClient registry, IRuntimeRegistryPackageClient client, CancellationToken token, string? expectedResolutionFingerprint = null)
    {
        // A Stack may already carry its own exact, externally reviewed plan token.
        var queued = expectedResolutionFingerprint is null && (await ReviewFeaturesAsync(client, token).ConfigureAwait(false)).Queued;
        var request = Batch(packages, registry.RegistryUrl) with { ReviewDependents = queued, IncludeQueueReview = queued };
        return await PrepareAsync(client, async (_, cancellation) =>
        {
            var preview = await PreviewBatchAsync(client, request, cancellation).ConfigureAwait(false);
            if (expectedResolutionFingerprint is not null && preview.Plan.ResolutionFingerprint != expectedResolutionFingerprint)
                throw new InvalidOperationException("The Stack package plan changed. Refresh and review it before installation.");
            return preview;
        },
             (preview, ready, cancellation) => client.ApplyRegistryPackagePlanAsync(request with
             {
                 ProgressId = preview.ProgressId,
                 CapabilityConsents = preview.Plan.RequiredCapabilityConsents,
                ExpectedResolutionFingerprint = preview.Plan.ResolutionFingerprint,
                RuntimePrerequisiteExpectation = ready,
             }, cancellation), token, request.Packages.Select(change => change.PackageId).ToHashSet(StringComparer.Ordinal), queued, expectQueueReview: queued);
    }

    internal async Task<PreparedRegistryPackageInstallation?> PrepareUpdateAsync(string? packageId, IRuntimeRegistryPackageClient client, CancellationToken token,
        string? selectedVersion = null)
    {
        if (packageId is not null || UpdateAllConfirmation is null)
        {
            var review = await ReadUpdateReviewAsync(packageId, client, token, selectedVersion).ConfigureAwait(false);
            return await ConfirmAsync(review, token).ConfigureAwait(false);
        }

        InstallationReview? loaded = null;
        if (!await UpdateAllConfirmation(LoadReviewAsync, token).WaitAsync(token).ConfigureAwait(false)) return null;
        token.ThrowIfCancellationRequested();
        return loaded?.Installation ?? throw new InvalidOperationException("The update plan must be loaded before it can be approved.");

        async Task<RegistryPackageChangePreflight> LoadReviewAsync(CancellationToken cancellationToken)
        {
            loaded = await ReadUpdateReviewAsync(null, client, cancellationToken, selectedVersion).ConfigureAwait(false);
            return loaded.Preflight;
        }
    }

    private async Task<InstallationReview> ReadUpdateReviewAsync(string? packageId, IRuntimeRegistryPackageClient client,
        CancellationToken token, string? selectedVersion)
    {
        // Keep one backend update transaction, including multi-origin/package batches.
        var features = await ReviewFeaturesAsync(client, token).ConfigureAwait(false);
        var request = new RuntimeRegistryUpdateRequest(PackageId: packageId, DryRun: true)
        { ReviewDependents = features.Reviewed, IncludeQueueReview = features.Queued };
        RuntimeRegistryUpdateRequest SelectReviewedRoots(RegistryInstallationPreview? review) =>
            !features.Queued || packageId is not null || review is null ? request : request with
            {
                ReviewedRoots = review.Plan.QueueReview!.Packages.Where(item => item.Requested).Select(item => item.PackageId).ToArray(),
            };
        return await ReadReviewAsync(client, async (approved, cancellation) =>
        {
            var result = await client.UpdateRegistryPackagesAsync(SelectReviewedRoots(approved), cancellation).ConfigureAwait(false);
            RequireSuccessfulPreview(result);
            var plan = FromPreview(result);
            var runtimes = result.RuntimePrerequisites
                ?? throw new InvalidOperationException("The update preview did not include runtime readiness. Refresh the installation preview.");
            ValidateExpectations(result.PlanExpectations, plan.Items.Count != 0);
            var preview = new RegistryInstallationPreview(plan, runtimes, result.PlanExpectations);
            if (packageId is not null) return preview;
            return preview with
            {
                ConfirmationPlan = plan with
                {
                    Items = plan.Items.Where(item => item.ActionKind != RegistryPackageActionKinds.Keep).ToArray(),
                    Warnings = request.ReviewDependents ? plan.Warnings : LegacyBulkReviewWarnings(result),
                },
            };
        }, (preview, ready, cancellation) => client.UpdateRegistryPackagesAsync(SelectReviewedRoots(preview) with
        {
            ProgressId = preview.ProgressId,
            DryRun = false,
            CapabilityConsents = preview.Plan.RequiredCapabilityConsents,
            ExpectedPlans = preview.ExpectedPlans,
            RuntimePrerequisiteExpectation = ready,
        }, cancellation), token, requireReviewedPlan: request.ReviewDependents, validateSelection: preview =>
        {
            if (selectedVersion is not null && !preview.Plan.Items.Any(item => item.PackageId == packageId
                && item.Version == selectedVersion && item.ActionKind == RegistryPackageActionKinds.PackageUpdate))
                throw new InvalidOperationException($"The update to {packageId} {selectedVersion} is no longer available as shown. Refresh and review it again.");
        }, expectQueueReview: features.Queued);
    }

    private static async Task<(bool Reviewed, bool Queued)> ReviewFeaturesAsync(IRuntimeRegistryPackageClient client, CancellationToken token)
    {
        if (client is not IRuntimeHandshakeClient connection) return default;
        var features = (await connection.GetRuntimeHandshakeAsync(token).ConfigureAwait(false)).SupportedFeatures;
        var reviewed = features.Contains(RuntimeProtocolFeatures.ReviewedPackageUpdatesV1, StringComparer.Ordinal);
        return (reviewed, reviewed && features.Contains(RuntimeProtocolFeatures.QueuedPackageApprovalsV1, StringComparer.Ordinal));
    }

    private static IReadOnlyList<string> LegacyBulkReviewWarnings(RuntimeRegistryPackageChangeResult result)
    {
        // Older Hosts mix root-selection notices with plan impact. Only remove their
        // known notices for IDs the Host actually marked as skipped.
        var skipped = result.SkippedPackageIds.ToHashSet(StringComparer.Ordinal);
        return result.Warnings.Where(warning => warning.Split('\'', 3) is not [var prefix, var id, _]
            || prefix is not ("Skipped package " or "Skipped unmanaged package " or "Skipped resolver-managed dependency ")
            || !skipped.Contains(id)).ToArray();
    }

    internal Task<PreparedRegistryPackageInstallation?> PrepareAdoptionAsync(string packageId, Uri origin,
        IRuntimeRegistryPackageClient client, CancellationToken token)
    {
        var request = new RuntimeRegistrySourceAdoptionRequest(packageId, origin.AbsoluteUri, Tag: "latest", DryRun: true);
        return PrepareAsync(client, async (_, cancellation) =>
        {
            var result = await client.AdoptRegistryPackageSourceAsync(request, cancellation).ConfigureAwait(false);
            RequireSuccessfulPreview(result);
            ValidateExpectations(result.PlanExpectations, required: true);
            if (result.PlanExpectations.Count != 1 || result.PlanExpectations[0].RegistryOrigin != origin.AbsoluteUri
                || result.PlanExpectations[0].IncludePrerelease)
                throw new InvalidOperationException("The adoption preview changed source. Review it again.");
            var runtimes = result.RuntimePrerequisites ?? await client.PreviewPackageRuntimePrerequisitesAsync(new() { Adoption = request }, cancellation).ConfigureAwait(false);
            return new(FromPreview(result) with { ResolutionFingerprint = result.PlanExpectations[0].ExpectedResolutionFingerprint }, runtimes, result.PlanExpectations);
        }, (preview, ready, cancellation) => client.AdoptRegistryPackageSourceAsync(request with
        {
            ProgressId = preview.ProgressId,
            DryRun = false, Confirm = true,
            CapabilityConsents = preview.Plan.RequiredCapabilityConsents,
            ExpectedResolutionFingerprint = preview.ExpectedPlans[0].ExpectedResolutionFingerprint,
            RuntimePrerequisiteExpectation = ready,
        }, cancellation), token);
    }

    private async Task<PreparedRegistryPackageInstallation?> PrepareAsync(IRuntimeRegistryPackageClient client,
        Func<RegistryInstallationPreview?, CancellationToken, Task<RegistryInstallationPreview>> preview,
        Func<RegistryInstallationPreview, RuntimePackageRuntimePrerequisiteExpectation, CancellationToken, Task<RuntimeRegistryPackageChangeResult>> apply,
        CancellationToken token, IReadOnlySet<string>? requestedPackages = null, bool requireReviewedPlan = false,
        Action<RegistryInstallationPreview>? validateSelection = null, bool expectQueueReview = false)
    {
        var review = await ReadReviewAsync(client, preview, apply, token, requestedPackages, requireReviewedPlan,
            validateSelection, expectQueueReview).ConfigureAwait(false);
        return await ConfirmAsync(review, token).ConfigureAwait(false);
    }

    private async Task<InstallationReview> ReadReviewAsync(IRuntimeRegistryPackageClient client,
        Func<RegistryInstallationPreview?, CancellationToken, Task<RegistryInstallationPreview>> preview,
        Func<RegistryInstallationPreview, RuntimePackageRuntimePrerequisiteExpectation, CancellationToken, Task<RuntimeRegistryPackageChangeResult>> apply,
        CancellationToken token, IReadOnlySet<string>? requestedPackages = null, bool requireReviewedPlan = false,
        Action<RegistryInstallationPreview>? validateSelection = null, bool expectQueueReview = false)
    {
        var selected = await preview(null, token).ConfigureAwait(false);
        ValidateRuntimePreview(selected.Runtimes);
        if (expectQueueReview) QueuedRegistryApproval.ValidateEvidence(selected.Plan);
        else if (selected.Plan.QueueReview is not null) throw new InvalidDataException("The Host returned unsolicited queued approval evidence.");
        validateSelection?.Invoke(selected);
        var review = await RegistryPackageChangePreflight.CreateAsync(selected.ConfirmationPlan ?? selected.Plan, client, token, selected.ExpectedPlans,
            selected.Runtimes).ConfigureAwait(false);
        return new(review, new(client, selected, preview, apply, requestedPackages, requireReviewedPlan,
            selected.Plan.QueueReview is null ? validateSelection : null, _events));
    }

    private async Task<PreparedRegistryPackageInstallation?> ConfirmAsync(InstallationReview review, CancellationToken token)
    {
        if (_confirmation is null) throw new InvalidOperationException("Package confirmation is unavailable. Open Packages to review the installation.");
        if (!await _confirmation(review.Preflight, token).WaitAsync(token).ConfigureAwait(false)) return null;
        token.ThrowIfCancellationRequested();
        return review.Installation;
    }

    private sealed record InstallationReview(RegistryPackageChangePreflight Preflight, PreparedRegistryPackageInstallation Installation);

    private static async Task<RegistryInstallationPreview> PreviewBatchAsync(IRuntimeRegistryPackageClient client,
        RuntimeRegistryPackageBatchRequest request, CancellationToken token)
    {
        var plan = await client.ResolveRegistryPackagePlanAsync(request, token).ConfigureAwait(false);
        if (!plan.Success || plan.Conflicts.Count != 0 || plan.CompatibilityConflicts.Count != 0 || plan.Errors.Count != 0)
            throw new InvalidOperationException(plan.Errors.FirstOrDefault() ?? plan.Conflicts.FirstOrDefault()?.Message ?? "The package plan is not available.");
        if (!RuntimeManagementUi.IsFingerprint(plan.ResolutionFingerprint))
            throw new InvalidOperationException("The package preview has no valid resolution fingerprint. Refresh and review again.");
        foreach (var requested in request.Packages.Where(package => package.Version is not null))
        {
            var roots = plan.Items.Where(item => item.PackageId == requested.PackageId).ToArray();
            if (roots is not [var root] || root.Version != requested.Version)
                throw new InvalidOperationException($"The plan does not select {requested.PackageId} {requested.Version} from {request.RegistryOrigin}. Review the installation again.");
        }
        var runtimes = plan.RuntimePrerequisites ?? await client.PreviewPackageRuntimePrerequisitesAsync(new(Registry: request), token).ConfigureAwait(false);
        return new(plan, runtimes, [new(request.RegistryOrigin, request.IncludePrerelease, plan.ResolutionFingerprint)]);
    }

    private async Task<RegistryPackageInstallExecutionResult> ExecuteAsync(Task<PreparedRegistryPackageInstallation?> preparation,
        string title, PackageOperationKind kind, string? packageId, Action<RegistryPackageInstallProgress>? progress, CancellationToken token)
    {
        IProgress<RegistryPackageInstallProgress>? reports = progress is null ? null : new Progress<RegistryPackageInstallProgress>(progress);
        try
        {
            var prepared = await preparation.ConfigureAwait(false);
            if (prepared is null) return RegistryPackageInstallExecutionResult.Failed("Installation cancelled before queueing.", errors: []);
            RegistryPackageInstallExecutionResult? result = null;
            reports?.Report(new("Queueing the approved runtime and package installation…", null));
            var installation = EnqueuePrepared(prepared, title, new(packageId, kind, title), token, () => ValueTask.CompletedTask,
                (_, applied) => { result = applied; return Task.CompletedTask; });
            // Stack/other UI callers await outside the queue, so maxParallelism=1 cannot deadlock.
            var completed = await installation.Completion.ConfigureAwait(false);
            return completed.Success ? result! : RegistryPackageInstallExecutionResult.Failed(completed.Failure?.Message ?? "Installation cancelled.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) { return RegistryPackageInstallExecutionResult.Failed(error.Message); }
    }

    public Task<RegistryPackageInstallExecutionResult> InstallPackageAsync(string packageId, string? version, string? tag,
        bool allowDowngrade, bool reinstall, IRegistryClient registryClient, IRuntimeRegistryPackageClient runtimeApiClient,
        Action<RegistryPackageInstallProgress>? progress = null, CancellationToken cancellationToken = default)
        => ExecuteAsync(PreparePackageAsync(packageId, version, tag, allowDowngrade, reinstall, registryClient, runtimeApiClient, cancellationToken),
            $"Install {packageId}", PackageOperationKind.InstallMarketplace, packageId, progress, cancellationToken);

    public Task<RegistryPackageInstallExecutionResult> InstallPackagesAsync(IReadOnlyList<SunderStackPackageRequirement> packages,
        IRegistryClient registryClient, IRuntimeRegistryPackageClient runtimeApiClient, Action<RegistryPackageInstallProgress>? progress = null,
        CancellationToken cancellationToken = default, string? expectedResolutionFingerprint = null)
        => ExecuteAsync(PrepareBatchAsync(packages, registryClient, runtimeApiClient, cancellationToken, expectedResolutionFingerprint),
             "Install Stack packages", PackageOperationKind.InstallMarketplace, null, progress, cancellationToken);

    public Task<RegistryPackageInstallExecutionResult> UpdateAllAsync(IRuntimeRegistryPackageClient runtimeApiClient,
        Action<RegistryPackageInstallProgress>? progress = null, CancellationToken cancellationToken = default)
        => ExecuteAsync(PrepareUpdateAsync(null, runtimeApiClient, cancellationToken), "Update packages", PackageOperationKind.UpdateAll, null, progress, cancellationToken);

    public Task<RegistryPackageInstallExecutionResult> UpdatePackageAsync(string packageId, IRuntimeRegistryPackageClient runtimeApiClient,
        Action<RegistryPackageInstallProgress>? progress = null, CancellationToken cancellationToken = default)
        => ExecuteAsync(PrepareUpdateAsync(packageId, runtimeApiClient, cancellationToken), $"Update {packageId}", PackageOperationKind.UpdateMarketplace, packageId, progress, cancellationToken);

    public Task<RegistryPackageInstallExecutionResult> AdoptPackageSourceAsync(string packageId, Uri registryUrl, IRuntimeRegistryPackageClient runtimeApiClient,
        Action<RegistryPackageInstallProgress>? progress = null, CancellationToken cancellationToken = default)
        => ExecuteAsync(PrepareAdoptionAsync(packageId, registryUrl, runtimeApiClient, cancellationToken), $"Adopt source for {packageId}",
            PackageOperationKind.AdoptRegistrySource, packageId, progress, cancellationToken);

    public async Task<RuntimeRegistryResolveInstallPlanResponse> ResolveInstallPlanForPackagesAsync(IReadOnlyList<SunderStackPackageRequirement> packages,
        IRegistryClient registryClient, IRuntimeRegistryPackageClient runtimeApiClient, Action<RegistryPackageInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        progress?.Invoke(new("Resolving package changes…", null));
        return await runtimeApiClient.ResolveRegistryPackagePlanAsync(Batch(packages, registryClient.RegistryUrl), cancellationToken).ConfigureAwait(false);
    }

    private static RuntimeRegistryPackageBatchRequest Batch(IReadOnlyList<SunderStackPackageRequirement> packages, Uri origin)
        => new(origin.AbsoluteUri, packages.Where(package => !string.IsNullOrWhiteSpace(package.PackageId)).Select(package =>
            new RuntimeRegistryPackageChangeRequest(package.PackageId!, null, [], string.IsNullOrWhiteSpace(package.InstallTag) ? "latest" : package.InstallTag,
                string.IsNullOrWhiteSpace(package.MinimumVersion) ? ">=0.0.0-0" : $">={package.MinimumVersion}", package.Required != false)).ToArray());

    private static void RequireSuccessfulPreview(RuntimeRegistryPackageChangeResult result)
    {
        if ((!result.Success && result.ErrorCode != RuntimeRegistryErrorCode.RuntimePrerequisitesRequired) || result.Conflicts.Count != 0)
            throw new InvalidOperationException(result.Errors.FirstOrDefault() ?? result.Message);
    }

    private static void ValidateExpectations(IReadOnlyList<RuntimeRegistryPackagePlanExpectation> expectations, bool required)
    {
        if (required && expectations.Count == 0 || expectations.Any(item => !RuntimeManagementUi.IsFingerprint(item.ExpectedResolutionFingerprint)))
            throw new InvalidOperationException("The package preview has no valid resolution fingerprint. Refresh and review again.");
    }

    internal static void ValidateRuntimePreview(RuntimePackageRuntimePrerequisitePlan plan)
    {
        if (!plan.Success || !RuntimeManagementUi.IsFingerprint(plan.SourceFingerprint) || string.IsNullOrWhiteSpace(plan.Rid)
            || plan.Requirements.Any(item => !item.Satisfied && item.Installation is not { Success: true, Plan: not null, Resolution: not null, RetainUntilUninstall: true }))
            throw new InvalidOperationException(plan.Message);
    }

    private static RuntimeRegistryResolveInstallPlanResponse FromPreview(RuntimeRegistryPackageChangeResult preview)
        => new(true, preview.PlanItems, preview.Warnings, [], preview.Conflicts, [], preview.RequiredCapabilityConsents)
        { RuntimePrerequisites = preview.RuntimePrerequisites, QueueReview = preview.QueueReview };

    internal static RegistryPackageInstallExecutionResult ToAppResult(RuntimeRegistryPackageChangeResult result)
        => new(result.Success, result.Message, result.RuntimeSessionApplied, result.RequiresAppRestart, result.Warnings, result.Errors,
            result.ImpactedPackageIds, result.PlanItems)
        { CommittedStamp = result.CommittedStamp, Conflicts = result.Conflicts, RequiredCapabilityConsents = result.RequiredCapabilityConsents };
}
