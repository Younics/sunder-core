using Sunder.Package.Format;
using Sunder.Runtime.Contracts;

namespace Sunder.Runtime.Host.Services;

internal sealed class PackageStoreStageManager(
    InstalledPackageStore store,
    SunderPackageArchiveInstaller archiveInstaller,
    PackageLifecyclePolicyCache? packagePolicies = null)
{
    private readonly Dictionary<string, PendingStoreStage> _stages = new(StringComparer.Ordinal);
    private readonly object _sync = new();
    internal bool HasStages { get { lock (_sync) return _stages.Count > 0; } }

    internal async Task<PackageStoreStagePreparation> PrepareAsync(
        IReadOnlyList<PackageStoreChange> mutations,
        long catalogGeneration,
        LocalExecutionRuntimeBindingSnapshot? localBindingAuthority,
        CancellationToken cancellationToken)
    {
        if (mutations.Count == 0)
        {
            return new PackageStoreStagePreparation(
                null,
                PackageOperationResults.Failure("At least one package store mutation is required."));
        }

        var current = (await store.ListAsync(cancellationToken)).ToArray();
        var desired = current.ToDictionary(package => package.PackageId, StringComparer.OrdinalIgnoreCase);
        var prospective = current.ToDictionary(package => package.PackageId, StringComparer.OrdinalIgnoreCase);
        var prepared = new Dictionary<string, PreparedPackageArchiveMutation>(StringComparer.OrdinalIgnoreCase);
        var ownedArchives = new List<PreparedPackageArchiveMutation>();
        var mutatedPackageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var impacted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var messages = new List<string>();
        var packageMutations = mutations.OfType<PackageStoreMutation>().ToArray();
        var runtimeRebinds = mutations.OfType<PackageExecutionRuntimeRebindMutation>().ToArray();
        var registryMetadata = mutations.OfType<PackageRegistryMetadataMutation>().ToArray();
        if (packageMutations.Length + runtimeRebinds.Length + registryMetadata.Length != mutations.Count)
        {
            return new PackageStoreStagePreparation(
                null,
                PackageOperationResults.Failure("The package store change type is unsupported."));
        }

        try
        {
            foreach (var mutation in packageMutations.Where(IsArchiveMutation))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var selected = string.IsNullOrWhiteSpace(mutation.PackageId)
                    ? null
                    : desired.GetValueOrDefault(mutation.PackageId);
                var isUpgrade = mutation.Kind == PackageStoreMutationKind.Upgrade;
                var preparation = await archiveInstaller.PrepareAsync(
                    mutation.ArchiveFilePath ?? string.Empty,
                    selected?.IsEnabled ?? true,
                    cancellationToken,
                    mutation.Provenance,
                    mutation.ConsentManifestSha256,
                    mutation.RegistryProjectionTargets,
                    registryBrowser: mutation.RegistryBrowser);
                if (!preparation.Success || preparation.Mutation is null)
                {
                    return FailResult(preparation.Failure
                        ?? PackageOperationResults.Failure("Package archive staging failed."));
                }

                var archive = preparation.Mutation;
                ownedArchives.Add(archive);
                if (isUpgrade
                    && !string.Equals(archive.InstalledRecord.PackageId, mutation.PackageId, StringComparison.OrdinalIgnoreCase))
                {
                    return Fail($"Package archive '{archive.InstalledRecord.PackageId}' does not match selected package '{mutation.PackageId}'.");
                }

                if (isUpgrade && selected is null)
                {
                    return Fail($"Package '{mutation.PackageId}' is not installed.");
                }

                if (!isUpgrade && desired.ContainsKey(archive.InstalledRecord.PackageId))
                {
                    return Fail($"Package '{archive.InstalledRecord.PackageId}' is already installed.");
                }

                if (!mutatedPackageIds.Add(archive.InstalledRecord.PackageId))
                {
                    return Fail($"Package '{archive.InstalledRecord.PackageId}' is mutated more than once in the same transaction.");
                }

                var exactBindings = mutation.ExecutionRuntimeBindings;
                if (exactBindings is null && localBindingAuthority is not null)
                {
                    exactBindings = await localBindingAuthority.ResolveInstalledAsync(
                            archive.Manifest,
                            cancellationToken,
                            InstalledPackageProjection.Keys(archive.InstalledRecord))
                        .ConfigureAwait(false);
                }
                if (exactBindings is not null)
                {
                    archive = archive with
                    {
                        InstalledRecord = archive.InstalledRecord with
                        {
                            ExecutionRuntimeBindings = exactBindings,
                        },
                    };
                    try
                    {
                        RegistryPackagePlanResolver.ValidateRuntimeBindings(
                            archive.InstalledRecord,
                            archive.Manifest);
                    }
                    catch (InvalidDataException exception)
                    {
                        return Fail(exception.Message);
                    }
                }

                var consentError = PackageSensitiveCapabilityPolicy.AuthorizeCandidate(
                    archive,
                    selected,
                    mutation.CapabilityConsent,
                    out var capabilityGrants);
                if (consentError is not null)
                {
                    return Fail(consentError);
                }
                archive = archive with
                {
                    InstalledRecord = archive.InstalledRecord with
                    {
                        CapabilityGrants = capabilityGrants,
                        Compatibility = !PackageCompatibilityAuthority.NeedsEvidence(archive.Manifest) ? null
                            : mutation.ResolutionPolicy is { } resolution ? new InstalledPackageCompatibilityRecord(
                                InstalledPackagePolicyRecord.Subject(archive.InstalledRecord), RegistryActivePolicyClient.Origin(mutation.Provenance!.RegistryOrigin!), resolution)
                            : selected?.Compatibility is { } retained && retained.Package == InstalledPackagePolicyRecord.Subject(archive.InstalledRecord) ? retained : null,
                        LocalImports = selected?.LocalImports is { } imports && mutation.ResolutionPolicy is null
                            && selected.SourcePackageContentIdentity == archive.InstalledRecord.SourcePackageContentIdentity ? imports : null,
                    },
                };

                if (!prepared.TryAdd(archive.InstalledRecord.PackageId, archive))
                {
                    return Fail($"Package '{archive.InstalledRecord.PackageId}' is mutated by more than one archive in the same transaction.");
                }

                if (isUpgrade)
                {
                    var versionError = PackageStorePolicy.ValidateReplacementVersion(
                        selected!,
                        archive.InstalledRecord,
                        mutation.AllowDowngrade,
                        mutation.Reinstall);
                    if (versionError is not null)
                    {
                        return Fail(versionError);
                    }

                    archive = archive with
                    {
                        InstalledRecord = archive.InstalledRecord with
                        {
                            IsEnabled = selected!.IsEnabled,
                        },
                    };
                    prepared[archive.InstalledRecord.PackageId] = archive;
                    messages.Add($"Updated package '{archive.InstalledRecord.Name}' from {selected.Version} to {archive.InstalledRecord.Version}.");
                }
                else
                {
                    messages.Add($"Installed package '{archive.InstalledRecord.Name}' {archive.InstalledRecord.Version}.");
                }

                desired[archive.InstalledRecord.PackageId] = archive.InstalledRecord;
                prospective[archive.InstalledRecord.PackageId] = archive.InstalledRecord;
                impacted.Add(archive.InstalledRecord.PackageId);
            }

            foreach (var mutation in packageMutations.Where(mutation => !IsArchiveMutation(mutation)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(mutation.PackageId))
                {
                    return Fail("Package id is required.");
                }

                switch (mutation.Kind)
                {
                    case PackageStoreMutationKind.Enable:
                    case PackageStoreMutationKind.Disable:
                        if (!desired.TryGetValue(mutation.PackageId, out var package))
                        {
                            return Fail($"Package '{mutation.PackageId}' is not installed.");
                        }

                        var enabled = mutation.Kind == PackageStoreMutationKind.Enable;
                        if (package.IsEnabled == enabled)
                        {
                            messages.Add($"Package '{package.Name}' is already {(enabled ? "enabled" : "disabled")}.");
                            break;
                        }

                        desired[package.PackageId] = prospective[package.PackageId] = package with { IsEnabled = enabled, DependencySuspension = null };
                        impacted.Add(package.PackageId);
                        messages.Add($"{(enabled ? "Enabled" : "Disabled")} package '{package.Name}'.");
                        break;
                    case PackageStoreMutationKind.Uninstall:
                        if (!desired.TryGetValue(mutation.PackageId, out package))
                        {
                            return Fail($"Package '{mutation.PackageId}' is not installed.");
                        }

                        var uninstallPlan = PackageStorePolicy.CreateUninstallPlan(package.PackageId, desired.Values);
                        if (uninstallPlan.RequiresCascadeConsent && !mutation.AllowCascade)
                        {
                            return Fail(
                                $"Uninstalling package '{package.PackageId}' would also remove: {string.Join(", ", uninstallPlan.CascadingRemovals.Select(removal => removal.PackageId))}. Explicit cascade consent is required.");
                        }
                        if ((uninstallPlan.RequiresCascadeConsent || mutation.ConfirmationToken is not null)
                            && !string.Equals(
                                mutation.ConfirmationToken,
                                uninstallPlan.ConfirmationToken,
                                StringComparison.Ordinal))
                        {
                            return Fail(
                                $"The uninstall plan for package '{package.PackageId}' is missing or stale. Request a new uninstall plan before committing.");
                        }

                        var removalIds = uninstallPlan.ExpectedRemovalPackageIds;
                        foreach (var packageId in removalIds)
                        {
                            desired.Remove(packageId);
                            prospective.Remove(packageId);
                            impacted.Add(packageId);
                        }

                        messages.Add(removalIds.Count == 1
                            ? $"Uninstalled package '{package.Name}'."
                            : $"Uninstalled package '{package.Name}' and {removalIds.Count - 1} dependent package(s).");
                        break;
                    default:
                        return Fail($"Unsupported package store mutation kind '{mutation.Kind}'.");
                }
            }

            foreach (var update in runtimeRebinds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(update.PackageId)
                    || update.ExpectedPackage is null
                    || update.DesiredBindings is null)
                {
                    return Fail("An execution-runtime rebind is incomplete.");
                }
                if (!desired.TryGetValue(update.PackageId, out var package))
                {
                    return Fail($"Package '{update.PackageId}' is not installed.");
                }
                if (!mutatedPackageIds.Add(package.PackageId))
                {
                    return Fail($"Package '{package.PackageId}' is mutated more than once in the same transaction.");
                }
                if (!PackageStorePolicy.CatalogBindingsEqual([package], [update.ExpectedPackage]))
                {
                    return Fail($"Execution-runtime rebind for package '{package.PackageId}' is stale.");
                }
                if (package.ExecutionRuntimeBindings.SequenceEqual(update.DesiredBindings))
                {
                    return Fail($"Execution-runtime rebind for package '{package.PackageId}' does not change its exact binding.");
                }

                var validation = await store.ValidateProjectionAsync(package, cancellationToken);
                if (!validation.Success || validation.Manifest is null || validation.ContentIndex is null
                    || !PackageSessionPreparer.InventoryMatches(validation.ContentIndex, package.ContentInventory)
                    || !string.Equals(
                        PackageSessionPreparer.ComputeContentIdentity(package.InstallPath),
                        package.ContentIdentity,
                        StringComparison.Ordinal))
                {
                    return Fail(
                        $"Installed package '{package.PackageId}' cannot be rebound because its strict package content is invalid.");
                }

                var rebound = package with { ExecutionRuntimeBindings = update.DesiredBindings };
                try
                {
                    RegistryPackagePlanResolver.ValidateRuntimeBindings(rebound, validation.Manifest);
                }
                catch (InvalidDataException exception)
                {
                    return Fail(exception.Message);
                }

                desired[package.PackageId] = rebound;
                prospective[package.PackageId] = rebound;
                impacted.Add(package.PackageId);
                messages.Add($"Rebound package '{package.Name}' to its resolved execution runtime.");
            }

            foreach (var update in registryMetadata)
            {
                var id = update.Expected.PackageId;
                if (!desired.TryGetValue(id, out var existing) || !mutatedPackageIds.Add(id)
                    || !PackageStorePolicy.CatalogBindingsEqual([existing], [update.Expected]))
                    return Fail($"The reviewed change to '{id}' is stale.");
                desired[id] = prospective[id] = update.Desired with { Policy = existing.Policy };
                if (update.Desired.IsEnabled != existing.IsEnabled || update.Desired.Compatibility != update.Expected.Compatibility)
                    impacted.Add(id);
                messages.Add($"Updated package settings for '{id}'.");
            }
            IReadOnlyList<InstalledPackagePolicyRecord> policyAuthority = [];
            // Only a Registry acquisition has a distribution decision to confirm.
            // A local transaction never reauthorizes the rest of the installed catalog.
            var registryCandidates = prepared.Values.Select(archive => archive.InstalledRecord)
                .Where(package => package.Provenance.SourceKind == InstalledPackageSourceKind.Registry).ToArray();
            if (packagePolicies is not null && registryCandidates.Length > 0)
            {
                var captured = await packagePolicies.CaptureInstalledAsync(registryCandidates, cancellationToken);
                foreach (var package in captured)
                {
                    if (package.Policy is not { State: "Allowed", RegistryOrigin: { } origin } policy)
                        return Fail(package.Policy?.ErrorCode ?? Sunder.Registry.Contracts.PackagePolicyErrorCodes.PolicyRequired);
                    var authoritative = policy.Snapshots.Single(value => value.Origin == origin).Packages[RegistryActivePolicyClient.PackageKey(policy.Package)];
                    if (!PackagePolicyAdmission.Platforms(prepared[package.PackageId].Manifest).SequenceEqual(authoritative.Decision.PlatformDependencies))
                    {
                        return Fail("Package platform provenance differs from its authoritative policy.");
                    }
                }
                policyAuthority = captured.Select(package => package.Policy!).ToArray();
            }
            // A damaged object can belong to multiple releases. Validate every
            // retained owner against the proposed bytes before committing a repair.
            var validateGraph = registryMetadata.Length > 0 || desired.Values.Any(package => package.Compatibility is not null || package.LocalImports is not null || package.DependencySuspension is not null)
                || prepared.Values.Any(archive => PackageCompatibilityAuthority.NeedsEvidence(archive.Manifest));
            var graphSources = new List<RuntimePackageSource>();
            if (validateGraph || packageMutations.Any(mutation => mutation.Reinstall))
            {
                var replacements = new Dictionary<InstalledPackageContentRecord, string>();
                foreach (var (id, candidate) in prepared)
                {
                    if (!desired.ContainsKey(id) || candidate is not { Manifest.Ui: not null, BrowserStagingDirectory: { } root }) continue;
                    foreach (var row in LocalBrowserProjectionStore.Objects(candidate.InstalledRecord))
                        replacements.TryAdd(row, Path.Combine(root, row.Sha256));
                }
                foreach (var package in desired.Values)
                {
                    prepared.TryGetValue(package.PackageId, out var archive);
                    if (!validateGraph && (archive is not null || !LocalBrowserProjectionStore.Objects(package).Any(replacements.ContainsKey))) continue;
                    var manifest = archive?.Manifest ?? await store.VerifyRetainedManifestAsync(package, cancellationToken, replacements);
                    if (!validateGraph) continue;
                    var source = PackagePolicyAdmission.WithProvenance(new(package.PackageId, PackageSourceKind.Installed, archive?.StagingPath ?? package.InstallPath,
                        ContentIdentity: package.ContentIdentity, Manifest: manifest,
                        ContentIndex: new(1, package.ContentInventory.Select(value => new SunderPackageContentIndexEntry(value.Path, value.Sha256, value.Size)).ToArray())), package);
                    graphSources.Add(source);
                }
            }
            if (validateGraph)
            {
                var graph = graphSources.ToDictionary(source => source.PackageId, StringComparer.Ordinal);
                var enabledSources = graphSources.Where(source => desired[source.PackageId].IsEnabled)
                    .ToDictionary(source => source.PackageId, StringComparer.Ordinal);
                for (var index = 0; index < graphSources.Count; index++)
                {
                    var source = graphSources[index];
                    if (desired[source.PackageId].Provenance.SourceKind != InstalledPackageSourceKind.LocalArchive
                        || source.Compatibility is not null || !PackageCompatibilityAuthority.NeedsEvidence(source.Manifest!)) continue;
                    var imports = source.DevelopmentImports ?? await LocalArchiveImportEvidence.ReadAsync(source, graph, archiveInstaller.Paths, cancellationToken);
                    graphSources[index] = PackageCompatibilityAuthority.ResolveLocalDependencies(source with { DevelopmentImports = imports }, enabledSources);
                }
                var remainingBlockers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                void ReportBlocker(string consumer, string dependency, string message)
                {
                    if (desired[consumer].DependencySuspension?.Blockers.Contains(dependency, StringComparer.Ordinal) != true)
                        throw new InvalidDataException(message);
                    if (!remainingBlockers.TryGetValue(consumer, out var blockers)) remainingBlockers.Add(consumer, blockers = []);
                    blockers.Add(dependency);
                }
                PackageCompatibilityAuthority.ValidateGraph(graphSources, ReportBlocker);
                foreach (var source in graphSources)
                {
                    var previous = desired[source.PackageId];
                    var dependencies = PackageCompatibilityAuthority.EffectiveDependencies(source)
                        .Select(value => new InstalledPackageDependencyRecord(value.PackageId, value.VersionRange)).ToArray();
                    if (!previous.DependsOn.SequenceEqual(dependencies)) impacted.Add(source.PackageId);
                    var package = previous with { LocalImports = source.DevelopmentImports, DependsOn = dependencies };
                    if (package.DependencySuspension is { } suspension)
                    {
                        foreach (var edge in package.DependsOn.Where(edge => suspension.Blockers.Contains(edge.PackageId, StringComparer.Ordinal)))
                        {
                            if (!desired.TryGetValue(edge.PackageId, out var owner) || !owner.IsEnabled
                                || !Sunder.Sdk.Packaging.PackageVersionRange.IsSatisfiedBy(owner.Version, edge.VersionRange))
                                ReportBlocker(package.PackageId, edge.PackageId, "Required dependency is unavailable.");
                        }
                        var previousBlockers = current.FirstOrDefault(value => value.PackageId == package.PackageId)?.DependencySuspension?.Blockers ?? [];
                        if (suspension.Blockers.Except(previousBlockers).Any(id => remainingBlockers.GetValueOrDefault(package.PackageId)?.Contains(id) != true))
                            return Fail($"The reviewed suspension for '{package.PackageId}' does not match its required dependencies.");
                        package = package with { DependencySuspension = remainingBlockers.TryGetValue(package.PackageId, out var remaining)
                            ? suspension with { Blockers = remaining.Order(StringComparer.Ordinal).ToArray() } : null };
                    }
                    desired[source.PackageId] = prospective[source.PackageId] = package;
                    if (prepared.TryGetValue(source.PackageId, out var archive)) prepared[source.PackageId] = archive with { InstalledRecord = package };
                }
            }
            var desiredPackages = desired.Values.OrderBy(package => package.PackageId, StringComparer.OrdinalIgnoreCase).ToArray();
            var validationErrors = PackageStorePolicy.ValidateCatalog(store, desiredPackages);
            if (validationErrors.Count > 0)
            {
                return FailResult(PackageOperationResults.Failure(validationErrors[0], validationErrors));
            }

            foreach (var replacedPackageId in prepared.Keys.Where(packageId => !desired.ContainsKey(packageId)))
            {
                Cleanup([prepared[replacedPackageId]]);
            }

            // A dependent can be affected by its owner's upgrade without itself
            // being installed, replaced, enabled, rebound or otherwise changed.
            mutatedPackageIds.UnionWith(impacted);
            PackageStorePolicy.AddImpactedDependents(impacted, desiredPackages);
            var removedPackageIds = current
                .Where(package => !desired.ContainsKey(package.PackageId))
                .Select(package => package.PackageId)
                .OrderBy(packageId => packageId, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var result = PackageOperationResults.Success(
                PackageStorePolicy.BuildMessage(messages, impacted.Count),
                impactedPackageIds: impacted.OrderBy(packageId => packageId, StringComparer.OrdinalIgnoreCase).ToArray(),
                removedPackageIds: removedPackageIds);
            var stageId = Guid.NewGuid().ToString("N");
            var stage = new PendingStoreStage(
                stageId,
                current,
                desiredPackages,
                prospective.Values.OrderBy(package => package.PackageId, StringComparer.OrdinalIgnoreCase).ToArray(),
                prepared.Values.Where(archive => desired.ContainsKey(archive.InstalledRecord.PackageId)).ToArray(),
                result,
                catalogGeneration,
                localBindingAuthority,
                policyAuthority);
            lock (_sync)
            {
                _stages.Add(stageId, stage);
            }

            return new PackageStoreStagePreparation(
                new PackageStorePreparedStage(
                    stageId,
                    stage.ProspectivePackages,
                    stage.PreparedArchives.ToDictionary(
                        static archive => archive.InstalledRecord.PackageId,
                        static archive => archive.StagingPath,
                        StringComparer.OrdinalIgnoreCase),
                    mutatedPackageIds,
                    result,
                    catalogGeneration),
                null);
        }
        catch
        {
            Cleanup(ownedArchives);
            throw;
        }

        PackageStoreStagePreparation Fail(string message) => FailResult(PackageOperationResults.Failure(message));

        PackageStoreStagePreparation FailResult(PackageOperationResult failure)
        {
            Cleanup(ownedArchives);
            return new PackageStoreStagePreparation(null, failure);
        }
    }

    internal bool TryTake(string stageId, out PendingStoreStage stage)
    {
        lock (_sync)
        {
            return _stages.Remove(stageId, out stage!);
        }
    }

    internal bool TryGet(string stageId, out PendingStoreStage stage)
    {
        lock (_sync)
        {
            return _stages.TryGetValue(stageId, out stage!);
        }
    }

    internal async Task<bool> DiscardAsync(string stageId)
    {
        if (!TryTake(stageId, out var stage))
        {
            return false;
        }

        Cleanup(stage.PreparedArchives);
        if (stage.LocalBindingAuthority is not null)
        {
            await stage.LocalBindingAuthority.DisposeAsync().ConfigureAwait(false);
        }
        return true;
    }

    internal async Task<IReadOnlyList<string>> DiscardAllAsync()
    {
        PendingStoreStage[] stages;
        lock (_sync)
        {
            stages = _stages.Values.ToArray();
            _stages.Clear();
        }

        foreach (var stage in stages)
        {
            Cleanup(stage.PreparedArchives);
            if (stage.LocalBindingAuthority is not null)
            {
                await stage.LocalBindingAuthority.DisposeAsync().ConfigureAwait(false);
            }
        }
        return Array.AsReadOnly(stages.Select(static stage => stage.StageId).ToArray());
    }

    internal IReadOnlyList<InstalledPackageRecord> CaptureGarbageCollectionAuthority()
    {
        lock (_sync)
        {
            return Array.AsReadOnly(_stages.Values
                .SelectMany(static stage => stage.PreviousPackages.Concat(stage.DesiredPackages))
                .ToArray());
        }
    }

    internal static void Cleanup(IEnumerable<PreparedPackageArchiveMutation> archives)
    {
        foreach (var archive in archives)
        {
            SunderPackageArchiveInstaller.TryDeleteDirectory(archive.StagingPath);
            SunderPackageArchiveInstaller.TryDeleteDirectory(archive.BrowserStagingDirectory);
        }
    }

    private static bool IsArchiveMutation(PackageStoreMutation mutation) =>
        mutation.Kind is PackageStoreMutationKind.Install or PackageStoreMutationKind.Upgrade;

}
