namespace Sunder.Package.Format;

internal static class PackageAssetValidator
{
    public static void ValidateIcon(
        SunderPackageManifest manifest,
        IReadOnlyDictionary<string, string> physicalFiles,
        ICollection<string> errors)
        => ValidateIconPath(manifest.Icon, physicalFiles, errors);

    internal static void ValidateIconPath(
        string? value, IReadOnlyDictionary<string, string> physicalFiles, ICollection<string> errors)
    {
        if (value is null)
        {
            return;
        }
        if (!PackageArchivePathValidator.TryParse(value, "icon", errors, out var icon, required: true))
        {
            return;
        }

        var physicalPath = SunderPackageFormat.SharedPayloadRoot + icon;
        if (!physicalFiles.TryGetValue(physicalPath, out var filePath))
        {
            errors.Add($"Package icon '{value}' must exist physically at '{physicalPath}'.");
            return;
        }

        var length = new FileInfo(filePath).Length;
        if (length <= 0 || length > SunderPackageFormat.MaxIconBytes)
        {
            errors.Add($"Package icon '{value}' must be non-empty and 1 MiB or smaller.");
            return;
        }
        if (!ImageFileInspector.TryRead(filePath, out var image, out var error))
        {
            errors.Add($"Package icon '{value}' is invalid: {error}.");
        }
        else if (!ImageFileInspector.ExtensionMatches(filePath, image.ContentType))
        {
            errors.Add($"Package icon '{value}' file extension does not match its '{image.ContentType}' signature.");
        }
        else if (image.Width > SunderPackageFormat.MaxIconDimension || image.Height > SunderPackageFormat.MaxIconDimension)
        {
            errors.Add($"Package icon '{value}' dimensions must not exceed {SunderPackageFormat.MaxIconDimension}x{SunderPackageFormat.MaxIconDimension} pixels.");
        }
    }
}
