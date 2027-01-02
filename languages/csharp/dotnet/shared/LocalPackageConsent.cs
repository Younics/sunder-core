using Sunder.Package.Format;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Compatibility;

namespace Sunder.Presentation;

// The CLI and Desktop review the same local acquisition. The Host independently
// computes and enforces the required permissions from the verified upload.
internal static class LocalPackageConsent
{
    internal static PackageCapabilityConsent? ForArchive(SunderPackageArchiveValidationResult validation, string rid)
    {
        var manifest = validation.Manifest!;
        var capabilities = (manifest.Targets ?? [])
            .Where(target => target is { Role: SunderPackageFormat.RuntimeHostRole,
                Kind: SunderPackageFormat.WorkerTargetKind or SunderPackageFormat.NativeWorkerTargetKind } && target.Rid == rid)
            .SelectMany(target => target!.RequiredHostCapabilities ?? [])
            .OfType<string>()
            .Where(name => name is SunderSdkCapabilities.DockerEnvironmentV1 or SunderPackageFormat.NativeWorkerV1Capability)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (capabilities.Length == 0) return null;
        var hash = validation.ContentIndex!.Files!.Single(file => file?.Path == SunderPackageFormat.ManifestPath).Sha256!;
        var identity = capabilities.Contains(SunderPackageFormat.NativeWorkerV1Capability, StringComparer.Ordinal)
            ? validation.SourceContentIdentity ?? throw new InvalidDataException("Missing native Worker package content identity.")
            : null;
        return new(manifest.Id!, manifest.Version!, hash, capabilities, identity);
    }

    internal static PackageCapabilityConsent? Additional(PackageCapabilityConsent? requested, InstalledPackageDescriptor? installed)
    {
        if (requested is null || installed is null || installed.PackageId != requested.PackageId) return requested;
        var added = requested.Capabilities.Where(name => !installed.GrantedSensitiveCapabilities.Contains(name, StringComparer.Ordinal)
            || name == SunderPackageFormat.NativeWorkerV1Capability
                && (requested.SourcePackageContentIdentity is null || installed.SourcePackageContentIdentity != requested.SourcePackageContentIdentity))
            .ToArray();
        if (added.Length == 0) return null;
        if (added.Length == requested.Capabilities.Count) return requested;
        return new(requested.PackageId, requested.PackageVersion, requested.ManifestSha256, added,
            added.Contains(SunderPackageFormat.NativeWorkerV1Capability, StringComparer.Ordinal) ? requested.SourcePackageContentIdentity : null);
    }
}
