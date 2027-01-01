using Sunder.Package.Format;
using Sunder.Sdk.Compatibility;
using Sunder.Runtime.Contracts;
using Sunder.App.Services;

namespace Sunder.App.ViewModels;

public sealed class LocalPackageInstallConsentViewModel
{
    private LocalPackageInstallConsentViewModel(
        string fileName,
        string packageName,
        string packageIdentity,
        string summary,
        string targetText,
        PackageCapabilityConsent? capabilityConsent,
        string validationMessage,
        bool isValid)
    {
        FileName = fileName;
        PackageName = packageName;
        PackageIdentity = packageIdentity;
        Summary = summary;
        TargetText = targetText;
        CapabilityConsent = capabilityConsent;
        ValidationMessage = validationMessage;
        IsValid = isValid;
    }

    public string FileName { get; }
    public string PackageName { get; }
    public string PackageIdentity { get; }
    public string PackageId => PackageIdentity.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
    public string Summary { get; }
    public string TargetText { get; }
    internal PackageCapabilityConsent? CapabilityConsent { get; }
    public bool HasDockerEnvironmentAccess => CapabilityConsent is not null;
    public string? SensitiveCapabilityManifestSha256 => CapabilityConsent?.ManifestSha256;
    public string ValidationMessage { get; }
    public bool IsValid { get; }
    public bool IsInvalid => !IsValid;
    public string DismissButtonText => IsValid ? "Cancel" : "Close";
    public IReadOnlyList<ExecutionRuntimeDownloadItemViewModel> RuntimeDownloads { get; private init; } = [];
    public PackageInformationViewModel Information { get; private init; } = PackageInformationViewModel.Unavailable();
    public string ArchiveDetails { get; private init; } = string.Empty;
    public bool HasRuntimeDownloads => RuntimeDownloads.Count != 0;

    internal LocalPackageInstallConsentViewModel WithRuntimes(RuntimePackageRuntimePrerequisitePlan plan)
        => new(FileName, PackageName, PackageIdentity, Summary, TargetText, CapabilityConsent, ValidationMessage, IsValid)
        {
            Information = Information,
            ArchiveDetails = ArchiveDetails,
            RuntimeDownloads = plan.Requirements.Select(item =>
            {
                var identity = item.Installation?.Resolution?.Artifact.Identity ?? item.InstalledRuntime;
                return identity is null ? null : new ExecutionRuntimeDownloadItemViewModel(RuntimeManagementUi.Identity(identity),
                    $"{identity.Rid} / {identity.ModuleAbi}", RuntimeManagementUi.Source(identity),
                    item.Satisfied ? "Already installed; 0 bytes" : RegistryPackageChangePreflight.FormatBytes(item.Installation?.Resolution?.DownloadSize),
                     item.Satisfied ? "The verified installed runtime will be reused." : "Runtime installation runs first; this package waits in the queue.");
            }).OfType<ExecutionRuntimeDownloadItemViewModel>().Distinct().ToArray(),
        };

    internal static LocalPackageInstallConsentViewModel Valid(
        string fileName,
        SunderPackageArchiveValidationResult validation, string? archiveSha256 = null, long? archiveBytes = null)
    {
        var manifest = validation.Manifest!;
        var deviceTargets = (manifest.Targets ?? []).OfType<SunderPackageTargetManifest>()
            .Where(target => target.Rid == AppPackageTargetEnvironment.CurrentRid).ToArray();
        if (manifest.ManifestVersion == SunderPortableManifest.Version && manifest.Targets is { Count: > 0 } && deviceTargets.Length == 0)
            return Invalid(fileName, [$"This package requires a Worker for {AppPackageTargetEnvironment.CurrentRid}."]);
        var deviceRoles = deviceTargets.Select(target => target.Role!).ToList();
        if (manifest.Ui is not null) deviceRoles.Add(SunderUiDeclaration.Role);
        var manifestHash = validation.ContentIndex!.Files!.Single(entry => entry?.Path == SunderPackageFormat.ManifestPath).Sha256;
        var validationMessage = validation.Warnings.Count == 0
            ? "Archive structure and content hashes passed validation."
            : string.Join(Environment.NewLine, validation.Warnings);
        var hasDockerEnvironmentAccess = deviceTargets.Any(target =>
            target is { Role: SunderPackageFormat.RuntimeHostRole, Kind: SunderPackageFormat.WorkerTargetKind }
            && target.RequiredHostCapabilities?.Contains(
                SunderSdkCapabilities.DockerEnvironmentV1,
                StringComparer.Ordinal) == true);
        return new LocalPackageInstallConsentViewModel(
            fileName,
            manifest.Name!,
            $"{manifest.Id}  {manifest.Version}",
            manifest.Summary?.Trim() ?? string.Empty,
            PackagePlatformsViewModel.Components(deviceRoles, manifest.Targets?.Count ?? 0),
            hasDockerEnvironmentAccess ? new(manifest.Id!, manifest.Version!, manifestHash!, [SunderSdkCapabilities.DockerEnvironmentV1]) : null,
            validationMessage,
            isValid: true)
        {
            ArchiveDetails = $"Manifest SHA-256: {manifestHash}\nIndexed files verified: {validation.ContentIndex.Files!.Count}"
                + (archiveSha256 is null ? string.Empty : $"\nArchive SHA-256: {archiveSha256}\nArchive size: {archiveBytes:N0} bytes"),
            Information = PackageInformationViewModel.Create(SunderPackageInformation.FromManifest(manifest), AppPackageTargetEnvironment.CurrentRid, deviceRoles: deviceRoles),
        };
    }

    internal static LocalPackageInstallConsentViewModel Invalid(
        string fileName,
        IEnumerable<string> errors)
        => new(
            fileName,
            "Package cannot be installed",
            fileName,
            "The selected archive did not pass Sunder package validation.",
            "Invalid archive",
            null,
            string.Join(Environment.NewLine, errors),
            isValid: false);
}
