using Sunder.Package.Format;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Compatibility;

namespace Sunder.Runtime.Host.Services;

internal static class PackageSensitiveCapabilityPolicy
{
    private static readonly HashSet<string> SensitiveCapabilities = new(StringComparer.Ordinal)
    {
        SunderSdkCapabilities.DockerEnvironmentV1,
        SunderPackageFormat.NativeWorkerV1Capability,
    };

    public static IReadOnlyList<string> GetRequiredCapabilities(SunderPackageManifest manifest, IReadOnlyList<SunderPackageTargetKey>? acquiredTargets = null)
        => (manifest.Targets ?? [])
            .Where(target => target is not null
                                     && InstalledPackageProjection.Includes(acquiredTargets, target.Role, target.Rid)
                                    && string.Equals(target.Role, SunderPackageFormat.RuntimeHostRole, StringComparison.Ordinal)
                                    && target.Kind is SunderPackageFormat.WorkerTargetKind or SunderPackageFormat.NativeWorkerTargetKind)
            .SelectMany(static target => target!.RequiredHostCapabilities ?? [])
            .Where(static capability => capability is not null && SensitiveCapabilities.Contains(capability))
            .Select(static capability => capability!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

    public static IReadOnlyList<string> GetRequiredCapabilities(
        IReadOnlyList<RuntimeRegistryPackageTarget> targets)
        => targets
            .Where(static target => string.Equals(target.Role, SunderPackageFormat.RuntimeHostRole, StringComparison.Ordinal)
                                    && target.Kind is SunderPackageFormat.WorkerTargetKind or SunderPackageFormat.NativeWorkerTargetKind)
            .SelectMany(static target => target.RequiredHostCapabilities)
            .Where(SensitiveCapabilities.Contains)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

    public static string GetManifestSha256(SunderPackageContentIndex contentIndex)
        => contentIndex.Files?.Single(entry => string.Equals(
            entry?.Path,
            SunderPackageFormat.ManifestPath,
            StringComparison.Ordinal)).Sha256
           ?? throw new InvalidDataException("Package content index is missing its manifest hash.");

    public static string GetManifestSha256(InstalledPackageRecord package)
        => package.ContentInventory.Single(entry => string.Equals(
            entry.Path,
            SunderPackageFormat.ManifestPath,
            StringComparison.Ordinal)).Sha256;

    public static string? AuthorizeCandidate(
        PreparedPackageArchiveMutation candidate,
        InstalledPackageRecord? current,
        PackageCapabilityConsent? consent,
        out IReadOnlyList<InstalledPackageCapabilityGrant> grants)
    {
        var source = candidate.InstalledRecord.SourcePackageContentIdentity;
        var requiredConsent = AdditionalCapabilities(candidate.SensitiveCapabilities, current, source);
        if (requiredConsent.Length > 0)
        {
            if (!Matches(
                    consent,
                    candidate.InstalledRecord.PackageId,
                    candidate.InstalledRecord.Version,
                    candidate.ConsentManifestSha256,
                    ConsentIdentity(requiredConsent, source),
                    requiredConsent))
            {
                grants = [];
                return RequiredConsentMessage(
                    candidate.InstalledRecord.PackageId,
                    candidate.InstalledRecord.Version,
                    candidate.ConsentManifestSha256,
                    requiredConsent);
            }
        }
        else if (consent is not null && consent.Capabilities.Count > 0)
        {
            grants = [];
            return $"Sensitive capability consent for package '{candidate.InstalledRecord.PackageId}' is stale or was not required by this exact package change.";
        }

        grants = candidate.SensitiveCapabilities
            .Select(capability => new InstalledPackageCapabilityGrant(
                capability,
                candidate.InstalledRecord.Version,
                candidate.ActiveManifestSha256,
                capability == SunderPackageFormat.NativeWorkerV1Capability ? source : null))
            .ToArray();
        return null;
    }

    public static IReadOnlyList<PackageCapabilityConsent> GetRequiredConsents(
        IReadOnlyList<RuntimeRegistryPackageInstallPlanItem> planItems,
        IReadOnlyDictionary<string, InstalledPackageRecord> installed)
    {
        var requirements = new List<PackageCapabilityConsent>();
        foreach (var item in planItems)
        {
            var acquired = item.Artifacts.Select(artifact => (artifact.Kind, artifact.Rid)).ToHashSet();
            var sensitive = GetRequiredCapabilities(item.Targets.Where(target => acquired.Contains((target.Role, target.Rid))).ToArray());
            if (sensitive.Count == 0)
            {
                continue;
            }
            installed.TryGetValue(item.PackageId, out var current);
            var required = AdditionalCapabilities(sensitive, current, item.PackageContentIdentity);
            if (required.Length == 0)
            {
                continue;
            }
            var hashes = item.Artifacts
                .Select(static artifact => artifact.ManifestSha256)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (hashes.Length != 1 || !IsSha256(hashes[0]))
            {
                throw new InvalidDataException(
                    $"Registry plan for package '{item.PackageId}' does not identify one exact source manifest for sensitive capability consent.");
            }
            requirements.Add(new PackageCapabilityConsent(
                item.PackageId,
                item.Version ?? throw new InvalidDataException(
                    $"Registry action '{item.ActionKind}' for package '{item.PackageId}' does not identify package content."),
                hashes[0],
                required,
                ConsentIdentity(required, item.PackageContentIdentity)));
        }
        return requirements
            .OrderBy(static requirement => requirement.PackageId, StringComparer.Ordinal)
            .ToArray();
    }

    public static string? ValidateProvidedConsents(
        IReadOnlyList<PackageCapabilityConsent> required,
        IReadOnlyList<PackageCapabilityConsent>? provided)
    {
        provided ??= [];
        if (provided.Count != required.Count)
        {
            return required.Count == 0
                ? "Sensitive capability consent was supplied, but this exact Registry plan does not require it."
                : "The Registry package plan requires explicit consent for sensitive worker capabilities.";
        }
        var unmatched = provided.ToList();
        foreach (var requirement in required)
        {
            var index = unmatched.FindIndex(candidate => Matches(
                candidate,
                requirement.PackageId,
                requirement.PackageVersion,
                requirement.ManifestSha256,
                requirement.SourcePackageContentIdentity,
                requirement.Capabilities));
            if (index < 0)
            {
                return "Sensitive capability consent is missing, stale, or does not match the exact Registry package plan.";
            }
            unmatched.RemoveAt(index);
        }
        return null;
    }

    public static bool IsGranted(
        PreparedRuntimePackage package,
        string capability)
        => package.ApprovedSensitiveCapabilities.Contains(capability, StringComparer.Ordinal);

    public static bool IsSensitive(string capability) => SensitiveCapabilities.Contains(capability);

    // The same manifest can describe different executables. Only an identical
    // verified release can reuse approval to execute native code.
    private static string[] AdditionalCapabilities(IReadOnlyList<string> requested, InstalledPackageRecord? current, string? source)
    {
        var inherited = GetEffectiveCapabilities(current);
        if (current?.SourcePackageContentIdentity != source)
            inherited.Remove(SunderPackageFormat.NativeWorkerV1Capability);
        return requested.Where(capability => !inherited.Contains(capability)).ToArray();
    }

    private static string? ConsentIdentity(IReadOnlyList<string> required, string? source)
    {
        if (!required.Contains(SunderPackageFormat.NativeWorkerV1Capability, StringComparer.Ordinal)) return null;
        if (!IsSha256(source)) throw new InvalidDataException("Native Worker approval requires the complete package content identity.");
        return source;
    }

    internal static bool IsEffective(InstalledPackageCapabilityGrant grant, InstalledPackageRecord package, string manifestSha256)
        => grant.PackageVersion == package.Version && grant.ManifestSha256 == manifestSha256 && IsSensitive(grant.Capability)
           && (grant.Capability == SunderPackageFormat.NativeWorkerV1Capability
                ? IsSha256(grant.SourcePackageContentIdentity) && grant.SourcePackageContentIdentity == package.SourcePackageContentIdentity
                    && package.SourcePackageContentIdentity == package.ContentIdentity
                : grant.SourcePackageContentIdentity is null);

    internal static HashSet<string> GetEffectiveCapabilities(InstalledPackageRecord? package)
    {
        if (package is null || package.CapabilityGrants.Count == 0)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
        var manifestSha256 = GetManifestSha256(package);
        return package.CapabilityGrants
            .Where(grant => grant is not null && IsEffective(grant, package, manifestSha256))
            .Select(static grant => grant.Capability)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static bool Matches(
        PackageCapabilityConsent? consent,
        string packageId,
        string packageVersion,
        string manifestSha256,
        string? sourcePackageContentIdentity,
        IReadOnlyList<string> capabilities)
        => consent is not null
           && string.Equals(consent.PackageId, packageId, StringComparison.Ordinal)
           && string.Equals(consent.PackageVersion, packageVersion, StringComparison.Ordinal)
           && string.Equals(consent.ManifestSha256, manifestSha256, StringComparison.Ordinal)
           && consent.SourcePackageContentIdentity == sourcePackageContentIdentity
           && (!capabilities.Contains(SunderPackageFormat.NativeWorkerV1Capability, StringComparer.Ordinal)
               || IsSha256(sourcePackageContentIdentity))
           && consent.Capabilities.Count == capabilities.Count
           && consent.Capabilities.Distinct(StringComparer.Ordinal).Count() == consent.Capabilities.Count
           && consent.Capabilities.All(capability => capabilities.Contains(capability, StringComparer.Ordinal));

    private static string RequiredConsentMessage(
        string packageId,
        string packageVersion,
        string manifestSha256,
        IReadOnlyList<string> capabilities)
        => $"Installing package '{packageId}' version '{packageVersion}' with source manifest '{manifestSha256}' requires explicit sensitive capability consent for: {string.Join(", ", capabilities)}.";

    internal static bool IsSha256(string? value)
        => value is { Length: 64 }
           && value.All(static character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}
