using Sunder.Package.Format;

namespace Sunder.Runtime.Host.Services;

internal static class PackageAssetPathResolver
{
    public static string? TryResolveDevAssetPath(string packageRootPath, string assetPath)
        => TryResolveAssetPath(packageRootPath, assetPath);

    public static string? TryResolveInstalledAssetPath(string installPath, string assetPath)
        => TryResolveAssetPath(installPath, assetPath);

    private static string? TryResolveAssetPath(string packageRoot, string assetPath)
    {
        if (!ArchiveRelativePath.TryParse(assetPath, SunderPackageFormat.MaxArchivePathLength,
                SunderPackageFormat.MaxArchivePathDepth, out var relative, out _))
        {
            return null;
        }

        var candidatePath = relative.ToPlatformPath(Path.GetFullPath(Path.Combine(packageRoot, "payload", "shared")));
        if (!File.Exists(candidatePath))
        {
            return null;
        }

        PackageStorePathGuard.EnsureSafe(candidatePath, packageRoot);
        return candidatePath;
    }
}
