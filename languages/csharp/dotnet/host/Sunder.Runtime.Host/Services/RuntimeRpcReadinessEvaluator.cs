using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Sunder.Package.Format;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Packaging;
using Sunder.Sdk.Rpc;

namespace Sunder.Runtime.Host.Services;

internal sealed class RuntimeRpcReadinessEvaluator(RuntimeRpcPermissionStore permissions)
{
    private readonly ConditionalWeakTable<RuntimePackageSource,
        ConditionalWeakTable<RuntimeRpcProviderRegistration, ConcurrentDictionary<SunderPackageContractUseManifest, bool>>> _compatibility = new();

    internal static IReadOnlyList<string> AppOwnerOnlyContracts(RuntimePackageSource source)
        => (source.Manifest?.ContractBundles ?? []).Where(bundle => bundle?.Exposure == SunderPackageFormat.PackageContractExposure)
            .Select(bundle => bundle!.ContractId + "\0" + bundle.Version).Order(StringComparer.Ordinal).ToArray();

    internal static IReadOnlyList<RuntimeRequiredProviderPredicate> AppPredicates(RuntimePackageSource source,
        string role = SunderPackageFormat.AppHostRole)
        => (source.Manifest?.UsesContracts ?? []).OfType<SunderPackageContractUseManifest>().Where(use => use.Role == role && use.Required == true
            && InstalledPackageProjection.IncludesRole(source, use.Role))
            .OrderBy(use => use.ContractId, StringComparer.Ordinal).ThenBy(use => use.ContractVersion, StringComparer.Ordinal)
            .Select(use => new RuntimeRequiredProviderPredicate(source.PackageId, use.Role!, new(use.ContractId!, use.ContractVersion!,
                source.Manifest!.ContractBundles!.Single(bundle => bundle!.ContractId == use.ContractId && bundle.Version == use.ContractVersion)!.DescriptorSha256!, use.AbiSha256!),
                (use.Actions ?? []).Select(value => value!).Order(StringComparer.Ordinal).ToArray())).ToArray();

    internal bool AppPredicatesSatisfied(ActivePackageSession session, string version, bool development, string? manifestHash,
        IReadOnlyList<RuntimeRequiredProviderPredicate> predicates, IReadOnlyList<string>? ownerOnlyContracts = null)
    {
        var providers = GetActiveProviders(session);
        return predicates.All(predicate => providers.Any(provider =>
        {
            var registration = provider.Registration;
            if (ownerOnlyContracts?.Contains(predicate.Contract.ContractId + "\0" + predicate.Contract.ContractVersion, StringComparer.Ordinal) == true
                && provider.PackageId != predicate.ConsumerPackageId) return false;
            if (registration.Manifest?.Role != SunderPackageFormat.RuntimeHostRole || registration.ContractId != predicate.Contract.ContractId) return false;
            if (session.TryGetPackageSource(predicate.ConsumerPackageId, out var source) && source is not null)
            {
                if (!MatchesSource(source, predicate.ConsumerRole, predicate.Contract.ContractId, predicate.Contract.ContractVersion,
                    predicate.Contract.DescriptorSha256, predicate.Contract.AbiSha256, registration)) return false;
            }
            else if (registration.ContractVersion != predicate.Contract.ContractVersion || registration.DescriptorSha256 != predicate.Contract.DescriptorSha256
                || registration.Contract.AbiSha256 != predicate.Contract.AbiSha256) return false;
            if (!AudienceAllows(predicate.ConsumerPackageId, provider)) return false;
            return development || HasImplicitOwnerAccess(predicate.ConsumerRole, predicate.ConsumerPackageId, provider)
                || manifestHash is not null && predicate.Actions.All(action => permissions.IsGranted(new(predicate.ConsumerPackageId, version, manifestHash,
                    predicate.ConsumerRole, predicate.Contract.ContractId, predicate.Contract.ContractVersion, predicate.Contract.AbiSha256, action)));
        }));
    }

    internal IReadOnlyList<string> UnsatisfiedConsumers(ActivePackageSession session, string role, bool forWorkerStartup = false)
    {
        if (session.RequiredProviderPlan is null) return [];
        var providers = GetActiveProviders(session);
        return session.GetSessionPackages().Where(package => IsUnsatisfied(session, package, role, providers, forWorkerStartup))
            .Select(package => package.PackageId).Order(StringComparer.Ordinal).ToArray();
    }

    internal bool IsConsumerUnsatisfied(ActivePackageSession session, string packageId, string role)
        => session.RequiredProviderPlan is not null
           && session.TryGetSessionPackage(packageId, out var package)
           && package?.PackageId == packageId
           && IsUnsatisfied(session, package, role);

    private bool IsUnsatisfied(ActivePackageSession session, SessionPackageDescriptor package, string role,
        IReadOnlyList<ActiveProvider>? providers = null, bool forWorkerStartup = false)
    {
        if (!package.IsEnabled || package.Readiness is not (PackageReadinessState.Ready or PackageReadinessState.Degraded)
            || !session.TryGetPackageSource(package.PackageId, out var source) || source is null) return false;
        foreach (var use in package.RpcContractUses)
        {
            if (!use.Required || use.Role != role) continue;
            session.TryGetLoadedPackage(package.PackageId, out var loaded);
            if (!IsAvailable(package, source, loaded, use, providers ??= GetActiveProviders(session), forWorkerStartup: forWorkerStartup)) return true;
        }
        return false;
    }

    private static ActiveProvider[] GetActiveProviders(ActivePackageSession session)
        => session.LoadedPackageMap.Values.Where(package => session.IsPackageEnabled(package.Descriptor.PackageId))
            .SelectMany(package => package.RpcProviders.Values.Select(registration => new ActiveProvider(package.Descriptor.PackageId, registration)))
            .ToArray();

    internal RuntimeRequiredProviderPlan Plan(ActivePackageSession session, IReadOnlySet<RuntimeRpcPermissionKey>? installGrants = null,
        bool restoringWorkers = false)
    {
        var providers = GetActiveProviders(session);
        var sources = session.GetActivePackageSources().Where(source => session.IsPackageEnabled(source.PackageId)).ToDictionary(source => source.PackageId, StringComparer.Ordinal);
        var requirements = new List<RequiredProviderPredicate>();
        var dependencies = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var package in session.GetSessionPackages().Where(package => package.IsEnabled).OrderBy(package => package.PackageId, StringComparer.Ordinal))
        {
            if (!sources.TryGetValue(package.PackageId, out var source)) continue;
            session.TryGetLoadedPackage(package.PackageId, out var caller);
            // A package without a Worker has no startup step during rollback.
            // Keep it in the graph for its dependents. Evaluate checks its own
            // dependencies and services; new candidates must satisfy every role.
            if (restoringWorkers && (package.HostRoles & PackageHostRoles.Runtime) == 0)
            {
                dependencies.Add(package.PackageId, []);
                continue;
            }
            dependencies.Add(package.PackageId, source.PackageDependencies.Select(value => value.PackageId).Order(StringComparer.Ordinal).ToArray());
            foreach (var use in package.RpcContractUses.Where(use => use.Required && IsRoleActive(package.HostRoles, use.Role))
                         .OrderBy(use => use.Role, StringComparer.Ordinal).ThenBy(use => use.ContractId, StringComparer.Ordinal).ThenBy(use => use.ContractVersion, StringComparer.Ordinal))
            {
                var bundle = source.Manifest?.ContractBundles?.SingleOrDefault(value => value?.ContractId == use.ContractId && value.Version == use.ContractVersion);
                var hash = bundle?.DescriptorSha256 ?? caller?.RpcContracts.Values.SingleOrDefault(value => value.ContractId == use.ContractId && value.Version == use.ContractVersion)?.Sha256;
                var alternatives = providers.Where(provider => hash is not null
                        && IsAvailable(package, source, caller, use, [provider], installGrants, forWorkerStartup: true))
                    .Select(provider => provider.PackageId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                requirements.Add(new(new(package.PackageId, use.Role, new(use.ContractId, use.ContractVersion, hash ?? "", use.AbiSha256), use.Actions.Order(StringComparer.Ordinal).ToArray()), alternatives));
            }
        }
        var plan = new RuntimeRequiredProviderPlan(dependencies, requirements);
        plan.Validate();
        return plan;
    }

    internal bool AreRecoveryProvidersAvailable(ActivePackageSession session, ActiveLoadedPackage failed)
    {
        var caller = session.GetSessionPackages().Single(package => package.PackageId == failed.Descriptor.PackageId);
        var providers = GetActiveProviders(session)
            // The replacement advertises its own exact registrations before Start,
            // just as the normal required-provider scheduler permits self edges.
            .Concat(failed.RpcProviders.Values.Select(registration => new ActiveProvider(failed.Descriptor.PackageId, registration))).ToArray();
        return caller.RpcContractUses.Where(use => use.Required && IsRoleActive(caller.HostRoles, use.Role))
            .All(use => IsAvailable(caller, failed.Source, failed, use, providers, forWorkerStartup: true));
    }

    public IReadOnlyList<string> Evaluate(ActivePackageSession session)
    {
        var providers = GetActiveProviders(session);
        var changedPackageIds = new List<string>();
        foreach (var package in session.GetSessionPackages())
        {
            if (!package.IsEnabled
                || package.Readiness is not (PackageReadinessState.Ready or PackageReadinessState.Degraded)
                || !session.TryGetPackageSource(package.PackageId, out var source)
                || source is null)
            {
                continue;
            }

            var requiredUses = package.RpcContractUses
                .Where(use => use.Required && IsRoleActive(package.HostRoles, use.Role))
                .ToArray();
            session.TryGetLoadedPackage(package.PackageId, out var callerActivation);
            var ready = (callerActivation is not null || session.AreRecoveryDependenciesAvailable(package.PackageId))
                && requiredUses.All(use => IsAvailable(package, source, callerActivation, use, providers));
            var readiness = ready ? PackageReadinessState.Ready : PackageReadinessState.Degraded;
            if (session.SetRpcReadiness(package.PackageId, readiness))
            {
                changedPackageIds.Add(package.PackageId);
            }
        }
        return changedPackageIds;
    }

    private bool IsAvailable(
        SessionPackageDescriptor caller,
        RuntimePackageSource source,
        ActiveLoadedPackage? callerActivation,
        PackageRpcContractUseDescriptor use,
        IReadOnlyList<ActiveProvider> providers,
        IReadOnlySet<RuntimeRpcPermissionKey>? installGrants = null,
        bool forWorkerStartup = false)
    {
        var compatibleProviders = providers
            .Where(provider => IsCompatible(caller.PackageId, use, provider)
                && (provider.PackageId == caller.PackageId || source.Manifest?.ContractBundles?.Any(bundle => bundle?.ContractId == use.ContractId
                    && bundle.Version == use.ContractVersion && bundle.Exposure == SunderPackageFormat.PublicContractExposure) == true)
                && MatchesSource(source, use.Role, use.ContractId, use.ContractVersion,
                    source.Manifest?.ContractBundles?.SingleOrDefault(value => value?.ContractId == use.ContractId && value.Version == use.ContractVersion)?.DescriptorSha256
                    ?? callerActivation?.RpcContracts.Values.SingleOrDefault(value => value.ContractId == use.ContractId && value.Version == use.ContractVersion)?.Sha256,
                    use.AbiSha256, provider.Registration))
            .ToArray();
        if (compatibleProviders.Length == 0)
        {
            return false;
        }
        if (source.Kind == PackageSourceKind.Dev
            || compatibleProviders.Any(provider => HasImplicitOwnerAccess(use.Role, caller.PackageId, provider)))
        {
            return true;
        }

        var manifestSha256 = GetManifestSha256(source, callerActivation, use.Role);
        if (manifestSha256 is null)
        {
            return false;
        }
        return use.Actions.All(action =>
        {
            var key = new RuntimeRpcPermissionKey(caller.PackageId, caller.Version, manifestSha256, use.Role,
                use.ContractId, use.ContractVersion, use.AbiSha256, action);
            if (installGrants?.Contains(key) == true) return true;
            var state = permissions.GetState(key);
            // A persisted denial disables the installed view. The Worker can
            // still start with an exact compatible provider. Evaluate and live
            // admission continue to require every grant, including owner calls.
            if (forWorkerStartup && use.Role == SunderUiDeclaration.Role && source.Kind == PackageSourceKind.Installed
                && state == RuntimeRpcPermissionState.Denied) return true;
            return installGrants is null && state == RuntimeRpcPermissionState.Granted;
        });
    }

    private static bool IsCompatible(
        string callerPackageId,
        PackageRpcContractUseDescriptor use,
        ActiveProvider provider)
    {
        var registration = provider.Registration;
        var declaration = registration.Manifest;
        return declaration is not null
               && declaration.Role == SunderPackageFormat.RuntimeHostRole
               && AudienceAllows(callerPackageId, provider)
               && string.Equals(declaration.ContractId, use.ContractId, StringComparison.Ordinal)
               && string.Equals(registration.ContractId, use.ContractId, StringComparison.Ordinal)
               && string.Equals(registration.ContractVersion, declaration.ContractVersion, StringComparison.Ordinal)
               && string.Equals(registration.Contract.ContractId, use.ContractId, StringComparison.Ordinal)
               && string.Equals(registration.Contract.Version, declaration.ContractVersion, StringComparison.Ordinal)
               && registration.Contract.DescriptorVersion == SunderRpcProtocol.DescriptorVersion
               && string.Equals(registration.Contract.AbiSha256, declaration.AbiSha256, StringComparison.Ordinal)
               && string.Equals(registration.DescriptorSha256, declaration.DescriptorSha256, StringComparison.Ordinal)
               && string.Equals(registration.Contract.Sha256, declaration.DescriptorSha256, StringComparison.Ordinal);
    }

    private bool MatchesSource(RuntimePackageSource source, string role, string id, string version, string? hash,
        string abi, RuntimeRpcProviderRegistration provider)
    {
        if (!PackageCompatibilityAuthority.DevelopmentUseEnabled(source, role, id, version)) return false;
        var use = source.Manifest?.UsesContracts?.SingleOrDefault(use => use?.Role == role && use.ContractId == id && use.ContractVersion == version);
        if (use?.ConsumerRequirements is null)
            return provider.ContractVersion == version && provider.DescriptorSha256 == hash && provider.Contract.AbiSha256 == abi;
        var bundle = source.Manifest!.ContractBundles!.Single(bundle => bundle?.ContractId == id && bundle.Version == version)!;
        if (bundle.DescriptorSha256 != hash || bundle.AbiSha256 != abi) return false;
        if (source.RpcContracts?.ContainsKey(PackageSessionPreparer.ContractKey(id, version)) != true || source.RpcModelProjection is null)
            return ProveCompatibility(source, bundle, use, provider);

        // Only memoize a proof over prepared, verified content and this exact
        // registration. Availability and live permissions are checked separately.
        var proofs = _compatibility.GetOrCreateValue(source).GetValue(provider, static _ => new(ReferenceEqualityComparer.Instance));
        return proofs.GetOrAdd(use, static (use, inputs) =>
            ProveCompatibility(inputs.Source, inputs.Bundle, use, inputs.Provider),
            (Source: source, Bundle: bundle, Provider: provider));
    }

    private static bool ProveCompatibility(RuntimePackageSource source, SunderPackageContractBundleManifest bundle,
        SunderPackageContractUseManifest use, RuntimeRpcProviderRegistration provider)
    {
        var descriptor = PackageCompatibilityAuthority.ReadContract(source, bundle);
        if (descriptor.ContractId != provider.Contract.ContractId) return false;
        var requirements = SunderRpcConsumerRequirements.Parse(use.ConsumerRequirements!.Value, descriptor);
        return SunderRpcContractCompatibility.Satisfies(requirements, provider.Contract).Kind != SunderRpcContractChangeKind.Major
               && (requirements.ExactOutputDefinitions.Count == 0 && provider.ModelProjection.ServiceReferences.Count == 0
                   || SunderRpcConsumerCompatibility.MatchesProjection(requirements, PackageCompatibilityAuthority.ReadProjection(source, descriptor.ContractId), provider.ModelProjection));
    }

    private static bool AudienceAllows(string callerPackageId, ActiveProvider provider)
        => RuntimeRpcCallAcquisitionPolicy.AudienceAllows(
            callerPackageId, provider.PackageId, provider.Registration.Manifest?.Audience);

    private static bool HasImplicitOwnerAccess(string role, string callerPackageId, ActiveProvider provider)
        => RuntimeRpcCallAcquisitionPolicy.HasImplicitOwnerAccess(
            role, callerPackageId, provider.PackageId, provider.Registration.Manifest?.Audience);

    private static bool IsRoleActive(PackageHostRoles roles, string role)
        => role switch
        {
            SunderPackageFormat.AppHostRole => roles.HasFlag(PackageHostRoles.App),
            SunderUiDeclaration.Role => roles.HasFlag(PackageHostRoles.Ui),
            SunderPackageFormat.RuntimeHostRole => roles.HasFlag(PackageHostRoles.Runtime),
            _ => false,
        };

    private static string? GetManifestSha256(
        RuntimePackageSource source,
        ActiveLoadedPackage? callerActivation,
        string role)
    {
        if (role == SunderPackageFormat.RuntimeHostRole
            && !string.IsNullOrWhiteSpace(callerActivation?.RpcManifestSha256))
        {
            return callerActivation.RpcManifestSha256;
        }
        if (source.ContentIndex is not null)
        {
            return RuntimeRpcPackageMetadata.GetManifestSha256(source.ContentIndex);
        }
        return string.IsNullOrWhiteSpace(callerActivation?.RpcManifestSha256)
            ? null
            : callerActivation.RpcManifestSha256;
    }

    private sealed record ActiveProvider(
        string PackageId,
        RuntimeRpcProviderRegistration Registration);
}
