using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Sunder.Package.Format;
using Sunder.Package.Hosting;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Packaging;

namespace Sunder.Runtime.Host.Services;

internal sealed class RegistryPackagePlanResolver(
    RegistryHttpClient registryClient,
    InstalledPackageStore installedPackages,
    ILogger<RegistryPackagePlanResolver> logger,
    TimeProvider timeProvider,
    RegistryPackagePolicySynchronizer? policySynchronizer = null)
{
    private static readonly TimeSpan MaximumRateLimitWait = TimeSpan.FromMinutes(1);

    public async Task<RegistryPackagePlanResolution> ResolveAsync(
        RuntimeRegistryPackageBatchRequest request,
        CancellationToken cancellationToken, IReadOnlyList<InstalledPackageRecord>? catalog = null)
    {
        var origin = RegistryOrigin.Normalize(request.RegistryOrigin);
        try
        {
            return await ResolveForExecutionAsync(request, request.ExpectedResolutionFingerprint, cancellationToken, catalog: catalog);
        }
        catch (HttpRequestException error) when (error.StatusCode.HasValue)
        {
            return Failed(error.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException)
        {
            logger.LogWarning(
                "Package plan failed: Registry is not reachable at {RegistryOrigin}.",
                origin.AbsoluteUri);
            return Failed($"Registry is not reachable at {origin.AbsoluteUri}.");
        }
        catch (PackagePolicyDeniedException error)
        {
            return Failed(error.Code);
        }
        catch (InvalidDataException error)
        {
            return Failed(error.Message);
        }

        RegistryPackagePlanResolution Failed(string message) => new(origin, new(false, [], [], [message], [], []));
    }

    public Task<RegistryPackagePlanResolution> ResolveForExecutionAsync(
        RuntimeRegistryPackageBatchRequest request,
        string? expectedResolutionFingerprint,
        CancellationToken cancellationToken, RegistryDiscoveryInventory? discovery = null, bool updateTrackedTags = false,
        IReadOnlyList<InstalledPackageRecord>? catalog = null)
        => WithReadRetryAsync(request.RegistryOrigin, () => ResolveCoreAsync(RegistryOrigin.Normalize(request.RegistryOrigin),
            request, expectedResolutionFingerprint, cancellationToken, discovery, updateTrackedTags, catalog), cancellationToken);

    internal async Task<IReadOnlyList<RegistryPackageUpdateObservation>?> DiscoverAsync(RuntimeRegistryPackageBatchRequest batch,
        RegistryDiscoveryInventory inventory, CancellationToken token)
    {
        var origin = RegistryOrigin.Normalize(batch.RegistryOrigin);
        var states = await InstalledStatesAsync(origin, batch, inventory.Catalog, inventory, token);
        var selection = new RegistryResolvePackageChangesRequest(RuntimeRegistryContractMapper.ToRegistry(batch.Packages), states,
            RuntimeRegistryContractMapper.CompatibilityProfile, IncludePrerelease: batch.IncludePrerelease);
        var pins = inventory.Catalog.Where(package => package.Provenance.RegistryOrigin == origin.AbsoluteUri
            && package.Provenance.VersionPolicy == InstalledPackageVersionPolicy.ExplicitVersion).Select(package => package.PackageId).ToArray();
        var discovery = new RegistryDiscoverPackageUpdatesRequest(selection, pins);
        return await WithReadRetryAsync(batch.RegistryOrigin, async () =>
        {
            using var message = new HttpRequestMessage(HttpMethod.Post,
                new Uri(origin, RegistryApiRoutes.ToHttpClientRelativePath(RegistryApiRoutes.PackageDiscoverUpdates)))
                { Content = JsonContent.Create(discovery) };
            message.Headers.Add(RegistryDependentChange.ReviewHeader, inventory.Fingerprint);
            using var response = await registryClient.SendAsync(message, token);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) return null;
            await registryClient.EnsureSuccessAsync(response, token);
            return discovery.Validate(await registryClient.ReadJsonAsync<RegistryPackageUpdateObservation[]>(response, token));
        }, token);
    }

    private async Task<T> WithReadRetryAsync<T>(string origin, Func<Task<T>> read, CancellationToken cancellationToken)
    {
        try
        {
            return await read();
        }
        catch (RegistryRateLimitException error) when (error.RetryAfter is { } delay && delay <= MaximumRateLimitWait)
        {
            // Repeat only the read, with the same expectation and a fresh policy observation.
            logger.LogInformation("Registry at {RegistryOrigin} rate limited package planning. Retrying once after {Delay}.", origin, delay);
            await Task.Delay(delay, timeProvider, cancellationToken);
        }
        return await read();
    }

    private async Task<RegistryPackagePlanResolution> ResolveCoreAsync(
        Uri origin,
        RuntimeRegistryPackageBatchRequest request,
        string? expectedResolutionFingerprint,
        CancellationToken cancellationToken, RegistryDiscoveryInventory? discovery, bool updateTrackedTags, IReadOnlyList<InstalledPackageRecord>? catalog)
    {
        var started = Stopwatch.GetTimestamp();
        var localCatalog = catalog ?? discovery?.Catalog ?? await installedPackages.ListAsync(cancellationToken);
        var repairs = request.Reinstall && discovery is null ? new List<InstalledPackageRecord>() : null;
        var installed = await InstalledStatesAsync(origin, request, localCatalog, discovery, cancellationToken, repairs);
        var inventoryElapsed = Stopwatch.GetElapsedTime(started);
        var requestStarted = Stopwatch.GetTimestamp();
        var catalogFingerprint = request.ReviewDependents ? discovery?.Fingerprint ?? PackageStorePolicy.ReviewFingerprint(localCatalog) : null;
        var roots = updateTrackedTags ? RegistryUpdateDiscovery.SelectTrackedTags(request.Packages) : request.Packages;
        using var message = new HttpRequestMessage(HttpMethod.Post,
            new Uri(origin, RegistryApiRoutes.ToHttpClientRelativePath(RegistryApiRoutes.PackageResolvePackageChanges)))
        {
            Content = JsonContent.Create(new RegistryResolvePackageChangesRequest(
                RuntimeRegistryContractMapper.ToRegistry(roots),
                installed,
                RuntimeRegistryContractMapper.CompatibilityProfile,
                ExpectedResolutionFingerprint: request.ReviewDependents ? null : expectedResolutionFingerprint,
                IncludePrerelease: request.IncludePrerelease,
                AllowDowngrade: request.AllowDowngrade,
                Reinstall: request.Reinstall)),
        };
        if (catalogFingerprint is not null)
            message.Headers.Add(RegistryDependentChange.ReviewHeader, catalogFingerprint);
        using var response = await registryClient.SendAsync(message, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Conflict)
        {
            await registryClient.EnsureSuccessAsync(response, cancellationToken);
        }

        var result = await registryClient.ReadJsonAsync<RegistryResolveInstallPlanResponse>(response, cancellationToken);
        if (result is not null)
        {
            if (result.Success && repairs is not null)
            {
                foreach (var package in repairs)
                {
                    // Reinstall includes the resolved dependencies. An unrelated
                    // owner of a shared file can stay outside the plan; staging
                    // revalidates it against the proposed object bytes.
                    var items = result.Items.Where(item => item.PackageId == package.PackageId).ToArray();
                    if (items.Length == 0 && !CanRepair(package, request, origin)) continue;
                    if (items is not [var replacement]
                        || replacement.ActionKind != RegistryPackageActionKinds.PackageUpdate
                        || replacement.CurrentVersion != package.Version || replacement.Version != package.Version
                        || replacement.PackageContentIdentity != package.ContentIdentity
                        || PackageRuntimePrerequisiteService.ProjectionFingerprint(replacement) != package.Provenance.ProjectionFingerprint)
                        throw new InvalidDataException($"The Registry did not return the exact release for repair of '{package.PackageId}'.");
                }
            }
            if (result.DependentChanges is { Count: > 0 } && !request.ReviewDependents)
                throw new InvalidDataException("The Registry returned dependent changes outside a dependent review.");
            if (result.Success && updateTrackedTags && RegistryUpdateDiscovery.TrackingRangeErrors(request.Packages,
                    id => result.Items.FirstOrDefault(item => item.PackageId == id)?.Version) is { Length: > 0 } rangeErrors)
                return new(origin, new(false, [], [], rangeErrors, [], []));
            // Older registries can resolve a compatible strict graph. Bind even that
            // response to the exact catalog, tracking choices and source on this Host.
            if (result.Success && catalogFingerprint is not null)
            {
                if (!PackageSensitiveCapabilityPolicy.IsSha256(result.ResolutionFingerprint))
                    throw new InvalidDataException("The Registry did not supply a resolution fingerprint.");
                var evidence = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
                {
                    origin.AbsoluteUri, catalogFingerprint, request.IncludePrerelease, request.AllowDowngrade, request.Reinstall,
                    Roots = request.Packages.OrderBy(value => value.PackageId, StringComparer.Ordinal), result.ResolutionFingerprint,
                });
                var fingerprint = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(evidence));
                result = result with { ResolutionFingerprint = fingerprint };
                if (expectedResolutionFingerprint is not null && expectedResolutionFingerprint != fingerprint)
                    return new(origin, result with { Success = false, Conflicts = [new(request.Packages[0].PackageId, null, null, null,
                        PackagePolicyErrorCodes.PlanStale, "The reviewed selections or installed packages have changed. Review the update again.")] });
            }
            var planElapsed = Stopwatch.GetElapsedTime(requestStarted);
            var policyStarted = Stopwatch.GetTimestamp();
            if (result.Success && discovery is null && policySynchronizer is not null)
                await policySynchronizer.RefreshPlanAsync(origin.AbsoluteUri, result, cancellationToken);
            logger.LogInformation("Resolved package plan against {InstalledCount} installed packages: local validation {InventoryMs} ms, Registry plan {PlanMs} ms, policy refresh {PolicyMs} ms",
                installed.Count, inventoryElapsed.TotalMilliseconds, planElapsed.TotalMilliseconds, Stopwatch.GetElapsedTime(policyStarted).TotalMilliseconds);
            return new(origin, result);
        }
        return new(origin, new(false, [], [], [await registryClient.ReadErrorAsync(response, cancellationToken)], [], []));
    }

    private async Task<List<RegistryInstalledPackageState>> InstalledStatesAsync(Uri origin,
        RuntimeRegistryPackageBatchRequest request, IReadOnlyList<InstalledPackageRecord> localCatalog,
        RegistryDiscoveryInventory? discovery, CancellationToken cancellationToken, List<InstalledPackageRecord>? repairs = null)
    {
        var installed = new List<RegistryInstalledPackageState>();
        foreach (var package in localCatalog)
        {
            // Include foreign roots only for explicit replacement/adoption.
            if (package.Provenance.RegistryOrigin != origin.AbsoluteUri && !request.Packages.Any(root => root.PackageId == package.PackageId)) continue;
            if (discovery?.Verified.TryGetValue(package.PackageId, out var verified) == true)
            {
                installed.Add(verified);
                continue;
            }
            SunderPackageManifest manifest;
            try
            {
                manifest = await installedPackages.VerifyRetainedManifestAsync(package, cancellationToken);
            }
            catch (InvalidDataException) when (repairs is not null && package.Provenance.SourceKind == InstalledPackageSourceKind.Registry
                && package.Provenance.RegistryOrigin == origin.AbsoluteUri)
            {
                // A missing shared file can invalidate another owner before the
                // requested root is visited. Check the overlap after the full pass.
                using var read = await installedPackages.OpenReadAsync(cancellationToken);
                manifest = await PackageSessionPreparer.ReadRepairManifestAsync(package, cancellationToken);
                repairs.Add(package);
            }
            var acquired = (InstalledPackageProjection.Keys(package) ?? SunderPackageTargetResolver.EnumerateTargets(manifest))
                .Select(target => new RegistryPackageProjectionKey(target.Role, target.Rid))
                .Prepend(new RegistryPackageProjectionKey(SunderPackageProjectionFormat.SharedKind, null)).ToArray();
            ValidateRuntimeBindings(package, manifest);
            var state = new RegistryInstalledPackageState(package.PackageId, package.Version,
                package.DependsOn.Select(dependency => new RegistryPackageDependency(dependency.PackageId, dependency.VersionRange)).ToArray(),
                acquired, GetRegistryPackageContentIdentity(package));
            installed.Add(state);
            discovery?.Verified.Add(package.PackageId, state);
        }
        if (repairs is { Count: > 0 })
        {
            var roots = repairs.Where(package => CanRepair(package, request, origin)).ToArray();
            foreach (var peer in repairs.Except(roots))
                if (request.Packages.Any(root => root.PackageId == peer.PackageId)
                    || !await installedPackages.SharesDamagedObjectAsync(peer, roots, cancellationToken))
                    throw new InvalidDataException($"The selected repair does not restore '{peer.PackageId}'.");
        }
        return installed;
    }

    private static bool CanRepair(InstalledPackageRecord package, RuntimeRegistryPackageBatchRequest request, Uri origin)
        => package.Provenance.SourceKind == InstalledPackageSourceKind.Registry
            && package.Provenance.RegistryOrigin == origin.AbsoluteUri
            && package.ContentInventory.Any(entry => entry.Path == SunderUiInventory.InventoryPath)
            && request.Packages.Any(root => root.Required && root.PackageId == package.PackageId
                && (root.Version == package.Version || root.Version is null && root.Tag is not null
                    && package.Provenance.VersionPolicy == InstalledPackageVersionPolicy.FollowTag
                    && root.Tag == package.Provenance.RequestedTag && root.VersionRange == package.Provenance.VersionRange));

    internal static void ValidateRuntimeBindings(
        InstalledPackageRecord package,
        SunderPackageManifest manifest)
    {
        var bindingsByTarget = new Dictionary<(string Role, string Rid), InstalledPackageExecutionRuntimeBindingRecord>();
        foreach (var binding in package.ExecutionRuntimeBindings)
        {
            if (binding is null || !bindingsByTarget.TryAdd((binding.Role, binding.Rid), binding))
            {
                throw RuntimeBindingMismatch(package.PackageId);
            }
        }

        InstalledPackageProjection.ValidateScope(InstalledPackageProjection.Keys(package), manifest);
        foreach (var target in InstalledPackageProjection.Targets(package, manifest)
                     .Where(static target => target?.ExecutionRuntime is not null)
                     .Select(static target => target!)
                     .OrderBy(static target => target.Role, StringComparer.Ordinal)
                     .ThenBy(static target => target.Rid, StringComparer.Ordinal))
        {
            var key = (target.Role!, target.Rid!);
            var requirement = target.ExecutionRuntime!;
            if (!bindingsByTarget.Remove(key, out var binding)
                || !string.Equals(binding.Requirement.RuntimeId, requirement.Id, StringComparison.Ordinal)
                || !string.Equals(binding.Requirement.VersionRange, requirement.VersionRange, StringComparison.Ordinal)
                || !string.Equals(binding.Requirement.ModuleAbi, requirement.ModuleAbi, StringComparison.Ordinal)
                || !string.Equals(binding.Runtime.RuntimeId, requirement.Id, StringComparison.Ordinal)
                || !string.Equals(binding.Runtime.Rid, target.Rid, StringComparison.Ordinal)
                || !string.Equals(binding.Runtime.ModuleAbi, requirement.ModuleAbi, StringComparison.Ordinal)
                || !PackageVersionRange.IsSatisfiedBy(binding.Runtime.VendorVersion, requirement.VersionRange!))
            {
                throw RuntimeBindingMismatch(package.PackageId);
            }
        }

        if (bindingsByTarget.Count != 0)
        {
            throw RuntimeBindingMismatch(package.PackageId);
        }
    }

    private static InvalidDataException RuntimeBindingMismatch(string packageId)
        => new(
            $"Installed package '{packageId}' execution-runtime bindings do not exactly match its strict manifest target requirements.");

    private static string GetRegistryPackageContentIdentity(InstalledPackageRecord package)
        => package.Provenance.SourceKind == InstalledPackageSourceKind.Registry
            ? package.Provenance.SourceIdentity
              ?? throw new InvalidDataException(
                  $"Installed Registry package '{package.PackageId}' has no source package content identity.")
            : package.SourcePackageContentIdentity ?? package.ContentIdentity;
}

internal sealed record RegistryPackagePlanResolution(
    Uri Origin,
    RegistryResolveInstallPlanResponse Plan);

// Scoped to a single observation pass. Execution and commit always re-read the store.
internal sealed class RegistryDiscoveryInventory(IReadOnlyList<InstalledPackageRecord> catalog)
{
    internal IReadOnlyList<InstalledPackageRecord> Catalog { get; } = catalog;
    internal string Fingerprint { get; } = PackageStorePolicy.ReviewFingerprint(catalog);
    internal Dictionary<string, RegistryInstalledPackageState> Verified { get; } = new(StringComparer.Ordinal);
}
