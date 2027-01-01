using System.Diagnostics;
using System.Net;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Packaging;

namespace Sunder.Runtime.Host.Services;

internal sealed partial class RegistryPackageChangeOrchestrator(
    RegistryPackagePlanResolver planResolver,
    RuntimeContentTransferStore transferStore,
    IHostExecutionRuntimeBindingPreparer runtimeBindingPreparer,
    RegistryPackageArtifactDownloader artifactDownloader,
    InstalledPackageLifecycleService installedPackages,
    InstalledPackageStore installedPackageStore,
    TimeProvider timeProvider,
    ILogger<RegistryPackageChangeOrchestrator> logger,
    IHostApplicationLifetime? applicationLifetime = null,
    PackageRuntimePrerequisiteService? prerequisites = null,
    RuntimeEventStreamService? events = null)
{
    private const string StalePreviewMessage =
        "The Registry package plan changed after it was previewed. Review the current plan and retry; no package changes were applied.";
    private static readonly IReadOnlySet<string> NoSourceAdoptions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private static readonly IReadOnlyDictionary<string, bool> NoPrereleasePolicyOverrides =
        new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

    public async Task<RuntimeRegistryResolveInstallPlanResponse> ResolveAsync(
        RuntimeRegistryPackageBatchRequest request,
        CancellationToken cancellationToken)
    {
        var installedRecords = await installedPackageStore.ListAsync(cancellationToken);
        var installed = installedRecords.ToDictionary(
            static package => package.PackageId,
            StringComparer.OrdinalIgnoreCase);
        var materialized = EnsureProvenanceChangesAreMaterialized(
            new PackageExecutionRequest(request, NoSourceAdoptions, NoPrereleasePolicyOverrides),
            installed);
        var resolution = await planResolver.ResolveAsync(materialized.Request, cancellationToken, installedRecords);
        var plan = RuntimeRegistryContractMapper.ToRuntime(resolution.Plan);
        if (!plan.Success)
        {
            return plan;
        }
        try
        {
            ResolvedPackageExecution[] reviewed = [];
            if (request.ReviewDependents)
            {
                var provenance = BuildProvenanceByPackageId(resolution.Origin, request, NoSourceAdoptions, resolution.Plan.Items, installed);
                reviewed = [new(materialized, resolution.Origin, resolution.Plan, provenance)];
                BuildReviewedMetadata(reviewed, installed);
            }
            Dictionary<string, string>? acquisitions = prerequisites is not null && reviewed.Length != 0 && request.IncludeQueueReview
                ? new(StringComparer.Ordinal) : null;
            var runtimePrerequisites = prerequisites is null ? null
                : await prerequisites.InspectRegistryAsync([resolution], cancellationToken, catalog: installed, reviewedAcquisitions: acquisitions);
            return plan with
            {
                RuntimePrerequisites = runtimePrerequisites,
                RequiredCapabilityConsents = PackageSensitiveCapabilityPolicy.GetRequiredConsents(plan.Items, installed),
                QueueReview = acquisitions is null ? null : BuildQueueReview(reviewed, installed, acquisitions),
            };
        }
        catch (InvalidDataException error)
        {
            return plan with { Success = false, Errors = [error.Message] };
        }
    }

    public Task<RuntimeRegistryPackageChangeResult> InstallAsync(
        RuntimeRegistryPackageRequest request,
        CancellationToken cancellationToken)
        => ExecuteAsync(
            new RuntimeRegistryPackageBatchRequest(
                request.RegistryOrigin,
                [new RuntimeRegistryPackageChangeRequest(
                    request.PackageId,
                    request.Version,
                    request.DesiredTargets ?? [],
                    request.Version is null ? request.Tag : null,
                    request.VersionRange,
                    request.Required)],
                request.IncludePrerelease,
                request.AllowDowngrade,
                request.Reinstall,
                request.CapabilityConsents,
                request.ExpectedResolutionFingerprint)
            {
                ProgressId = request.ProgressId,
                RuntimePrerequisiteExpectation = request.RuntimePrerequisiteExpectation,
                ReviewDependents = request.ReviewDependents,
            },
            cancellationToken);

    public async Task<RuntimeRegistryPackageChangeResult> UpdateAsync(
        RuntimeRegistryUpdateRequest request,
        CancellationToken cancellationToken)
    {
        var installed = await installedPackageStore.ListAsync(cancellationToken);
        if (request.DiscoverUpdates && (!request.DryRun || request.PackageId is not null || request.PinUpdate is not null))
            return Failed("Update discovery requires a read-only catalog request.", RuntimeRegistryErrorCode.InvalidRequest);
        var reviewedRoots = request.ReviewedRoots?.ToHashSet(StringComparer.Ordinal);
        if (reviewedRoots is not null && (!request.ReviewDependents || request.DiscoverUpdates || request.PackageId is not null
            || request.PinUpdate is not null || reviewedRoots.Count != request.ReviewedRoots!.Count
            || !request.DryRun && reviewedRoots.Count != 0 && request.ExpectedPlans.Count == 0))
            return Failed("Queued bulk updates require unique reviewed roots and a fresh plan before apply.", RuntimeRegistryErrorCode.InvalidRequest);
        if (request.DiscoverUpdates && installed.Count == 0)
            return new(true, RuntimeRegistryErrorCode.None, "No installed packages.", false, false, [], [], [], []) { UpdateObservations = [] };
        var selected = string.IsNullOrWhiteSpace(request.PackageId)
            ? installed.Where(package => reviewedRoots is null || reviewedRoots.Contains(package.PackageId)).ToArray()
            : installed.Where(package => string.Equals(
                    package.PackageId,
                    request.PackageId,
                    StringComparison.OrdinalIgnoreCase))
                .ToArray();
        if (selected.Length == 0 && reviewedRoots is null)
        {
            return Failed(
                string.IsNullOrWhiteSpace(request.PackageId)
                    ? "No packages are installed."
                    : $"Package '{request.PackageId}' is not installed.",
                RuntimeRegistryErrorCode.NotFound);
        }

        string? requestedOrigin = null;
        if (!string.IsNullOrWhiteSpace(request.RegistryOrigin))
        {
            try
            {
                requestedOrigin = RegistryOrigin.Normalize(request.RegistryOrigin).AbsoluteUri;
            }
            catch (ArgumentException exception)
            {
                return Failed(exception.Message, RuntimeRegistryErrorCode.InvalidRequest);
            }
        }

        var skipped = new List<string>();
        var warnings = new List<string>();
        var pinUpdate = request.PinUpdate;
        if (pinUpdate is { } pin)
        {
            if (string.IsNullOrEmpty(pin.PackageId) || request.PackageId != pin.PackageId
                || !SemanticVersion.TryParse(pin.CurrentVersion, out var current) || !SemanticVersion.TryParse(pin.Version, out var target)
                || target.ComparePrecedenceTo(current) <= 0)
                return Failed("Select one pinned package and a newer exact version.", RuntimeRegistryErrorCode.InvalidRequest);
            if (!selected.Any(package => package.PackageId == pin.PackageId && package.Version == pin.CurrentVersion
                && package.Provenance is { SourceKind: InstalledPackageSourceKind.Registry, VersionPolicy: InstalledPackageVersionPolicy.ExplicitVersion } provenance
                && provenance.SourcePackageId == pin.PackageId && provenance.RequestedVersion == pin.CurrentVersion
                && provenance.RegistryOrigin == pin.RegistryOrigin && (requestedOrigin is null || requestedOrigin == pin.RegistryOrigin)))
                return Failed(StalePreviewMessage, RuntimeRegistryErrorCode.StalePlan);
            if (!request.DryRun && request.ExpectedPlans.Count == 0)
                return Failed("Review the exact pin update before applying it.", RuntimeRegistryErrorCode.InvalidRequest);
            warnings.Add($"'{pin.PackageId}' will remain pinned, moving from {pin.CurrentVersion} to {pin.Version} at {pin.RegistryOrigin}.");
        }

        var groups = new Dictionary<(string Origin, bool IncludePrerelease), List<PackageUpdateSelection>>();
        void Skip(string packageId, string reason)
        {
            skipped.Add(packageId);
            // Individual requests and legacy clients explain why a requested update
            // did not run. A reviewed bulk plan shows only effects of the transaction.
            if (request.PackageId is not null || reviewedRoots is not null || !request.ReviewDependents && !request.DiscoverUpdates)
                warnings.Add(reason);
        }
        foreach (var package in selected)
        {
            var provenance = package.Provenance;
            if (provenance.SourceKind != InstalledPackageSourceKind.Registry
                || string.IsNullOrWhiteSpace(provenance.RegistryOrigin))
            {
                Skip(package.PackageId, $"Skipped unmanaged package '{package.PackageId}'; explicitly adopt a Registry source to update it.");
                continue;
            }
            if (requestedOrigin is not null
                && !string.Equals(requestedOrigin, provenance.RegistryOrigin, StringComparison.Ordinal))
            {
                Skip(package.PackageId, $"Skipped package '{package.PackageId}' because its recorded Registry origin is '{provenance.RegistryOrigin}', not '{requestedOrigin}'.");
                continue;
            }
            if (provenance.VersionPolicy == InstalledPackageVersionPolicy.ExplicitVersion && pinUpdate is null)
            {
                Skip(package.PackageId, $"Skipped package '{package.PackageId}' because it is pinned to explicit version '{provenance.RequestedVersion}'.");
                if (request.DiscoverUpdates && provenance.RequestedVersion == package.Version && provenance.SourcePackageId == package.PackageId)
                {
                    var key = (provenance.RegistryOrigin, provenance.IncludePrerelease);
                    if (!groups.TryGetValue(key, out var pins)) groups[key] = pins = [];
                    pins.Add(new(new(package.PackageId, null, [], "latest"), provenance.IncludePrerelease));
                }
                continue;
            }
            if (provenance.VersionPolicy == InstalledPackageVersionPolicy.TransitiveDependency)
            {
                Skip(package.PackageId, $"Skipped resolver-managed dependency '{package.PackageId}'; it is updated through a package that depends on it.");
                continue;
            }
            if (pinUpdate is null && (provenance.VersionPolicy != InstalledPackageVersionPolicy.FollowTag
                || string.IsNullOrWhiteSpace(provenance.RequestedTag)))
            {
                Skip(package.PackageId, $"Skipped package '{package.PackageId}' because its Registry update policy is incomplete.");
                continue;
            }

            var groupKey = (
                provenance.RegistryOrigin,
                provenance.IncludePrerelease || request.IncludePrerelease);
            if (!groups.TryGetValue(groupKey, out var changes))
            {
                changes = [];
                groups.Add(groupKey, changes);
            }
            changes.Add(new PackageUpdateSelection(
                new RuntimeRegistryPackageChangeRequest(
                    provenance.SourcePackageId ?? package.PackageId,
                    pinUpdate?.Version,
                    request.DesiredTargets ?? [],
                    pinUpdate is null ? provenance.RequestedTag : null,
                    pinUpdate is null ? provenance.VersionRange : null),
                provenance.IncludePrerelease));
        }

        if (reviewedRoots is not null)
        {
            // Resolve exactly the roots approved by the user, including ones which now
            // resolve to Keep. Discovery could silently drop those or add new work.
            var eligible = groups.Values.SelectMany(group => group).Select(root => root.Change.PackageId);
            var missing = reviewedRoots.Except(eligible, StringComparer.Ordinal).ToArray();
            if (missing.Length != 0 && !(request.DryRun && request.IncludeQueueReview))
                return Failed($"The following reviewed packages are no longer tracked for updates: {string.Join(", ", missing)}. Review their sources and pins.",
                    RuntimeRegistryErrorCode.StalePlan);
            foreach (var id in missing.Except(skipped, StringComparer.Ordinal).ToArray())
                Skip(id, $"Previously reviewed package '{id}' is no longer installed.");
        }
        else if (request.PackageId is null && (request.ReviewDependents || request.DiscoverUpdates))
        {
            IReadOnlyList<RuntimePackageUpdateObservation> observations;
            try
            {
                observations = await SelectReviewedUpdatesAsync(groups, installed, skipped, request.DiscoverUpdates, cancellationToken);
            }
            catch (Exception error) when (IsDiscoveryFailure(error, cancellationToken))
            {
                return Failed(error.Message, RuntimeRegistryErrorCode.RegistryUnavailable);
            }
            if (request.DiscoverUpdates)
                return new(true, RuntimeRegistryErrorCode.None, "Checked installed package updates.", false, false, warnings, [], [], [])
                { UpdateObservations = observations, SkippedPackageIds = skipped };
            if (!request.DryRun && groups.Count > 0 && request.ExpectedPlans.Count == 0)
                return Failed("Review the eligible updates before applying them.", RuntimeRegistryErrorCode.InvalidRequest);
        }

        IReadOnlyDictionary<(string Origin, bool IncludePrerelease), string> expectedPlans;
        try
        {
            expectedPlans = NormalizeExpectedPlans(request.ExpectedPlans);
        }
        catch (ArgumentException exception)
        {
            return Failed(exception.Message, RuntimeRegistryErrorCode.InvalidRequest);
        }

        if (expectedPlans.Count > 0 && !ExpectedPlansMatchGroups(expectedPlans, groups.Keys))
        {
            return AddContext(
                Failed(StalePreviewMessage, RuntimeRegistryErrorCode.StalePlan),
                warnings,
                skipped);
        }

        if (groups.Count == 0)
        {
            // An empty authoritative selection is an explicit no-op, not an incomplete
            // preview. Use the same inspector/fingerprint rules as nonempty batches.
            var emptyPrerequisites = prerequisites is null ? null
                : await prerequisites.InspectRegistryAsync([], cancellationToken);
            if (emptyPrerequisites is not null)
            {
                try { PackageRuntimePrerequisiteService.CheckExpectation(emptyPrerequisites, request.RuntimePrerequisiteExpectation); }
                catch (RuntimeExecutionRuntimeException error) when (error.Code == ExecutionRuntimeErrorCodes.PlanStale)
                {
                    return AddContext(Failed(StalePreviewMessage, RuntimeRegistryErrorCode.StalePlan)
                        with { RuntimePrerequisites = emptyPrerequisites }, warnings, skipped);
                }
            }
            return new RuntimeRegistryPackageChangeResult(
                true,
                RuntimeRegistryErrorCode.None,
                "No managed package updates were eligible.",
                true,
                false,
                warnings,
                [],
                [],
                [])
            {
                CommittedStamp = installedPackages.Stamp,
                SkippedPackageIds = skipped,
                RuntimePrerequisites = emptyPrerequisites,
                QueueReview = request.IncludeQueueReview && request.DryRun ? new([], []) : null,
            };
        }

        var executions = groups
            .OrderBy(group => group.Key.Origin, StringComparer.Ordinal)
            .ThenBy(group => group.Key.IncludePrerelease)
            .Select(group =>
            {
                var key = (RegistryOrigin.Normalize(group.Key.Origin).AbsoluteUri, group.Key.IncludePrerelease);
                return new PackageExecutionRequest(
                    new RuntimeRegistryPackageBatchRequest(
                        group.Key.Origin,
                        group.Value.Select(selection => selection.Change).ToArray(),
                        group.Key.IncludePrerelease,
                        ExpectedResolutionFingerprint: expectedPlans.GetValueOrDefault(key))
                    { RuntimePrerequisiteExpectation = request.RuntimePrerequisiteExpectation, ReviewDependents = request.ReviewDependents, IncludeQueueReview = request.IncludeQueueReview },
                    NoSourceAdoptions,
                    group.Value.ToDictionary(
                        selection => selection.Change.PackageId,
                        selection => selection.IncludePrereleasePolicy,
                        StringComparer.OrdinalIgnoreCase), UpdateTrackedTags: true);
            })
            .ToArray();
        var result = await ExecuteAtomicAsync(
            executions,
            request.DryRun,
            request.CapabilityConsents,
            cancellationToken,
            installed, request.ProgressId);
        return AddContext(result, warnings, skipped);
    }

    public async Task<RuntimeRegistryPackageChangeResult> AdoptSourceAsync(
        RuntimeRegistrySourceAdoptionRequest request,
        CancellationToken cancellationToken, bool reviewDependents = false)
    {
        if (string.IsNullOrWhiteSpace(request.PackageId)
            || string.IsNullOrWhiteSpace(request.RegistryOrigin))
        {
            return Failed(
                "Adopting a package source requires one package id and an explicit Registry origin.",
                RuntimeRegistryErrorCode.InvalidRequest);
        }
        if (string.IsNullOrWhiteSpace(request.Version) == string.IsNullOrWhiteSpace(request.Tag))
        {
            return Failed(
                "A Registry source adoption must select exactly one explicit version or tag.",
                RuntimeRegistryErrorCode.InvalidRequest);
        }
        if (request.Confirm == request.DryRun)
        {
            return Failed(
                "A Registry source adoption requires exactly one of confirmation or dry run.",
                RuntimeRegistryErrorCode.InvalidRequest);
        }
        if (request.Confirm
            && !PackageSensitiveCapabilityPolicy.IsSha256(request.ExpectedResolutionFingerprint))
        {
            return Failed(
                "A confirmed Registry source adoption requires the lower-case SHA-256 resolution fingerprint returned by its dry-run preview.",
                RuntimeRegistryErrorCode.InvalidRequest);
        }
        if (request.DryRun
            && request.ExpectedResolutionFingerprint is not null
            && !PackageSensitiveCapabilityPolicy.IsSha256(request.ExpectedResolutionFingerprint))
        {
            return Failed(
                "A Registry source adoption resolution fingerprint must be a lower-case SHA-256 digest.",
                RuntimeRegistryErrorCode.InvalidRequest);
        }
        if (!string.IsNullOrWhiteSpace(request.Version) && request.IncludePrerelease)
        {
            return Failed(
                "Prerelease inclusion is a tag policy and cannot be combined with an explicit version.",
                RuntimeRegistryErrorCode.InvalidRequest);
        }

        var installed = await installedPackageStore.ListAsync(cancellationToken);
        var package = installed.FirstOrDefault(candidate => string.Equals(
            candidate.PackageId,
            request.PackageId,
            StringComparison.OrdinalIgnoreCase));
        if (package is null)
        {
            return Failed($"Package '{request.PackageId}' is not installed.", RuntimeRegistryErrorCode.NotFound);
        }

        var batch = RegistrySourceAdoptionSelection.Create(request, package) with
        {
            ReviewDependents = reviewDependents, IncludeQueueReview = reviewDependents && request.DryRun,
        };
        var adoptedPackageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            package.PackageId,
        };
        var result = await ExecuteAtomicAsync(
            [new PackageExecutionRequest(batch, adoptedPackageIds, NoPrereleasePolicyOverrides)],
            request.DryRun,
            request.CapabilityConsents,
            cancellationToken,
            progressId: request.ProgressId);
        if (!result.Success)
        {
            return result;
        }

        return WithMessage(
            result,
            request.DryRun
                ? $"Resolved Registry source adoption for '{package.PackageId}'; no changes were applied."
                : $"Adopted Registry source for '{package.PackageId}'.");
    }

    public Task<RuntimeRegistryPackageChangeResult> ExecuteAsync(
        RuntimeRegistryPackageBatchRequest request,
        CancellationToken cancellationToken)
        => ExecuteAtomicAsync(
            [new PackageExecutionRequest(request, NoSourceAdoptions, NoPrereleasePolicyOverrides)],
            dryRun: false,
            providedCapabilityConsents: request.CapabilityConsents,
            cancellationToken: cancellationToken,
            progressId: request.ProgressId);

    private async Task<RuntimeRegistryPackageChangeResult> ExecuteAtomicAsync(
        IReadOnlyList<PackageExecutionRequest> executions,
        bool dryRun,
        IReadOnlyList<PackageCapabilityConsent>? providedCapabilityConsents,
        CancellationToken cancellationToken,
        IReadOnlyList<InstalledPackageRecord>? updateCatalog = null,
        Guid progressId = default)
    {
        var started = Stopwatch.GetTimestamp();
        var resolved = new List<ResolvedPackageExecution>(executions.Count);
        IReadOnlyDictionary<string, InstalledPackageRecord> installed =
            new Dictionary<string, InstalledPackageRecord>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<InstalledPackageRecord> expectedCatalog = [];
        IReadOnlyList<PackageCapabilityConsent> requiredCapabilityConsents = [];
        IReadOnlyList<PackageRegistryMetadataMutation> metadata;
        try
        {
            installed = (updateCatalog ?? await installedPackageStore.ListAsync(cancellationToken))
                .ToDictionary(package => package.PackageId, StringComparer.OrdinalIgnoreCase);
            expectedCatalog = installed.Values
                .OrderBy(package => package.PackageId, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            foreach (var execution in executions)
            {
                var materialized = EnsureProvenanceChangesAreMaterialized(execution, installed);
                var expectedResolutionFingerprint = materialized.Request.ExpectedResolutionFingerprint;
                var resolution = await planResolver.ResolveForExecutionAsync(
                    materialized.Request,
                    expectedResolutionFingerprint,
                    cancellationToken, updateTrackedTags: materialized.UpdateTrackedTags, catalog: expectedCatalog);
                if (!resolution.Plan.Success)
                {
                    return expectedResolutionFingerprint is not null
                        && OnlyStaleConflict(resolution.Plan)
                        ? StalePreview(resolved, resolution.Plan)
                        : PlanFailed(resolved, resolution.Plan);
                }
                if (expectedResolutionFingerprint is not null
                    && !ConfirmsExpectedPreview(resolution.Plan, expectedResolutionFingerprint, timeProvider.GetUtcNow()))
                {
                    return StalePreview(resolved, resolution.Plan);
                }

                var provenance = BuildProvenanceByPackageId(
                    resolution.Origin,
                    materialized.Request,
                    materialized.AdoptedPackageIds,
                    resolution.Plan.Items,
                    installed,
                    materialized.IncludePrereleasePolicyByPackageId);
                if (updateCatalog is not null && materialized.Request.Packages.Any(change => change.Version is not null
                    && !resolution.Plan.Items.Any(item => item.PackageId == change.PackageId && item.Version == change.Version
                        && item.ActionKind == RegistryPackageActionKinds.PackageUpdate)))
                    return Failed(StalePreviewMessage, RuntimeRegistryErrorCode.StalePlan);
                foreach (var packageId in materialized.AdoptedPackageIds)
                {
                    if (!resolution.Plan.Items.Any(item => string.Equals(
                            item.PackageId,
                            packageId,
                            StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new InvalidDataException(
                            $"Registry source adoption for '{packageId}' did not produce a materialized package change.");
                    }
                }
                resolved.Add(new ResolvedPackageExecution(
                    materialized,
                    resolution.Origin,
                    resolution.Plan,
                    provenance));
            }
            ValidateUniquePlanPackages(resolved);
            metadata = BuildReviewedMetadata(resolved, installed);
            if (!dryRun && metadata.Count != 0 && executions.Any(value => string.IsNullOrEmpty(value.Request.ExpectedResolutionFingerprint)))
                return Failed("Review the dependent and tracking changes before applying them.", RuntimeRegistryErrorCode.InvalidRequest);
            requiredCapabilityConsents = PackageSensitiveCapabilityPolicy.GetRequiredConsents(
                ResolvedPlanItems(resolved),
                installed);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            return Failed(exception.Message, RuntimeRegistryErrorCode.InvalidRequest);
        }
        catch (InvalidDataException exception)
        {
            return Failed(exception.Message, RuntimeRegistryErrorCode.Conflict, ResolvedWarnings(resolved), planItems: ResolvedPlanItems(resolved));
        }
        catch (PackagePolicyDeniedException exception)
        {
            return Failed(exception.Code, exception.Code == PackagePolicyErrorCodes.PlanStale ? RuntimeRegistryErrorCode.StalePlan : RuntimeRegistryErrorCode.Conflict,
                ResolvedWarnings(resolved), planItems: ResolvedPlanItems(resolved));
        }
        catch (Exception exception)
        {
            logger.LogWarning("Registry package plan failed: {ErrorType}", exception.GetType().Name);
            return Failed(exception.Message, RegistryRequestErrorCode(exception), ResolvedWarnings(resolved), planItems: ResolvedPlanItems(resolved));
        }

        var planWarnings = ResolvedWarnings(resolved);
        var planItems = ResolvedPlanItems(resolved);
        var planExpectations = resolved.Select(static resolution => new RuntimeRegistryPackagePlanExpectation(
            resolution.Origin.AbsoluteUri, resolution.Execution.Request.IncludePrerelease,
            resolution.Plan.ResolutionFingerprint)).ToArray();
        RuntimeRegistryQueueReview? queueReview = null;
        RuntimePackageRuntimePrerequisitePlan? runtimePrerequisites = null;

        // Carry the reviewed evidence on successes and rejections alike. The outcome still
        // determines authority: diagnostic evidence on a stale/failed result is not a permit.
        RuntimeRegistryPackageChangeResult ToResult(RuntimeRegistryPackageChangeResult result) => result with
        {
            PlanExpectations = result.PlanExpectations.Count == 0 ? planExpectations : result.PlanExpectations,
            RequiredCapabilityConsents = result.RequiredCapabilityConsents.Count == 0 ? requiredCapabilityConsents : result.RequiredCapabilityConsents,
            RuntimePrerequisites = result.RuntimePrerequisites ?? runtimePrerequisites,
            QueueReview = queueReview,
        };

        if (prerequisites is not null)
        {
            Dictionary<string, string>? acquisitions = dryRun && resolved.All(group => group.Execution.Request is { IncludeQueueReview: true, ReviewDependents: true })
                ? new(StringComparer.Ordinal) : null;
            try
            {
                runtimePrerequisites = await prerequisites.InspectRegistryAsync(
                    resolved.Select(value => new RegistryPackagePlanResolution(value.Origin, value.Plan)).ToArray(), cancellationToken,
                    executions.SelectMany(value => value.AdoptedPackageIds).Distinct(StringComparer.OrdinalIgnoreCase)
                        .Select(packageId => installed[packageId]).ToArray(), installed, acquisitions);
                if (acquisitions is not null) queueReview = BuildQueueReview(resolved, installed, acquisitions);
                foreach (var execution in executions)
                    PackageRuntimePrerequisiteService.CheckExpectation(runtimePrerequisites, execution.Request.RuntimePrerequisiteExpectation);
            }
            catch (InvalidDataException error)
            {
                return ToResult(Failed(error.Message, RuntimeRegistryErrorCode.ArtifactVerificationFailed, planWarnings, planItems: planItems));
            }
            catch (RuntimeExecutionRuntimeException error) when (error.Code == ExecutionRuntimeErrorCodes.PlanStale)
            {
                return ToResult(Failed("Package source or target OS changed while runtime prerequisites were being installed. Re-preview before resuming.",
                    RuntimeRegistryErrorCode.StalePlan, planWarnings, planItems: planItems));
            }
            if (!runtimePrerequisites.Satisfied)
                return ToResult(Failed(runtimePrerequisites.Message, RuntimeRegistryErrorCode.RuntimePrerequisitesRequired,
                    planWarnings, planItems: planItems, requiredCapabilityConsents: requiredCapabilityConsents));
        }
        if (dryRun)
        {
            var runtimePlans = resolved
                .Select(static resolution => RuntimeRegistryContractMapper.ToRuntime(resolution.Plan))
                .ToArray();
            return ToResult(new RuntimeRegistryPackageChangeResult(
                true,
                RuntimeRegistryErrorCode.None,
                "Registry package plan resolved; no changes were applied.",
                false,
                false,
                planWarnings,
                [],
                [],
                planItems,
                requiredCapabilityConsents)
            {
                CommittedStamp = installedPackages.Stamp,
                Conflicts = runtimePlans.SelectMany(static plan => plan.Conflicts).ToArray(),
            });
        }
        var consentError = PackageSensitiveCapabilityPolicy.ValidateProvidedConsents(
            requiredCapabilityConsents,
            providedCapabilityConsents);
        if (consentError is not null)
        {
            return ToResult(Failed(
                consentError,
                RuntimeRegistryErrorCode.ConsentRequired,
                planWarnings,
                planItems: planItems,
                requiredCapabilityConsents: requiredCapabilityConsents));
        }
        if (planItems.Count == 0)
        {
            return ToResult(new RuntimeRegistryPackageChangeResult(
                true,
                RuntimeRegistryErrorCode.None,
                "No package changes required.",
                true,
                false,
                planWarnings,
                [],
                [],
                [])
            {
                CommittedStamp = installedPackages.Stamp,
            });
        }

        // Keep acquisition, staging, commit and cleanup in one observed
        // operation without holding the mutation gate over network I/O.
        using var activity = events?.BeginPackageOperation();
        RegistryPackageDownload[] uploads = [];
        var uploadMetadataById = new Dictionary<string, RegistryPackageUploadMetadata>(StringComparer.Ordinal);
        string? stageId = null;
        var artifactsPrepared = false;
        try
        {
            if (!PackageStorePolicy.CatalogBindingsEqual(
                    await installedPackageStore.ListAsync(cancellationToken).ConfigureAwait(false),
                    expectedCatalog))
            {
                return ToResult(Failed(
                    "Registry package staging is stale because the installed package catalog changed after resolution.",
                    executions.All(group => group.Request is { ReviewDependents: true, ExpectedResolutionFingerprint: not null })
                        ? RuntimeRegistryErrorCode.StalePlan : RuntimeRegistryErrorCode.Conflict,
                    planWarnings,
                    planItems: planItems));
            }
            await using var preparedExactBindings = await runtimeBindingPreparer.PrepareAsync(
                resolved.Select(resolution => new RegistryPackagePlanResolution(
                        resolution.Origin,
                        resolution.Plan))
                    .ToArray(),
                installed,
                cancellationToken);
            var exactBindingsByPackageId = preparedExactBindings.Bindings;
            if (runtimePrerequisites is not null && runtimePrerequisites.Requirements.Any(reviewed =>
                    !exactBindingsByPackageId.TryGetValue(reviewed.Package.PackageId, out var bindings)
                    || !bindings.Any(binding => binding.Role == reviewed.Package.Role && binding.Rid == reviewed.Package.Rid
                        && binding.Requirement == reviewed.Requirement && binding.Runtime == reviewed.InstalledRuntime)))
                return ToResult(Failed("A runtime binding changed during installation. Review the selected runtimes again.",
                    RuntimeRegistryErrorCode.StalePlan, planWarnings, planItems: planItems));
            var mutations = new List<PackageStoreMutationRequest>(planItems.Count);
            var acquisitions = new List<RegistryArtifactAcquisition>(planItems.Count);
            foreach (var resolution in resolved)
            {
                var selectedTargets = RuntimeRegistryContractMapper.ToRegistry(
                        resolution.Execution.Request.Packages)
                    .SelectMany(static change => change.DesiredTargets)
                    .Distinct()
                    .ToArray();
                foreach (var item in resolution.Plan.Items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!exactBindingsByPackageId.ContainsKey(item.PackageId))
                    {
                        throw new InvalidDataException(
                            $"Registry plan did not prepare exact execution-runtime bindings for package '{item.PackageId}'.");
                    }

                    if (item.ActionKind == RegistryPackageActionKinds.Keep)
                    {
                        continue;
                    }
                    if (item.ActionKind is not (
                        RegistryPackageActionKinds.PackageInstall
                        or RegistryPackageActionKinds.PackageUpdate))
                    {
                        throw new InvalidDataException(
                            $"Registry action '{item.ActionKind}' for package '{item.PackageId}' is not supported by package transactions.");
                    }

                    acquisitions.Add(new(resolution.Origin, item, selectedTargets, resolution.Plan.TrustedArtifactOrigins));
                }
            }
            logger.LogInformation("Resolved and bound {Count} Registry package changes in {ElapsedMs} ms",
                acquisitions.Count, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            uploads = await artifactDownloader.DownloadBatchAsync(acquisitions, progressId, events, cancellationToken);
            var nextUpload = 0;
            foreach (var resolution in resolved)
            {
                foreach (var item in resolution.Plan.Items)
                {
                    if (item.ActionKind == RegistryPackageActionKinds.Keep) continue;
                    var upload = uploads[nextUpload++];
                    uploadMetadataById.Add(
                        upload.UploadId,
                        new RegistryPackageUploadMetadata(
                            resolution.ProvenanceByPackageId[item.PackageId] with
                            {
                                SourceIdentity = item.PackageContentIdentity,
                                ProjectionFingerprint = PackageRuntimePrerequisiteService.ProjectionFingerprint(item),
                            },
                            item.Artifacts[0].ManifestSha256,
                            exactBindingsByPackageId[item.PackageId])
                        {
                            ResolutionPolicy = resolution.Plan.ResolutionPolicy,
                            Browser = upload.Browser,
                            AcquiredTargets = item.Artifacts.Where(artifact => artifact.Rid is not null)
                                .Select(artifact => new Sunder.Package.Format.SunderPackageTargetKey(artifact.Kind, artifact.Rid!)).ToArray(),
                        });
                    mutations.Add(new PackageStoreMutationRequest(
                        item.CurrentVersion is null ? PackageStoreMutationKind.Install : PackageStoreMutationKind.Upgrade,
                        item.CurrentVersion is null ? null : item.PackageId,
                        upload.UploadId,
                        resolution.Execution.Request.AllowDowngrade,
                        RequiresReinstall(
                            item.CurrentVersion,
                            item.Version ?? throw new InvalidDataException(
                                $"Registry action '{item.ActionKind}' for package '{item.PackageId}' does not identify package content."),
                            resolution.Execution.Request.Reinstall),
                        CapabilityConsent: providedCapabilityConsents?.FirstOrDefault(consent =>
                            string.Equals(consent.PackageId, item.PackageId, StringComparison.Ordinal))));
                }
            }
            artifactsPrepared = true;

            if (mutations.Count == 0 && metadata.Count == 0)
            {
                await ReconfirmResolutionAuthorityAsync(resolved, cancellationToken)
                    .ConfigureAwait(false);
                return ToResult(new RuntimeRegistryPackageChangeResult(
                    true,
                    RuntimeRegistryErrorCode.None,
                    "No package changes required.",
                    false,
                    false,
                    planWarnings,
                    [],
                    [],
                    planItems)
                {
                    CommittedStamp = installedPackages.Stamp,
                });
            }

            var stageStarted = Stopwatch.GetTimestamp();
            var stage = await installedPackages.StageRegistryAsync(
                new PackageStoreStageRequest(mutations),
                uploadMetadataById,
                expectedCatalog,
                cancellationToken, metadata);
            stageId = stage.StageId;
            logger.LogInformation("Registry staging took {ElapsedMs} ms", Stopwatch.GetElapsedTime(stageStarted).TotalMilliseconds);
            if (!stage.Success || stageId is null)
            {
                if (stageId is not null)
                {
                    await installedPackages.DiscardStageAsync(stageId, CancellationToken.None);
                    stageId = null;
                }
                var errors = stage.Errors
                    .DefaultIfEmpty(stage.OperationResult.Message ?? "Package transaction staging failed.")
                    .ToArray();
                return ToResult(new RuntimeRegistryPackageChangeResult(
                    false,
                    RuntimeRegistryErrorCode.Conflict,
                    errors[0],
                    false,
                    false,
                    planWarnings.Concat(stage.Warnings).ToArray(),
                    errors,
                    stage.ImpactedPackageIds,
                    planItems) { RuntimePrerequisites = stage.OperationResult.RuntimePrerequisites });
            }

            var commitStarted = Stopwatch.GetTimestamp();
            var commit = await installedPackages.CommitRegistryStageAsync(
                stageId,
                (_, token) => ReconfirmResolutionAuthorityAsync(resolved, token),
                cancellationToken,
                durableCommitStarted: progressId == Guid.Empty || events is null ? null : () =>
                    events.PublishDownloadProgress(new(progressId, 0, 0, acquisitions.Count, acquisitions.Count) { CommitStarted = true }));
            stageId = null;
            logger.LogInformation("Registry commit took {ElapsedMs} ms; total transaction {TotalMs} ms",
                Stopwatch.GetElapsedTime(commitStarted).TotalMilliseconds, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if (!commit.Success && commit.RuntimeSessionReconciliationPending)
            {
                applicationLifetime?.StopApplication();
            }
            var commitErrors = commit.Errors
                .DefaultIfEmpty(commit.Message ?? "Package transaction commit failed.")
                .ToArray();
            return ToResult(new RuntimeRegistryPackageChangeResult(
                commit.Success,
                commit.Success ? RuntimeRegistryErrorCode.None : RuntimeRegistryErrorCode.InternalError,
                commit.Message ?? (commit.Success
                    ? $"Applied {planItems.Count} package change(s)."
                    : commitErrors[0]),
                commit.RuntimeSessionApplied,
                commit.RequiresAppRestart,
                planWarnings.Concat(commit.Warnings).ToArray(),
                commit.Success ? [] : commitErrors,
                commit.ImpactedPackageIds,
                planItems)
            {
                CommittedStamp = commit.CommittedStamp,
                RuntimePrerequisites = commit.RuntimePrerequisites,
            });
        }
        catch (OperationCanceledException)
        {
            if (stageId is not null)
            {
                await installedPackages.DiscardStageAsync(stageId, CancellationToken.None);
            }
            throw;
        }
        catch (InvalidDataException exception)
        {
            if (stageId is not null)
            {
                await installedPackages.DiscardStageAsync(stageId, CancellationToken.None);
            }
            return ToResult(Failed(
                exception.Message,
                artifactsPrepared ? RuntimeRegistryErrorCode.Conflict : RuntimeRegistryErrorCode.ArtifactVerificationFailed,
                planWarnings,
                planItems: planItems));
        }
        catch (RegistryArtifactTooLargeException exception)
        {
            if (stageId is not null)
            {
                await installedPackages.DiscardStageAsync(stageId, CancellationToken.None);
            }
            return ToResult(Failed(
                exception.Message,
                RuntimeRegistryErrorCode.DownloadTooLarge,
                planWarnings,
                planItems: planItems));
        }
        catch (PackagePolicyDeniedException exception)
        {
            if (stageId is not null) await installedPackages.DiscardStageAsync(stageId, CancellationToken.None);
            return ToResult(Failed(exception.Code, exception.Code == PackagePolicyErrorCodes.PlanStale ? RuntimeRegistryErrorCode.StalePlan : RuntimeRegistryErrorCode.Conflict,
                planWarnings, planItems: planItems));
        }
        catch (Exception exception)
        {
            if (stageId is not null)
            {
                await installedPackages.DiscardStageAsync(stageId, CancellationToken.None);
            }
            if (exception is RuntimeRequiredProviderException) throw;
            logger.LogWarning("Registry package transaction failed: {ErrorType}", exception.GetType().Name);
            return ToResult(Failed(
                exception.Message,
                RegistryRequestErrorCode(exception),
                planWarnings,
                planItems: planItems));
        }
        finally
        {
            foreach (var upload in uploads)
            {
                upload.Discard(transferStore);
            }
        }
    }

    private async Task ReconfirmResolutionAuthorityAsync(
        IReadOnlyList<ResolvedPackageExecution> resolved,
        CancellationToken cancellationToken)
    {
        foreach (var original in resolved)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var expectedFingerprint = original.Plan.ResolutionFingerprint;
            var confirmation = await planResolver.ResolveForExecutionAsync(
                original.Execution.Request,
                expectedFingerprint,
                cancellationToken, updateTrackedTags: original.Execution.UpdateTrackedTags);
            var plan = confirmation.Plan;
            if (original.Execution.Request.ReviewDependents && OnlyStaleConflict(plan))
                throw new PackagePolicyDeniedException(PackagePolicyErrorCodes.PlanStale);
            if (!plan.Success || plan.Errors.Count != 0 || plan.Conflicts.Count != 0)
            {
                throw new InvalidDataException(PlanFailed([], plan).Message);
            }
            if (!ConfirmsExpectedPreview(plan, expectedFingerprint, timeProvider.GetUtcNow()))
            {
                if (original.Execution.Request.ReviewDependents) throw new PackagePolicyDeniedException(PackagePolicyErrorCodes.PlanStale);
                throw new InvalidDataException("Registry package staging is stale because its resolution authority could not be reconfirmed.");
            }
        }
    }

    private static PackageExecutionRequest EnsureProvenanceChangesAreMaterialized(
        PackageExecutionRequest execution,
        IReadOnlyDictionary<string, InstalledPackageRecord> installed)
    {
        if (execution.Request.Reinstall)
        {
            return execution;
        }

        var origin = RegistryOrigin.Normalize(execution.Request.RegistryOrigin).AbsoluteUri;
        foreach (var change in execution.Request.Packages)
        {
            if (!installed.TryGetValue(change.PackageId, out var package))
            {
                continue;
            }

            var provenance = package.Provenance;
            var includePrereleasePolicy = execution.IncludePrereleasePolicyByPackageId.TryGetValue(
                package.PackageId,
                out var persistedIncludePrerelease)
                ? persistedIncludePrerelease
                : execution.Request.IncludePrerelease;
            if (execution.AdoptedPackageIds.Contains(package.PackageId)
                || !execution.Request.ReviewDependents && provenance.SourceKind == InstalledPackageSourceKind.Registry
                && string.Equals(provenance.RegistryOrigin, origin, StringComparison.Ordinal)
                && (change.Version is null || change.Version == package.Version)
                && !SelectionMatches(provenance, change, includePrereleasePolicy))
            {
                return execution with
                {
                    Request = execution.Request with { Reinstall = true },
                };
            }
        }
        return execution;
    }

    internal static IReadOnlyDictionary<string, InstalledPackageProvenanceRecord> BuildProvenanceByPackageId(
        Uri origin,
        RuntimeRegistryPackageBatchRequest request,
        IReadOnlySet<string> adoptedPackageIds,
        IReadOnlyList<RegistryPackageInstallPlanItem> items,
        IReadOnlyDictionary<string, InstalledPackageRecord> installed,
        IReadOnlyDictionary<string, bool>? includePrereleasePolicyByPackageId = null)
    {
        Dictionary<string, RuntimeRegistryPackageChangeRequest> requested;
        try
        {
            requested = request.Packages.ToDictionary(
                change => change.PackageId,
                StringComparer.OrdinalIgnoreCase);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException(
                "A Registry package transaction cannot request the same package more than once.",
                exception);
        }

        var normalizedOrigin = origin.AbsoluteUri;
        var result = new Dictionary<string, InstalledPackageProvenanceRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            installed.TryGetValue(item.PackageId, out var current);
            if (current is null && item.CurrentVersion is not null
                || current is not null && !string.Equals(current.Version, item.CurrentVersion, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Registry plan state for package '{item.PackageId}' does not match the Runtime's installed catalog.");
            }

            requested.TryGetValue(item.PackageId, out var directRequest);
            var sourceAdoptionRequested = directRequest is not null
                && adoptedPackageIds.Contains(item.PackageId);
            var currentProvenance = current?.Provenance ?? InstalledPackageProvenanceRecord.Unknown;
            var sameRegistrySource = current is not null
                && currentProvenance.SourceKind == InstalledPackageSourceKind.Registry
                && string.Equals(currentProvenance.RegistryOrigin, normalizedOrigin, StringComparison.Ordinal)
                && string.Equals(currentProvenance.SourcePackageId, item.PackageId, StringComparison.Ordinal);
            if (current is not null && !sameRegistrySource && !sourceAdoptionRequested)
            {
                throw new InvalidDataException(
                    $"Package '{item.PackageId}' is managed by a different or unknown source. Explicit source adoption is required before replacing it from '{normalizedOrigin}'.");
            }
            if (directRequest is null
                && sameRegistrySource
                && currentProvenance.VersionPolicy == InstalledPackageVersionPolicy.ExplicitVersion
                && !string.Equals(current!.Version, item.Version, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Registry plan would change explicitly pinned package '{item.PackageId}' from version '{current.Version}' to '{item.Version}'.");
            }

            InstalledPackageProvenanceRecord provenance;
            if (directRequest is not null)
            {
                var includePrereleasePolicy = includePrereleasePolicyByPackageId is not null
                    && includePrereleasePolicyByPackageId.TryGetValue(item.PackageId, out var persistedIncludePrerelease)
                        ? persistedIncludePrerelease
                        : request.IncludePrerelease;
                provenance = CreateRegistryProvenance(
                    normalizedOrigin,
                    item,
                    directRequest,
                    includePrereleasePolicy);
            }
            else if (sameRegistrySource)
            {
                provenance = currentProvenance;
            }
            else
            {
                provenance = new InstalledPackageProvenanceRecord(
                    InstalledPackageSourceKind.Registry,
                    InstalledPackageVersionPolicy.TransitiveDependency,
                    normalizedOrigin,
                    item.PackageId,
                    SourceIdentity: new string('0', 64));
            }

            if (!result.TryAdd(item.PackageId, provenance))
            {
                throw new InvalidDataException($"Registry plan contains duplicate package '{item.PackageId}'.");
            }
        }
        return result;
    }

    private static InstalledPackageProvenanceRecord CreateRegistryProvenance(
        string origin,
        RegistryPackageInstallPlanItem item,
        RuntimeRegistryPackageChangeRequest request,
        bool includePrerelease)
    {
        if (!string.IsNullOrWhiteSpace(request.Version))
        {
            if (!string.Equals(request.Version, item.Version, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Registry resolved package '{item.PackageId}' to '{item.Version}' instead of explicitly requested version '{request.Version}'.");
            }
            return new InstalledPackageProvenanceRecord(
                InstalledPackageSourceKind.Registry,
                InstalledPackageVersionPolicy.ExplicitVersion,
                origin,
                item.PackageId,
                RequestedVersion: request.Version,
                SourceIdentity: new string('0', 64),
                IncludePrerelease: includePrerelease);
        }

        return new InstalledPackageProvenanceRecord(
            InstalledPackageSourceKind.Registry,
            InstalledPackageVersionPolicy.FollowTag,
            origin,
            item.PackageId,
            RequestedTag: string.IsNullOrWhiteSpace(request.Tag) ? "latest" : request.Tag.Trim(),
            VersionRange: request.VersionRange,
            SourceIdentity: new string('0', 64),
            IncludePrerelease: includePrerelease);
    }

    private static bool SelectionMatches(
        InstalledPackageProvenanceRecord provenance,
        RuntimeRegistryPackageChangeRequest request,
        bool includePrerelease)
        => provenance.IncludePrerelease == includePrerelease
           && (!string.IsNullOrWhiteSpace(request.Version)
               ? provenance.VersionPolicy == InstalledPackageVersionPolicy.ExplicitVersion
                 && string.Equals(provenance.RequestedVersion, request.Version, StringComparison.Ordinal)
               : provenance.VersionPolicy == InstalledPackageVersionPolicy.FollowTag
                 && string.Equals(
                     provenance.RequestedTag,
                     string.IsNullOrWhiteSpace(request.Tag) ? "latest" : request.Tag.Trim(),
                     StringComparison.Ordinal)
                 && string.Equals(provenance.VersionRange, request.VersionRange, StringComparison.Ordinal));

    private static void ValidateUniquePlanPackages(IReadOnlyList<ResolvedPackageExecution> resolved)
    {
        var originsByPackageId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var resolution in resolved)
        {
            foreach (var item in resolution.Plan.Items)
            {
                if (originsByPackageId.TryAdd(item.PackageId, resolution.Origin.AbsoluteUri))
                {
                    continue;
                }
                throw new InvalidDataException(
                    $"Package '{item.PackageId}' was selected by more than one Registry plan; no package changes were committed.");
            }
        }
    }

    private static RuntimeRegistryErrorCode RegistryRequestErrorCode(Exception error)
        => error switch
        {
            RuntimeStaleGenerationException => RuntimeRegistryErrorCode.StalePlan,
            RuntimeUploadLimitException => RuntimeRegistryErrorCode.DownloadTooLarge,
            HttpRequestException { StatusCode: HttpStatusCode.BadRequest } => RuntimeRegistryErrorCode.InvalidRequest,
            HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } => RuntimeRegistryErrorCode.AuthenticationRequired,
            HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => RuntimeRegistryErrorCode.Forbidden,
            HttpRequestException { StatusCode: HttpStatusCode.NotFound } => RuntimeRegistryErrorCode.NotFound,
            _ => RuntimeRegistryErrorCode.RegistryUnavailable,
        };

    private static RuntimeRegistryPackageChangeResult PlanFailed(
        IReadOnlyList<ResolvedPackageExecution> resolved,
        RegistryResolveInstallPlanResponse plan)
    {
        var runtimePlan = RuntimeRegistryContractMapper.ToRuntime(plan);
        var errors = plan.Errors
            .Concat(plan.Conflicts.Select(static conflict => string.IsNullOrWhiteSpace(conflict.Message)
                ? $"Package '{conflict.PackageId}' conflicts with the requested change."
                : conflict.Message))
            .DefaultIfEmpty("Package plan resolution failed.")
            .ToArray();
        return new RuntimeRegistryPackageChangeResult(
            false,
            RuntimeRegistryErrorCode.Conflict,
            errors[0],
            false,
            false,
            ResolvedWarnings(resolved)
                .Concat(plan.Warnings)
                .ToArray(),
            errors,
            [],
            ResolvedPlanItems(resolved)
                .Concat(runtimePlan.Items)
                .ToArray())
        {
            Conflicts = runtimePlan.Conflicts,
        };
    }

    private static RuntimeRegistryPackageChangeResult StalePreview(
        IReadOnlyList<ResolvedPackageExecution> resolved,
        RegistryResolveInstallPlanResponse plan)
    {
        var runtimePlan = RuntimeRegistryContractMapper.ToRuntime(plan);
        return Failed(
            StalePreviewMessage,
            RuntimeRegistryErrorCode.StalePlan,
            ResolvedWarnings(resolved)
                .Concat(plan.Warnings)
                .ToArray(),
            planItems: ResolvedPlanItems(resolved)
                .Concat(runtimePlan.Items)
                .ToArray(),
            conflicts: runtimePlan.Conflicts);
    }

    private static bool OnlyStaleConflict(RegistryResolveInstallPlanResponse plan)
        => plan.Errors.Count == 0 && plan.CompatibilityConflicts.Count == 0 && plan.Conflicts.Count > 0
            && plan.Conflicts.All(conflict => conflict.ErrorCode == PackagePolicyErrorCodes.PlanStale);

    private static bool ConfirmsExpectedPreview(
        RegistryResolveInstallPlanResponse plan,
        string expectedResolutionFingerprint,
        DateTimeOffset now)
        => plan.Success
           && plan.Errors.Count == 0
           && plan.Conflicts.Count == 0
           && string.Equals(
               plan.ResolutionFingerprint,
               expectedResolutionFingerprint,
               StringComparison.Ordinal)
           && plan.ExpiresAtUtc > now;

    private static IReadOnlyDictionary<(string Origin, bool IncludePrerelease), string> NormalizeExpectedPlans(
        IReadOnlyList<RuntimeRegistryPackagePlanExpectation> expectations)
    {
        var result = new Dictionary<(string Origin, bool IncludePrerelease), string>();
        foreach (var expectation in expectations)
        {
            if (expectation is null
                || !PackageSensitiveCapabilityPolicy.IsSha256(expectation.ExpectedResolutionFingerprint))
            {
                throw new ArgumentException(
                    "Expected Registry package plan fingerprints must be lower-case SHA-256 digests.");
            }
            var key = (
                RegistryOrigin.Normalize(expectation.RegistryOrigin).AbsoluteUri,
                expectation.IncludePrerelease);
            if (!result.TryAdd(key, expectation.ExpectedResolutionFingerprint))
            {
                throw new ArgumentException(
                    $"An expected Registry package plan is declared more than once for '{key.Item1}'.");
            }
        }
        return result;
    }

    private static bool ExpectedPlansMatchGroups(
        IReadOnlyDictionary<(string Origin, bool IncludePrerelease), string> expectedPlans,
        IEnumerable<(string Origin, bool IncludePrerelease)> groupKeys)
    {
        var actual = groupKeys
            .Select(static key => (RegistryOrigin.Normalize(key.Origin).AbsoluteUri, key.IncludePrerelease))
            .ToHashSet();
        return actual.Count == expectedPlans.Count && actual.SetEquals(expectedPlans.Keys);
    }

    private static IReadOnlyList<string> ResolvedWarnings(IReadOnlyList<ResolvedPackageExecution> resolved)
        => resolved.SelectMany(resolution => resolution.Plan.Warnings).ToArray();

    private static IReadOnlyList<RuntimeRegistryPackageInstallPlanItem> ResolvedPlanItems(
        IReadOnlyList<ResolvedPackageExecution> resolved)
        => RuntimeRegistryContractMapper.ToRuntime(
            resolved.SelectMany(resolution => resolution.Plan.Items).ToArray());

    private static RuntimeRegistryPackageChangeResult AddContext(
        RuntimeRegistryPackageChangeResult result,
        IReadOnlyList<string> warnings,
        IReadOnlyList<string> skippedPackageIds)
        => result with
        {
            Warnings = warnings.Concat(result.Warnings).ToArray(),
            SkippedPackageIds = skippedPackageIds
                .Concat(result.SkippedPackageIds)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(packageId => packageId, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
        };

    private static RuntimeRegistryPackageChangeResult WithMessage(
        RuntimeRegistryPackageChangeResult result,
        string message)
        => result with { Message = message };

    private static RuntimeRegistryPackageChangeResult Failed(
        string message,
        RuntimeRegistryErrorCode errorCode,
        IReadOnlyList<string>? warnings = null,
        IReadOnlyList<string>? errors = null,
        IReadOnlyList<RuntimeRegistryPackageInstallPlanItem>? planItems = null,
        IReadOnlyList<PackageCapabilityConsent>? requiredCapabilityConsents = null,
        IReadOnlyList<RuntimeRegistryPackageInstallPlanConflict>? conflicts = null)
        => new(
            false,
            errorCode,
            message,
            false,
            false,
            warnings ?? [],
            errors ?? [message],
            [],
            planItems ?? [],
            requiredCapabilityConsents ?? [])
        {
            Conflicts = conflicts ?? [],
        };

    internal static bool RequiresReinstall(string? currentVersion, string version, bool requested)
        => requested
           || currentVersion is not null
           && string.Equals(currentVersion, version, StringComparison.Ordinal);

    private sealed record PackageExecutionRequest(
        RuntimeRegistryPackageBatchRequest Request,
        IReadOnlySet<string> AdoptedPackageIds,
        IReadOnlyDictionary<string, bool> IncludePrereleasePolicyByPackageId,
        bool UpdateTrackedTags = false);

    private sealed record PackageUpdateSelection(
        RuntimeRegistryPackageChangeRequest Change,
        bool IncludePrereleasePolicy);

    private sealed record ResolvedPackageExecution(
        PackageExecutionRequest Execution,
        Uri Origin,
        RegistryResolveInstallPlanResponse Plan,
        IReadOnlyDictionary<string, InstalledPackageProvenanceRecord> ProvenanceByPackageId);

}
