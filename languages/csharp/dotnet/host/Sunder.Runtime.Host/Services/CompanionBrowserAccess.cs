using Sunder.Package.Format;
using Sunder.Package.Hosting;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Compatibility;

namespace Sunder.Runtime.Host.Services;

// Paired devices may request presentation bytes. Nothing here creates an App
// caller, a process permit or a grant to use a package service.
internal sealed class CompanionBrowserAccess(
    RuntimeSessionOwner sessions, InstalledPackageStore store,
    PackageLifecyclePolicyCache policies, RegistryPackagePolicySynchronizer distribution, RuntimeRpcReadinessEvaluator readiness)
{
    // Keep this profile separate from native acquisition and Registry resolution.
    private static readonly PackageImplementationProfile Browser = new(
        SunderPackageFormat.AppHostRole, SunderPackageFormat.BrowserTargetKind, new HashSet<int> { 1 },
        new HashSet<string>(StringComparer.Ordinal)
        {
            SunderPackageFormat.BrowserBridgeV1Capability, "core.v1", "views.v1", SunderPackageFormat.RpcV1Capability,
            SunderPackageFormat.RpcConsumerRequirementsV1Capability, SunderPackageFormat.RpcCallOwnershipV1Capability,
            SunderPackageFormat.RpcExtendedDeadlineV1Capability, SunderSdkCapabilities.SettingsV1,
        }, new HashSet<string>());

    internal Task<InstalledPackageRecord> RequireAsync(RuntimeBrowserPresentationKey key, CancellationToken token)
        => CheckAsync(key, false, token);

    // Only a new discovery can request a fresh Registry decision. This path
    // still checks the active source, explicit denials and readiness both
    // before contacting the Registry and before returning an approval.
    internal async Task<InstalledPackageRecord> AuthorizeAcquisitionAsync(RuntimeBrowserPresentationKey key, CancellationToken token)
    {
        var record = await CheckAsync(key, true, token);
        if (record.Provenance.SourceKind != InstalledPackageSourceKind.Registry) return record;
        var origin = RegistryActivePolicyClient.Origin(record.Provenance.RegistryOrigin!);
        var manifest = await InstalledPackageProjection.VerifyRetainedManifestAsync(record, token);
        var platforms = PackagePolicyAdmission.Platforms(manifest);
        await distribution.RefreshAsync([new(origin, [InstalledPackagePolicyRecord.Subject(record)], platforms)], token);
        var current = await RequireAsync(key, token);
        if (!PackageStorePolicy.CatalogBindingsEqual([record], [current])) throw Stale();
        return current;
    }

    private async Task<InstalledPackageRecord> CheckAsync(RuntimeBrowserPresentationKey key, bool beforeRefresh, CancellationToken token)
    {
        var record = await store.ReadForPresentationAsync(key.PackageId, token);
        if (record is not { IsEnabled: true, DependencySuspension: null, AcquiredTargets: not null }
            || record.PackageId != key.PackageId || record.Version != key.Version || record.ContentIdentity != key.SourceContentIdentity)
            throw Stale();

        // Capture before taking the session state lock. Never keep a session
        // lease across a transfer: a replacement must be free to drain it.
        var snapshot = sessions.GetSnapshot();
        using var lease = sessions.State.AcquireLease();
        if (snapshot.RuntimeInstanceId != key.RuntimeInstanceId || snapshot.SessionGeneration != key.SessionGeneration
            || lease.Generation != key.SessionGeneration) throw Stale();
        if (snapshot.BootstrapState != RuntimeBootstrapState.Ready
            || !snapshot.SessionPackages.Any(p => p.PackageId == key.PackageId && p.Version == key.Version
                && p.SourceContentIdentity == key.SourceContentIdentity && Ready(p))) throw Unavailable();
        if (!sessions.State.ExecuteIfCurrent(lease, () =>
            {
                var session = lease.Session;
                if (!session.TryGetSessionPackage(key.PackageId, out var active) || active is null || !Ready(active)
                    || active.PackageId != key.PackageId || active.Version != key.Version
                    || !session.TryGetPackageSource(key.PackageId, out var source)
                    || source is not { Kind: PackageSourceKind.Installed, Manifest: { } manifest, ContentIndex: { } index }
                    || source.PackageId != key.PackageId || source.ContentIdentity != key.SourceContentIdentity
                    || manifest.Id != key.PackageId || manifest.Version != key.Version
                    || source.AcquiredTargets is null || !source.AcquiredTargets.SequenceEqual(InstalledPackageProjection.Keys(record)!)
                    || !InstalledPackageProjection.IncludesRole(source, SunderPackageFormat.AppHostRole)
                    || RuntimeRpcPackageMetadata.GetManifestSha256(index) != PackageSensitiveCapabilityPolicy.GetManifestSha256(record))
                    throw Unavailable();
                if (manifest.ManifestVersion != SunderPackageFormat.BrowserManifestVersion
                    || !SunderPackageTargetResolver.TryResolveTarget(manifest, BrowserPresentationSource.Target, out var target)
                    || target is not { EntryPoint: "index.html", Views.Count: > 0, RequiredHostCapabilities: { } capabilities }
                    || !capabilities.Contains(SunderPackageFormat.BrowserBridgeV1Capability, StringComparer.Ordinal)
                    || Browser.Validate(target).Count != 0)
                    throw new RuntimeNotFoundException("This package has no compatible Browser presentation.");
                RequirePolicy(record, source, manifest, beforeRefresh);
                if (readiness.IsConsumerUnsatisfied(session, key.PackageId, SunderPackageFormat.AppHostRole)
                    || !readiness.AppPredicatesSatisfied(session, key.Version, false, RuntimeRpcPackageMetadata.GetManifestSha256(index),
                        RuntimeRpcReadinessEvaluator.AppPredicates(source), RuntimeRpcReadinessEvaluator.AppOwnerOnlyContracts(source)))
                    throw Unavailable();
                return true;
            })) throw Stale();
        token.ThrowIfCancellationRequested();
        return record;
    }

    internal void RequirePolicy(InstalledPackageRecord record, RuntimePackageSource source, SunderPackageManifest manifest,
        bool beforeRefresh)
    {
        var subject = InstalledPackagePolicyRecord.Subject(record);
        if (source.RegistryPolicyContentIdentity != subject.PackageContentIdentity
            || source.RegistryPolicyOrigin != record.Provenance.RegistryOrigin
            || record.Provenance.SourceKind is not (InstalledPackageSourceKind.Registry or InstalledPackageSourceKind.LocalArchive)
            || record.Provenance.SourceKind == InstalledPackageSourceKind.Registry && source.RegistryPolicyOrigin is null
            || record.Policy is { } policy && (policy.IsBlocked || policy.Package != subject))
            throw Unavailable();
        // Disk installs trust the exact reviewed build. A cached decision at an
        // unrelated Registry cannot adopt a disk install. Explicitly retained
        // policy still applies, including after a cache hit or a renewal.
        if (record.Provenance.SourceKind == InstalledPackageSourceKind.Registry)
        {
            if (!beforeRefresh)
                RequireDistribution(RegistryActivePolicyClient.Origin(record.Provenance.RegistryOrigin!), record, manifest);
            return;
        }
        if (record.Policy is null) return;
        if (record.Policy.RegistryOrigin is not { } origin) throw Unavailable();
        RequireDistribution(origin, record, manifest);
    }

    private void RequireDistribution(string origin, InstalledPackageRecord record, SunderPackageManifest manifest)
    {
        try
        {
            var subject = InstalledPackagePolicyRecord.Subject(record);
            policies.RequireActivation(origin, subject);
            var platforms = PackagePolicyAdmission.Platforms(manifest);
            if (!platforms.SequenceEqual(policies.PackageSubjects(origin, subject).Platforms)) throw Unavailable();
            if (platforms.Length != 0) policies.RequirePlatformActivation(origin, platforms);
        }
        catch (PackagePolicyDeniedException) { throw Unavailable(); }
    }

    private static bool Ready(SessionPackageDescriptor package)
        => package.IsEnabled && package.Readiness == PackageReadinessState.Ready && (package.HostRoles & PackageHostRoles.App) != 0;

    internal static RuntimeStaleGenerationException Stale() => new("The installed package session changed.");
    private static RuntimeUnavailableException Unavailable() => new("The Browser presentation is unavailable.");
}
