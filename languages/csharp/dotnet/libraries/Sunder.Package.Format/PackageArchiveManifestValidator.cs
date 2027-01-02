using Sunder.Sdk.Packaging;

namespace Sunder.Package.Format;

public static class SunderPackageManifestValidator
{
    internal static void ValidateManifestVersion(SunderPackageManifest manifest, string prefix, ICollection<string> errors)
    {
        var targets = (manifest.Targets ?? []).Take(SunderPackageFormat.MaxTargetsWithBrowser).ToArray();
        var browser = targets.Any(t => t?.Rid == SunderPackageFormat.BrowserRid);
        var expected = browser ? SunderPackageFormat.BrowserManifestVersion : SunderPackageFormat.CurrentManifestVersion;
        if (manifest.ManifestVersion != expected)
            errors.Add($"{prefix} manifest must declare manifestVersion {expected}.");
        if (targets.Any(t => t?.Kind == SunderPackageFormat.NativeWorkerTargetKind))
            errors.Add($"{prefix} native Workers require manifestVersion 3.");
        if (browser && !targets.Any(t => t?.Role == SunderPackageFormat.AppHostRole
                                         && SunderPackageFormat.IsRuntimeIdentifier(t.Rid)))
            errors.Add($"{prefix} Browser presentation requires a native App target.");
    }

    public static IReadOnlyList<string> ValidateTargetMetadata(SunderPackageTargetManifest target)
    {
        var errors = new List<string>();
        PackageTargetValidator.ValidateKind(target, errors, "Package");
        PackageTargetValidator.ValidateOptionalMetadata(target, errors, "Package");
        PackageTargetValidator.ValidateCapabilities(target, errors, "Package");
        PackageTargetValidator.ValidateExecutionRuntime(target, errors, "Package");
        return errors;
    }

    public static IReadOnlyList<string> Validate(
        SunderPackageManifest? manifest,
        string rootPath)
    {
        var errors = new List<string>();
        Validate(manifest, rootPath, errors);
        return errors;
    }

    public static void Validate(
        SunderPackageManifest? manifest,
        string rootPath,
        ICollection<string> errors)
        => ValidateCore(manifest, rootPath, errors);

    internal static void ValidateCore(
        SunderPackageManifest? manifest,
        string rootPath,
        ICollection<string> errors,
        IReadOnlySet<SunderPackageTargetKey>? acquiredTargets = null)
    {
        if (manifest is null)
        {
            errors.Add("Package manifest is empty or invalid.");
            return;
        }
        ValidateManifestVersion(manifest, "Package", errors);
        ValidateIdentity(manifest, rootPath, errors);

        var files = Directory.Exists(rootPath)
            ? SunderArchive.EnumerateFiles(rootPath)
            : [];
        var physicalFiles = files.ToDictionary(
            static file => file.Path.ToString(),
            static file => file.FullPath,
            StringComparer.Ordinal);
        PackageTargetValidator.Validate(manifest, files.Select(static file => file.Path), errors, acquiredTargets);
        PackageDotNetWorkerValidator.Validate(manifest, physicalFiles, errors, acquiredTargets);
        PackageAssetValidator.ValidateIcon(manifest, physicalFiles, errors);
        PackageContractValidator.Validate(manifest, physicalFiles, errors);
        PackageDependencyValidator.Validate(manifest.DependsOn, errors);
    }

    internal static void ValidateIdentity(SunderPackageManifest manifest, string rootPath, ICollection<string> errors)
    {
        if (manifest.ArchiveFormatVersion != SunderPackageFormat.CurrentArchiveFormatVersion)
        {
            errors.Add($"Package manifest must declare archiveFormatVersion {SunderPackageFormat.CurrentArchiveFormatVersion}.");
        }
        if (!PackageId.TryParse(manifest.Id, out _))
        {
            errors.Add($"Package id '{manifest.Id}' must use lowercase dot-separated ASCII identifiers.");
        }
        if (string.IsNullOrWhiteSpace(manifest.Name))
        {
            errors.Add($"Package manifest for '{manifest.Id ?? rootPath}' is missing name.");
        }
        else if (manifest.Name.Length > SunderPackageNames.MaximumDisplayNameLength)
        {
            errors.Add($"Package name for '{manifest.Id ?? rootPath}' must not exceed {SunderPackageNames.MaximumDisplayNameLength} characters.");
        }
        if (manifest.Summary is not null
            && (string.IsNullOrWhiteSpace(manifest.Summary) || manifest.Summary.Length > 2048))
        {
            errors.Add($"Package summary for '{manifest.Id ?? rootPath}' must be non-empty and at most 2048 characters when declared.");
        }
        if (!SemanticVersion.TryParse(manifest.Version, out _))
        {
            errors.Add($"Package version '{manifest.Version}' must be strict SemVer 2.0.");
        }
    }
}
