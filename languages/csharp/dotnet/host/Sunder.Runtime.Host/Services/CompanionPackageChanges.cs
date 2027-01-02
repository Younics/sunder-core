using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Packaging;
using static Sunder.Runtime.Host.Services.ExecutionRuntimeManagementSupport;
using static Sunder.Runtime.Host.Services.CompanionDecision;
using Request = Sunder.Runtime.Contracts.RuntimeCompanionManagementRequest;

namespace Sunder.Runtime.Host.Services;

// Build a review from the same Host services as local package management.
// Keep all authority (immutable source selection, runtime plans, permissions,
// uninstall token) in the closure on this worker, never in a client reply.
internal sealed class CompanionPackageChanges(InstalledPackageStore installed, InstalledPackageLifecycleService lifecycle,
    RegistryPackageChangeOrchestrator registry, ExecutionRuntimeInstallationService runtimes,
    CompanionMarketplace marketplace, CompanionMarketplaceOrigin origin)
{
    internal Task<CompanionDecision> PreviewAsync(Request request, CancellationToken token)
        => GuardReviewAsync((catalog, fingerprint, ct) => PrepareAsync(request, catalog, fingerprint, ct), token);

    internal Task<CompanionDecision> StackAsync(SavedStack stack, RuntimeStackLibrary library, CancellationToken token)
        => GuardReviewAsync(async (catalog, _, ct) =>
        {
            var manifest = await library.InspectAsync(stack, lifecycle.Stamp.SessionGeneration, ct);
            if (manifest.Packages is not { Count: > 0 } requirements)
                return new("No packages required", "Review setup to apply the Stack.");
            var address = origin.Address.AbsoluteUri;
            if (catalog.Any(p => requirements.Any(r => r.PackageId == p.PackageId)
                && (p.Provenance.SourceKind != InstalledPackageSourceKind.Registry || p.Provenance.RegistryOrigin != address)))
                return Error("A package has another source. Review it in Installed or use the active packages for setup.");
            var batch = new RuntimeRegistryPackageBatchRequest(address, requirements.Select(r =>
                new RuntimeRegistryPackageChangeRequest(r.PackageId!, null, [], r.InstallTag,
                    string.IsNullOrWhiteSpace(r.MinimumVersion) ? ">=0.0.0-0" : $">={r.MinimumVersion}", r.Required != false)).ToArray())
                { ReviewDependents = true, IncludeQueueReview = true };
            var preview = await registry.ResolveAsync(batch, ct);
            if (!preview.Success || preview.Conflicts.Count != 0 || preview.CompatibilityConflicts.Count != 0
                || preview.Errors.Count != 0 || !IsHash(preview.ResolutionFingerprint) || preview.QueueReview is null
                || requirements.Any(r => r.Required != false && !preview.Items.Any(i => i.PackageId == r.PackageId)))
                return Error("The Host couldn’t resolve the Stack’s package requirements.");
            var review = Review("Review Stack packages", [new(address, false, preview.ResolutionFingerprint)], preview.Items,
                preview.RequiredCapabilityConsents, preview.QueueReview, preview.RuntimePrerequisites,
                (expectation, cancellation) => registry.ExecuteAsync(batch with
                {
                    ProgressId = Guid.NewGuid(),
                    ExpectedResolutionFingerprint = preview.ResolutionFingerprint,
                    CapabilityConsents = preview.RequiredCapabilityConsents,
                    RuntimePrerequisiteExpectation = expectation,
                }, cancellation));
            if (review.Apply is not { } apply) return review;
            return review with
            {
                Description = $"{stack.Id}\nPackages stay installed if you skip setup or setup fails.\n\n{review.Description}",
                Apply = async cancellation =>
                {
                    if (await library.FindAsync(stack.Id, cancellation) != stack) return Changed();
                    return await apply(cancellation);
                },
            };
        }, token);

    private async Task<CompanionDecision> GuardReviewAsync(
        Func<IReadOnlyList<InstalledPackageRecord>, string, CancellationToken, Task<CompanionDecision>> prepare,
        CancellationToken token)
    {
        var catalog = await installed.ListAsync(token);
        var stamp = lifecycle.Stamp;
        var fingerprint = PackageStorePolicy.ReviewFingerprint(catalog);
        var decision = await prepare(catalog, fingerprint, token);
        if (decision.Apply is not { } apply) return decision;
        return decision with
        {
            Apply = async cancellation =>
            {
                if (stamp != lifecycle.Stamp || fingerprint != PackageStorePolicy.ReviewFingerprint(await installed.ListAsync(cancellation)))
                    return Changed();
                // A runtime download has its own persistent effect. Verify the
                // package selection before starting one, as well as at commit.
                if (decision.DownloadReview is not null)
                {
                    var refreshed = await prepare(catalog, fingerprint, cancellation);
                    if (refreshed.DownloadReview != decision.DownloadReview || refreshed.Description != decision.Description
                        || refreshed.Apply is null || stamp != lifecycle.Stamp) return Changed();
                    return await refreshed.Apply(cancellation);
                }
                cancellation.ThrowIfCancellationRequested();
                return await apply(cancellation);
            },
        };
    }

    private Task<CompanionDecision> PrepareAsync(Request request, IReadOnlyList<InstalledPackageRecord> catalog,
        string fingerprint, CancellationToken token)
    {
        var current = catalog.SingleOrDefault(p => p.PackageId == request.Id);
        return request.Operation switch
        {
            "install" or "track" => InstallAsync(request, current, token),
            "update-all" => catalog.Count == 0
                ? Task.FromResult(new CompanionDecision("No packages installed", "Use Marketplace to install packages."))
                : UpdateAsync(null, token),
            _ when current is null || current.Version != request.Version => Task.FromResult(Changed()),
            "enable" or "disable" => Task.FromResult(Toggle(current, catalog, request.Operation == "enable", fingerprint)),
            "uninstall" => Task.FromResult(Remove(current, catalog)),
            "update" => UpdateAsync(current, token),
            "adopt" => AdoptAsync(current, token),
            _ => throw new InvalidDataException(),
        };
    }

    private CompanionDecision Toggle(InstalledPackageRecord current, IReadOnlyList<InstalledPackageRecord> catalog,
        bool enable, string fingerprint)
    {
        if (current.IsEnabled == enable) return Changed();
        var dependents = new HashSet<string>(StringComparer.Ordinal) { current.PackageId };
        PackageStorePolicy.AddImpactedDependents(dependents, catalog);
        dependents.Remove(current.PackageId);
        var description = $"{current.PackageId} {current.Version}\n" + (enable
            ? "The Host can run this package with its existing permissions." : "The Host will stop this package and close its views.");
        var native = enable && PackageSensitiveCapabilityPolicy.GetEffectiveCapabilities(current).Contains(SunderPackageFormat.NativeWorkerV1Capability);
        if (native) description += $"\n{NativeWarning}\nPackage content: {current.SourcePackageContentIdentity}";
        if (enable)
            foreach (var grant in current.CapabilityGrants) description += $"\nPermission: {grant.Capability}";
        if (dependents.Count != 0) description += "\nAffected dependents: " + string.Join(", ", dependents.Order(StringComparer.Ordinal));
        return new(enable ? "Enable package" : "Disable package", description, async token =>
        {
            var applied = await lifecycle.SetEnabledAsync(current.PackageId, enable, token, fingerprint);
            return Outcome(applied.Success, applied.RequiresAppRestart, applied.RuntimeSessionApplied);
        }) { RequiresDesktop = native };
    }

    private CompanionDecision Remove(InstalledPackageRecord current, IReadOnlyList<InstalledPackageRecord> catalog)
    {
        var plan = PackageStorePolicy.CreateUninstallPlan(current.PackageId, catalog);
        var removals = plan.DirectRemovals.Concat(plan.CascadingRemovals).Select(p => $"{p.PackageId} {p.Version}");
        return new(plan.RequiresCascadeConsent ? "Remove package and dependents" : "Uninstall package",
            $"Remove from this Host and close all views:\n{string.Join('\n', removals)}\n\nPackage data will be kept.", async token =>
            {
                var applied = await lifecycle.UninstallAsync(plan.PackageId, new(plan.RequiresCascadeConsent, plan.ConfirmationToken), token);
                return Outcome(applied.Success, applied.RequiresAppRestart, applied.RuntimeSessionApplied);
            });
    }

    private async Task<CompanionDecision> InstallAsync(Request request, InstalledPackageRecord? current, CancellationToken token)
    {
        var id = request.Id!;
        var address = origin.Address.AbsoluteUri;
        if (current is not null && (current.Provenance.SourceKind != InstalledPackageSourceKind.Registry
            || current.Provenance.RegistryOrigin != address))
            return Error("This package has another source. Review its source in Installed first.");
        var details = await marketplace.PackageAsync(id, token);
        var version = details.Versions.SingleOrDefault(v => v.Version == request.Version);
        var follow = request.Operation == "track";
        if (version is null || !CompanionMarketplace.CanInstall(details, version)
            || follow && (details.DeviceCompatibility?.LatestTagVersion != request.Version
                || current?.Provenance.VersionPolicy == InstalledPackageVersionPolicy.ExplicitVersion)) return Changed();
        var downgrade = current is not null && SemanticVersion.Parse(version.Version)
            .ComparePrecedenceTo(SemanticVersion.Parse(current.Version)) < 0;
        var reinstall = current?.Version == version.Version;
        var selection = new RuntimeRegistryPackageChangeRequest(id, follow ? null : version.Version, [], follow ? "latest" : null,
            follow && current?.Provenance.RequestedTag == "latest" ? current.Provenance.VersionRange : null);
        var batch = new RuntimeRegistryPackageBatchRequest(address, [selection], current?.Provenance.IncludePrerelease == true,
            AllowDowngrade: downgrade, Reinstall: reinstall)
            { ReviewDependents = true, IncludeQueueReview = true };
        var preview = await registry.ResolveAsync(batch, token);
        if (!preview.Success || preview.Conflicts.Count != 0 || preview.CompatibilityConflicts.Count != 0 || preview.Errors.Count != 0)
            return Error("This version cannot be installed with the current dependencies and policy.");
        if (!IsHash(preview.ResolutionFingerprint) || preview.QueueReview is null
            || preview.Items.SingleOrDefault(p => p.PackageId == id) is not { } root
            || root.Version != version.Version || root.CurrentVersion != current?.Version) return Changed();
        var title = (downgrade, reinstall, follow) switch
        {
            (true, _, true) => "Downgrade and follow latest",
            (true, _, false) => "Downgrade and pin version",
            (_, true, true) => "Reinstall and follow latest",
            (_, true, false) => "Reinstall and pin version",
            (_, _, true) => "Install and follow latest",
            _ => "Pin exact package version",
        };
        return Review(title,
            [new(address, batch.IncludePrerelease, preview.ResolutionFingerprint)], preview.Items,
            preview.RequiredCapabilityConsents, preview.QueueReview, preview.RuntimePrerequisites,
            (expectation, ct) => registry.ExecuteAsync(batch with
            {
                ProgressId = Guid.NewGuid(),
                ExpectedResolutionFingerprint = preview.ResolutionFingerprint,
                CapabilityConsents = preview.RequiredCapabilityConsents,
                RuntimePrerequisiteExpectation = expectation,
            }, ct));
    }

    private async Task<CompanionDecision> UpdateAsync(InstalledPackageRecord? current, CancellationToken token)
    {
        var request = new RuntimeRegistryUpdateRequest(PackageId: current?.PackageId, DryRun: true)
            { ReviewDependents = true, IncludeQueueReview = true };
        var preview = await registry.UpdateAsync(request, token);
        if (!CanReview(preview)) return Error("The Host could not resolve these updates. Check package sources and dependencies.");
        if (preview.PlanItems.All(item => item.ActionKind == RegistryPackageActionKinds.Keep))
            return new("No updates available", "Only eligible packages that follow a Registry tag can be updated.");
        if (preview.QueueReview is not { } evidence || preview.PlanExpectations.Count == 0) return Changed();
        var roots = evidence.Packages.Where(p => p.Requested).Select(p => p.PackageId).ToArray();
        if (roots.Length == 0 || current is not null && !roots.Contains(current.PackageId)) return Changed();
        return Review("Review package updates", preview.PlanExpectations, preview.PlanItems,
            preview.RequiredCapabilityConsents, evidence, preview.RuntimePrerequisites, (expectation, ct) =>
                registry.UpdateAsync(request with
                {
                    ProgressId = Guid.NewGuid(), DryRun = false,
                    ReviewedRoots = current is null ? roots : null,
                    ExpectedPlans = preview.PlanExpectations,
                    CapabilityConsents = preview.RequiredCapabilityConsents,
                    RuntimePrerequisiteExpectation = expectation,
                }, ct));
    }

    private async Task<CompanionDecision> AdoptAsync(InstalledPackageRecord current, CancellationToken token)
    {
        if (current.Provenance.SourceKind is not (InstalledPackageSourceKind.LocalArchive or InstalledPackageSourceKind.Unknown))
            return Changed();
        var address = origin.Address.AbsoluteUri;
        var request = new RuntimeRegistrySourceAdoptionRequest(current.PackageId, address, Tag: "latest", DryRun: true);
        var preview = await registry.AdoptSourceAsync(request, token, reviewDependents: true);
        if (!CanReview(preview) || preview.PlanExpectations is not [var source] || source.RegistryOrigin != address
            || source.IncludePrerelease || !preview.PlanItems.Any(p => p.PackageId == current.PackageId))
            return Error("The Host could not verify this Registry as a replacement source.");
        return Review("Replace source and follow latest", [source], preview.PlanItems, preview.RequiredCapabilityConsents,
            preview.QueueReview, preview.RuntimePrerequisites, (expectation, ct) =>
                registry.AdoptSourceAsync(request with
                {
                    ProgressId = Guid.NewGuid(), Confirm = true, DryRun = false,
                    ExpectedResolutionFingerprint = source.ExpectedResolutionFingerprint,
                    CapabilityConsents = preview.RequiredCapabilityConsents,
                    RuntimePrerequisiteExpectation = expectation,
                }, ct, reviewDependents: true));
    }

    private static bool CanReview(RuntimeRegistryPackageChangeResult preview)
        => (preview.Success || preview.ErrorCode == RuntimeRegistryErrorCode.RuntimePrerequisitesRequired)
           && preview.Conflicts.Count == 0 && preview.PlanExpectations.All(p => IsHash(p.ExpectedResolutionFingerprint));

    private const string NativeWarning = "This executable runs with your Host account’s access. Process supervision provides no sandbox.";

    private CompanionDecision Review(string title, IReadOnlyList<RuntimeRegistryPackagePlanExpectation> selections,
        IReadOnlyList<RuntimeRegistryPackageInstallPlanItem> packages, IReadOnlyList<PackageCapabilityConsent> grants,
        RuntimeRegistryQueueReview? evidence, RuntimePackageRuntimePrerequisitePlan? plan,
        Func<RuntimePackageRuntimePrerequisiteExpectation, CancellationToken, Task<RuntimeRegistryPackageChangeResult>> apply)
    {
        if (plan is not { Success: true } || !IsHash(plan.SourceFingerprint) || plan.Rid != Rid || evidence is null)
            return Changed();
        var lines = new List<string> { "Packages can run code on the Host." };
        var native = grants.Any(g => g.Capabilities.Contains(SunderPackageFormat.NativeWorkerV1Capability, StringComparer.Ordinal));
        foreach (var address in selections.Select(s => s.RegistryOrigin).Distinct(StringComparer.Ordinal))
            lines.Add($"Registry: {RegistryOrigin.Normalize(address).AbsoluteUri}");
        foreach (var p in packages)
        {
            var action = p.ActionKind switch
            {
                RegistryPackageActionKinds.Keep => "Keep", RegistryPackageActionKinds.PackageInstall => "Install",
                RegistryPackageActionKinds.PackageUpdate when p.CurrentVersion == p.Version => "Reinstall",
                RegistryPackageActionKinds.PackageUpdate => "Update", RegistryPackageActionKinds.PackageRemove => "Remove",
                _ => throw new InvalidDataException(),
            };
            var change = p.CurrentVersion is null || p.CurrentVersion == p.Version ? "" : p.CurrentVersion + " → ";
            lines.Add($"{action} {p.PackageId} {change}{p.Version}");
            if (p.ActionKind is RegistryPackageActionKinds.PackageInstall or RegistryPackageActionKinds.PackageUpdate
                && p.Targets.Any(t => t.Kind == SunderPackageFormat.NativeWorkerTargetKind))
            {
                native = true;
                lines.Add($"Native Worker · {plan.Rid}\n{NativeWarning}\nPackage content: {p.PackageContentIdentity}");
            }
            if (p.DeprecatedMessage is not null) lines.Add("Warning: this release is deprecated.");
        }
        var bytes = packages.Where(p => p.ActionKind != RegistryPackageActionKinds.Keep).SelectMany(p => p.Artifacts).Sum(a => a.Size);
        lines.Add($"Package downloads: {bytes:N0} bytes");
        foreach (var impact in evidence.Impacts) lines.Add(impact.Description);
        foreach (var consent in grants)
            foreach (var capability in consent.Capabilities)
                lines.Add($"Allow {consent.PackageId} {consent.PackageVersion}: {capability}");
        var downloads = new Dictionary<RuntimeExecutionRuntimeIdentity, RuntimeExecutionRuntimePlanConfirmation>();
        foreach (var item in plan.Requirements.Where(r => !r.Satisfied))
        {
            if (item.Installation is not { Success: true, Plan: { } installation, Resolution: { } resolution })
                return Error("A required runtime is unavailable for this Host.");
            var identity = resolution.Artifact.Identity;
            if (!downloads.TryAdd(identity, new(installation.PlanId, installation.Fingerprint))) continue;
            var size = resolution.DownloadSize is { } length ? $"{length:N0} bytes" : "unknown size";
            lines.Add($"Download and retain {identity.RuntimeId} {identity.VendorVersion} ({identity.Rid}) from {identity.SourceId} · {size}");
        }
        if (downloads.Count != 0) lines.Add("These runtimes remain installed even if the package change fails.");
        return new(title, string.Join('\n', lines), async token =>
        {
            foreach (var download in downloads.Values)
            {
                token.ThrowIfCancellationRequested();
                if (!(await runtimes.ApplyAsync(download, token)).Success)
                    return Error("The required runtime could not be installed. Review package prerequisites again.");
            }
            token.ThrowIfCancellationRequested();
            var result = await apply(new(plan.SourceFingerprint, plan.Rid), token);
            if (result.ErrorCode == RuntimeRegistryErrorCode.StalePlan) return Changed();
            return Outcome(result.Success, result.RequiresAppRestart, result.RuntimeSessionApplied);
        }, DownloadReview: downloads.Count == 0 ? null : Hash(new
        {
            selections, evidence, grants, plan.SourceFingerprint, plan.Rid,
            RuntimeSelections = plan.Requirements.Select(r => r.Installation?.Resolution?.ResolutionFingerprint),
        })) { RequiresDesktop = native };
    }

    private static CompanionDecision Changed() => Error("The selection changed. Refresh packages and review the current plan.");

    private static CompanionDecision Outcome(bool success, bool restart, bool applied)
        => !success ? Error("The Host could not complete the change. Check Installed before trying again.")
            : new("Packages changed", restart ? "Restart the local Desktop to finish applying the changes."
                : applied ? "The Host applied your changes." : "The catalog was saved. The running session has not applied the change yet.");
}
