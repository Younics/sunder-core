using Sunder.App.Services;
using Sunder.Registry.Contracts;
using Sunder.Package.Format;
using Sunder.Sdk.Compatibility;
using Sunder.Sdk.Packaging;
using Sunder.Runtime.Contracts;

namespace Sunder.App.ViewModels;

public sealed class PackageCapabilityConsentViewModel
{
    public PackageCapabilityConsentViewModel(RegistryPackageChangePreflight preflight)
    {
        ChangesSinceApproval = preflight.ChangesSinceApproval;
        PackageDownloadText = RegistryPackageChangePreflight.FormatBytes(preflight.PackageDownloadBytes);
        SharedRuntimeDownloadText = RegistryPackageChangePreflight.FormatBytes(preflight.SharedRuntimeDownloadBytes);
        TotalDownloadText = RegistryPackageChangePreflight.FormatBytes(preflight.TotalDownloadBytes);
        SharedRuntimeReuseText = preflight.ExecutionRuntimes.Any(item => !item.AlreadyInstalled)
            ? "Missing runtimes install first; packages wait in the queue."
            : preflight.ExecutionRuntimes.Count > 0 ? "Verified installed runtimes will be reused." : "No package runtime downloads are required.";
        RegistryPlans = preflight.ExpectedPlans
            .Select(static plan => new RegistryPlanConfirmationItemViewModel(
                plan.RegistryOrigin,
                plan.IncludePrerelease ? "Prerelease versions allowed" : "Stable versions only",
                plan.ExpectedResolutionFingerprint))
            .ToArray();
        Changes = preflight.Plan.Items
            .Select(static item => new PackageChangeConfirmationItemViewModel(
                item.PackageId,
                item.ActionKind == RegistryPackageActionKinds.PackageUpdate && item.CurrentVersion is not null
                    ? $"{item.CurrentVersion} → {item.Version}"
                    : item.Version ?? item.CurrentVersion ?? "Version unavailable",
                 FormatAction(item)))
             .ToArray();
        var changed = preflight.Plan.Items.Where(item => item.ActionKind != RegistryPackageActionKinds.Keep).ToArray();
        ReviewTitle = !InitialReview ? "Changes since your approval" : changed.Length == 1
            ? $"{changed[0].PackageId} {changed[0].Version ?? changed[0].CurrentVersion}" : "Review package changes";
        var files = preflight.Plan.Items.SelectMany(item => item.Artifacts.Select(file =>
            $"{item.PackageId} {item.Version} · {file.Kind} {file.Rid} · {file.Size:N0} bytes\nArchive SHA-256: {file.SourceArchiveSha256}\nFile SHA-256: {file.Sha256}\nManifest SHA-256: {file.ManifestSha256}"));
        var runtimes = preflight.ExecutionRuntimes.Select(runtime =>
            $"{RuntimeManagementUi.Identity(runtime.Identity)} · {runtime.Identity.Rid} · {ExactBytes(runtime.DownloadSize)}\n"
            + $"Vendor checksum ({runtime.Identity.VendorChecksumAlgorithm}): {runtime.Identity.VendorChecksumDigest}");
        var plans = RegistryPlans.Select(plan => $"{plan.RegistryOrigin} · {plan.PrereleasePolicyText}\nResolution: {plan.ResolutionFingerprint}");
        ReviewDetails = $"Package files: {ExactBytes(preflight.PackageDownloadBytes)}\nShared runtimes: {ExactBytes(preflight.SharedRuntimeDownloadBytes)}\nTotal: {ExactBytes(preflight.TotalDownloadBytes)}\n\n"
            + string.Join("\n\n", plans.Concat(files).Concat(runtimes));
        SensitiveAccess = preflight.Plan.Items.Where(item => item.ActionKind != RegistryPackageActionKinds.Keep).SelectMany(item =>
            PackageInformationViewModel.DescribeFeatures(item.Targets.Where(target => item.Artifacts.Any(file => file.Kind == target.Role && file.Rid == target.Rid))
                .SelectMany(target => target.RequiredHostCapabilities.Select(capability => new SunderPackageFeature(target.Role, target.Rid, capability))))
            .Where(feature => feature.IsSensitive && !(feature.Identifiers == SunderSdkCapabilities.DockerEnvironmentV1
                && preflight.Plan.RequiredCapabilityConsents.Any(consent => consent.PackageId == item.PackageId)))
            .Select(feature => $"{item.PackageId} · {feature.Title}\n{feature.Description}")).ToArray();
        ExecutionRuntimes = preflight.ExecutionRuntimes
            .Select(static runtime => new ExecutionRuntimeDownloadItemViewModel(
                RuntimeManagementUi.Identity(runtime.Identity),
                $"{runtime.Identity.Rid} / {runtime.Identity.ModuleAbi}",
                runtime.SourceText,
                runtime.AlreadyInstalled
                    ? "Already installed; 0 bytes"
                    : $"{RegistryPackageChangePreflight.FormatBytes(runtime.DownloadSize)} download",
                string.Empty))
            .ToArray();
        // Keep the full impact list in the plan for queued reapproval.
        Warnings = preflight.Plan.Warnings.Concat(preflight.Plan.QueueReview is { } queueReview
                ? queueReview.Impacts
                    .Where(impact => !IsRoutineQueueReviewImpact(impact, queueReview))
                    .Select(static impact => impact.Description)
                : [])
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Items = preflight.Plan.RequiredCapabilityConsents
            .Select(static requirement => new PackageCapabilityConsentItemViewModel(
                requirement.PackageId,
                requirement.PackageVersion,
                requirement.ManifestSha256,
                string.Join(", ", requirement.Capabilities)))
            .ToArray();
    }

    public string PackageDownloadText { get; }
    public string ReviewTitle { get; }
    public IReadOnlyList<string> ChangesSinceApproval { get; }
    public bool InitialReview => ChangesSinceApproval.Count == 0;
    public string ApproveText => InitialReview ? "Approve & Install" : "Approve revised plan";
    public string Device => AppPackageTargetEnvironment.CurrentRid;

    public string SharedRuntimeDownloadText { get; }

    public string TotalDownloadText { get; }

    public string SharedRuntimeReuseText { get; }

    public IReadOnlyList<RegistryPlanConfirmationItemViewModel> RegistryPlans { get; }

    public bool HasRegistryPlans => RegistryPlans.Count > 0;

    public IReadOnlyList<PackageChangeConfirmationItemViewModel> Changes { get; }

    public bool HasChanges => Changes.Count > 0;

    public IReadOnlyList<ExecutionRuntimeDownloadItemViewModel> ExecutionRuntimes { get; }

    public bool HasExecutionRuntimes => ExecutionRuntimes.Count > 0;

    public IReadOnlyList<string> Warnings { get; }

    public bool HasWarnings => Warnings.Count > 0;

    public IReadOnlyList<PackageCapabilityConsentItemViewModel> Items { get; }

    public bool HasCapabilityConsents => Items.Count > 0;

    public string ReviewDetails { get; }
    public IReadOnlyList<string> SensitiveAccess { get; }
    public bool HasSensitiveAccess => SensitiveAccess.Count > 0;

    private static bool IsRoutineQueueReviewImpact(RuntimeRegistryReviewImpact impact, RuntimeRegistryQueueReview review)
        => impact.Description.StartsWith($"Platform catalog {impact.PackageId} ", StringComparison.Ordinal)
            || impact.Description == $"Allow package downloads from {impact.PackageId}."
            || review.Packages.Any(package => package.Requested && package.PackageId == impact.PackageId
                && impact.Description == $"{package.PackageId}: follow latest at {package.RegistryOrigin}");

    private static string ExactBytes(long? size) => size is null ? "Size unavailable" : $"{size:N0} bytes";

    private static string FormatAction(RuntimeRegistryPackageInstallPlanItem item)
        => item.ActionKind switch
        {
            RegistryPackageActionKinds.PackageInstall => "Install",
            RegistryPackageActionKinds.PackageUpdate when SemanticVersion.TryParse(item.CurrentVersion, out var current)
                && SemanticVersion.TryParse(item.Version, out var selected) && selected.ComparePrecedenceTo(current) < 0 => "Downgrade",
            RegistryPackageActionKinds.PackageUpdate => "Update",
            RegistryPackageActionKinds.PackageRemove => "Remove",
            RegistryPackageActionKinds.Keep => "Keep",
            _ => item.ActionKind,
        };
}

public sealed record RegistryPlanConfirmationItemViewModel(
    string RegistryOrigin,
    string PrereleasePolicyText,
    string ResolutionFingerprint);

public sealed record PackageChangeConfirmationItemViewModel(
    string PackageId,
    string PackageVersion,
    string ActionText);

public sealed record ExecutionRuntimeDownloadItemViewModel(
    string IdentityText,
    string TargetText,
    string SourceText,
    string DownloadText,
    string DetailText);

public sealed record PackageCapabilityConsentItemViewModel(
    string PackageId,
    string PackageVersion,
    string ManifestSha256,
    string CapabilitiesText);
