using Sunder.Package.Format;
using Sunder.Package.Hosting;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Compatibility;

namespace Sunder.Runtime.Host.Services;

// Paired devices may request presentation bytes. Nothing here creates an App
// caller, a process permit or a grant to use a package service.
internal sealed class CompanionBrowserAccess(
    RuntimeSessionOwner sessions, InstalledPackageStore store,
    PackageLifecyclePolicyCache policies, RuntimeRpcReadinessEvaluator readiness)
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

    internal readonly record struct Admission(RuntimePackageSource Source, InstalledPackageRecord? Installed);

    internal PackageSessionLease? PinShadow(Admission admission, long generation)
        => CompanionPackageCatalog.PinShadow(sessions, admission.Source, generation);

    internal async Task<Admission> RequireAsync(RuntimeBrowserPresentationKey key, CancellationToken token, bool desktop = false)
    {
        var record = await store.ReadForPresentationAsync(key.PackageId, token);
        if (record is not { IsEnabled: true, DependencySuspension: null, AcquiredTargets: not null }
            || record.PackageId != key.PackageId || record.Version != key.Version || record.ContentIdentity != key.SourceContentIdentity)
        {
            if (!desktop) throw Stale();
            record = null;
        }

        // Capture before taking the session state lock. Never keep a session
        // lease across a transfer: a replacement must be free to drain it.
        var snapshot = sessions.GetSnapshot();
        using var lease = sessions.State.AcquireLease();
        if (snapshot.RuntimeInstanceId != key.RuntimeInstanceId || snapshot.SessionGeneration != key.SessionGeneration
            || lease.Generation != key.SessionGeneration) throw Stale();
        if (snapshot.BootstrapState != RuntimeBootstrapState.Ready
            || !snapshot.SessionPackages.Any(p => p.PackageId == key.PackageId && p.Version == key.Version
                && p.SourceContentIdentity == key.SourceContentIdentity && Ready(p))) throw Unavailable();
        Admission admission = default;
        if (!sessions.State.ExecuteIfCurrent(lease, () =>
            {
                var session = lease.Session;
                if (!session.TryGetSessionPackage(key.PackageId, out var active) || active is null || !Ready(active)
                    || active.PackageId != key.PackageId || active.Version != key.Version
                    || !session.TryGetPackageSource(key.PackageId, out var source)
                    || source is not { Manifest: { } manifest, ContentIndex: { } index }
                    || !CompanionPackageCatalog.Visible(source, desktop)
                    || source.PackageId != key.PackageId || source.ContentIdentity != key.SourceContentIdentity
                    || manifest.Id != key.PackageId || manifest.Version != key.Version)
                    throw Unavailable();
                var development = source.Kind == PackageSourceKind.Dev;
                var hash = RuntimeRpcPackageMetadata.GetManifestSha256(index);
                if (development) RequireDevelopmentPolicy(source, manifest, hash);
                else
                {
                    if (record is null || source.AcquiredTargets is null
                        || !source.AcquiredTargets.SequenceEqual(InstalledPackageProjection.Keys(record)!)
                        || hash != PackageSensitiveCapabilityPolicy.GetManifestSha256(record)) throw Stale();
                    InstalledPackageProjection.ValidateReceipt(record, manifest);
                    RequirePolicy(record, source, manifest);
                }
                var role = manifest.Ui is null ? SunderPackageFormat.AppHostRole : SunderUiDeclaration.Role;
                if (!InstalledPackageProjection.IncludesRole(source, role)) throw Unavailable();
                if (manifest.Ui is not null)
                {
                    if (manifest.ManifestVersion != SunderPortableManifest.Version
                        || (active.HostRoles & PackageHostRoles.Ui) == 0) throw Unavailable();
                }
                else if (manifest.ManifestVersion != SunderPackageFormat.BrowserManifestVersion
                    || !SunderPackageTargetResolver.TryResolveTarget(manifest, BrowserPresentationSource.Target, out var target)
                    || target is not { EntryPoint: "index.html", Views.Count: > 0, RequiredHostCapabilities: { } capabilities }
                    || !capabilities.Contains(SunderPackageFormat.BrowserBridgeV1Capability, StringComparer.Ordinal)
                    || Browser.Validate(target).Count != 0)
                    throw new RuntimeNotFoundException("This package has no compatible Browser presentation.");
                else if (record?.LocalBrowserArchiveSha256 is null) throw Unavailable();
                var predicates = RuntimeRpcReadinessEvaluator.AppPredicates(source, role);
                if (readiness.IsConsumerUnsatisfied(session, key.PackageId, role)
                    || development && predicates.Any(predicate => !PackageCompatibilityAuthority.DevelopmentUseEnabled(
                        source, role, predicate.Contract.ContractId, predicate.Contract.ContractVersion))
                    || !readiness.AppPredicatesSatisfied(session, key.Version, development, hash,
                        predicates, RuntimeRpcReadinessEvaluator.AppOwnerOnlyContracts(source)))
                    throw Unavailable();
                admission = new(source, development ? null : record);
                return true;
            })) throw Stale();
        token.ThrowIfCancellationRequested();
        return admission;
    }

    private void RequireDevelopmentPolicy(RuntimePackageSource source, SunderPackageManifest manifest, string hash)
    {
        if (!PackageCompatibilityAuthority.NeedsEvidence(manifest)) return;
        if (source.DevelopmentImports is not { } imports || imports.ManifestSha256 != hash) throw Unavailable();
        if (imports.IsLocal) return;
        if (imports.RegistryOrigin is not { } origin) throw Unavailable();
        var platforms = DevelopmentImportAuthorityStore.Platforms(manifest);
        if (platforms.Length == 0) return;
        try { policies.RequirePlatformActivation(origin, platforms); }
        catch (PackagePolicyDeniedException) { throw Unavailable(); }
    }

    internal void RequirePolicy(InstalledPackageRecord record, RuntimePackageSource source, SunderPackageManifest manifest)
    {
        var subject = InstalledPackagePolicyRecord.Subject(record);
        if (source.RegistryPolicyContentIdentity != subject.PackageContentIdentity
            || source.RegistryPolicyOrigin != record.Provenance.RegistryOrigin
            || record.Provenance.SourceKind is not (InstalledPackageSourceKind.Registry or InstalledPackageSourceKind.LocalArchive)
            || record.Provenance.SourceKind == InstalledPackageSourceKind.Registry && source.RegistryPolicyOrigin is null
            || record.Policy is { } policy && (policy.IsBlocked || policy.Package != subject))
            throw Unavailable();
        // A Registry installation already acquired the presentation under the
        // same distribution fence as the native roles. Running installed code
        // does not acquire another copy or renew a distribution lease. Preserve
        // any explicit policy attached to a separately imported local archive.
        if (record.Provenance.SourceKind == InstalledPackageSourceKind.Registry || record.Policy is null) return;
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
        => package.IsEnabled && package.Readiness == PackageReadinessState.Ready
            && (package.HostRoles & (PackageHostRoles.App | PackageHostRoles.Ui)) != 0;

    internal static RuntimeStaleGenerationException Stale() => new("The installed package session changed.");
    private static RuntimeUnavailableException Unavailable() => new("The Browser presentation is unavailable.");
}
