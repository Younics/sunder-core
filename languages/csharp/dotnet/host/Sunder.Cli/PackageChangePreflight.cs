using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;

namespace Sunder.Cli;

internal sealed record CliExecutionRuntimeDownload(
    RuntimeExecutionRuntimeResolution Resolution)
{
    public long? FullBytes => Resolution.DownloadSize;
    public long? IncrementalBytes => Resolution.AlreadyInstalled ? 0 : Resolution.DownloadSize;
    public bool AlreadyInstalled => Resolution.AlreadyInstalled;
}

internal sealed class CliPackageChangePreflight
{
    internal static bool Approved(IReadOnlyList<PackageCapabilityConsent> required, bool sensitive, IReadOnlyList<string>? native)
    {
        // A blanket flag cannot approve a different executable on a second resolution.
        var remaining = (native ?? []).ToHashSet(StringComparer.Ordinal);
        foreach (var consent in required)
        foreach (var capability in consent.Capabilities)
        {
            if (capability == SunderPackageFormat.NativeWorkerV1Capability)
            {
                if (consent.SourcePackageContentIdentity is not { Length: 64 } hash || !remaining.Remove(hash)) return false;
            }
            else if (!sensitive) return false;
        }
        return remaining.Count == 0;
    }

    private CliPackageChangePreflight(
        bool success,
        IReadOnlyList<RuntimeRegistryPackageInstallPlanItem> items,
        IReadOnlyList<string> warnings,
        IReadOnlyList<string> errors,
        IReadOnlyList<RuntimeRegistryPackageInstallPlanConflict> conflicts,
        IReadOnlyList<PackageCapabilityConsent> requiredCapabilityConsents,
        IReadOnlyList<RuntimeRegistryPackagePlanExpectation> planExpectations,
        RuntimePackageRuntimePrerequisitePlan? runtimePrerequisites,
        IReadOnlyList<string> skippedPackageIds)
    {
        Success = success && errors.Count == 0 && conflicts.Count == 0;
        Items = items.DistinctBy(static item => item.PackageId, StringComparer.OrdinalIgnoreCase)
            .OrderBy(static item => item.PackageId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Warnings = warnings.Distinct(StringComparer.Ordinal).ToArray();
        Errors = errors.Distinct(StringComparer.Ordinal).ToArray();
        Conflicts = conflicts;
        RequiredCapabilityConsents = requiredCapabilityConsents
            .DistinctBy(static consent => (consent.PackageId, consent.PackageVersion, consent.ManifestSha256, consent.SourcePackageContentIdentity))
            .ToArray();
        PlanExpectations = planExpectations;
        SkippedPackageIds = skippedPackageIds.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        PackageDownloadBytes = Items
            .Where(static item => item.ActionKind is RegistryPackageActionKinds.PackageInstall
                or RegistryPackageActionKinds.PackageUpdate)
            .SelectMany(static item => item.Artifacts)
            .DistinctBy(PackageArtifactKey, StringComparer.Ordinal)
            .Sum(static artifact => artifact.Size);

        // The Host already resolved each requirement against its inventory during this preview.
        RuntimePrerequisites = runtimePrerequisites;
        RuntimeDownloads = (runtimePrerequisites?.Requirements ?? [])
            .Select(static prerequisite => prerequisite.Installation?.Resolution)
            .OfType<RuntimeExecutionRuntimeResolution>()
            .DistinctBy(static resolution => resolution.Artifact.Identity)
            .OrderBy(static resolution => resolution.Artifact.Identity.RuntimeId, StringComparer.Ordinal)
            .ThenBy(static resolution => resolution.Artifact.Identity.VendorVersion, StringComparer.Ordinal)
            .ThenBy(static resolution => resolution.Artifact.Identity.Rid, StringComparer.Ordinal)
            .ThenBy(static resolution => resolution.Artifact.Identity.VendorChecksumDigest, StringComparer.Ordinal)
            .Select(static resolution => new CliExecutionRuntimeDownload(resolution))
            .ToArray();
        FullRuntimeDownloadBytes = RuntimeDownloads.Sum(static item => item.FullBytes ?? 0);
        IncrementalRuntimeDownloadBytes = RuntimeDownloads.Sum(static item => item.IncrementalBytes ?? 0);
    }

    public bool Success { get; }
    public IReadOnlyList<RuntimeRegistryPackageInstallPlanItem> Items { get; }
    public IReadOnlyList<string> Warnings { get; }
    public IReadOnlyList<string> Errors { get; }
    public IReadOnlyList<RuntimeRegistryPackageInstallPlanConflict> Conflicts { get; }
    public IReadOnlyList<PackageCapabilityConsent> RequiredCapabilityConsents { get; }
    public IReadOnlyList<RuntimeRegistryPackagePlanExpectation> PlanExpectations { get; }
    public RuntimePackageRuntimePrerequisitePlan? RuntimePrerequisites { get; }
    public IReadOnlyList<CliExecutionRuntimeDownload> RuntimeDownloads { get; }
    public IReadOnlyList<string> SkippedPackageIds { get; }
    public bool HasUnknownIncrementalSize => RuntimeDownloads.Any(static download => download.IncrementalBytes is null);
    public bool HasUnknownReusedSize => RuntimeDownloads.Any(static download => download.AlreadyInstalled && download.FullBytes is null);
    public long PackageDownloadBytes { get; }
    public long FullRuntimeDownloadBytes { get; }
    public long IncrementalRuntimeDownloadBytes { get; }
    public long ReusedRuntimeBytes => FullRuntimeDownloadBytes - IncrementalRuntimeDownloadBytes;
    public long FullDownloadBytes => checked(PackageDownloadBytes + FullRuntimeDownloadBytes);
    public long IncrementalDownloadBytes => checked(PackageDownloadBytes + IncrementalRuntimeDownloadBytes);

    public static CliPackageChangePreflight Create(RuntimeRegistryResolveInstallPlanResponse plan)
        => new(plan.Success, plan.Items, plan.Warnings, plan.Errors, plan.Conflicts,
            plan.RequiredCapabilityConsents, [], plan.RuntimePrerequisites, []);

    public static CliPackageChangePreflight FromPreview(
        RuntimeRegistryPackageChangeResult preview,
        string? additionalError = null)
        => new(preview.Success, preview.PlanItems, preview.Warnings,
            additionalError is null ? preview.Errors : [.. preview.Errors, additionalError],
            preview.Conflicts, preview.RequiredCapabilityConsents, preview.PlanExpectations,
            preview.RuntimePrerequisites, preview.SkippedPackageIds);

    private static string PackageArtifactKey(RuntimeRegistryPackageProjectionArtifact artifact)
        => string.IsNullOrWhiteSpace(artifact.Sha256)
            ? $"{artifact.DownloadUrl}\n{artifact.Size}"
            : artifact.Sha256;
}
