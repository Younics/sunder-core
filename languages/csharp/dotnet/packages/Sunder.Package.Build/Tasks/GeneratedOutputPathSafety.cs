using Sunder.Package.Format;

namespace Sunder.Package.Build.Tasks;

internal static class GeneratedOutputPathSafety
{
    public static void EnsureSafeAncestors(string path, bool includeLeaf, string label)
    {
        var fullPath = NormalizeTrustedSystemAliases(path);
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new IOException($"The {label} '{path}' has no filesystem root.");
        }

        // A captured read also owns the root proof. Like every other retained
        // ancestor, it is checked afresh at both completion fences.
        if (!SunderBuildReadSnapshot.HasDirectory(root))
        {
            EnsureExistingDirectory(root, label);
            SunderBuildReadSnapshot.RecordDirectory(root);
        }
        var relative = fullPath[root.Length..];
        var segments = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        for (var index = 0; index < segments.Length; index++)
        {
            current = Path.Combine(current, segments[index]);
            var isLeaf = index == segments.Length - 1;
            if (isLeaf && !includeLeaf) break;
            if (!isLeaf && SunderBuildReadSnapshot.HasDirectory(current)) continue;

            if (!TryGetAttributes(current, out var attributes))
            {
                if (HasLinkTarget(current))
                {
                    throw new IOException($"The {label} '{path}' passes through symbolic link or reparse point '{current}'.");
                }
                break;
            }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException($"The {label} '{path}' passes through symbolic link or reparse point '{current}'.");
            }
            if (!isLeaf && (attributes & FileAttributes.Directory) == 0)
            {
                throw new IOException($"The {label} '{path}' has non-directory ancestor '{current}'.");
            }
            if (!isLeaf) SunderBuildReadSnapshot.RecordDirectory(current);
        }
    }

    public static void EnsureRegularDirectory(string path, string label)
    {
        EnsureSafeAncestors(path, includeLeaf: true, label);
        if (!TryGetAttributes(path, out var attributes)
            || (attributes & FileAttributes.Directory) == 0
            || (attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"The {label} '{path}' must be a regular directory.");
        }
    }

    public static void EnsureRegularFile(string path, string label)
    {
        EnsureSafeAncestors(path, includeLeaf: true, label);
        if (!TryGetAttributes(path, out var attributes)
            || (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
        {
            throw new IOException($"The {label} '{path}' must be a regular non-reparse file.");
        }
    }

    public static bool PathExists(string path)
        => TryGetAttributes(path, out _) || HasLinkTarget(path);

    public static bool TryValidateDirectory(
        string outputPath,
        string projectDirectory,
        string targetDirectory,
        string requiredDirectoryName,
        out string normalizedOutputPath,
        out string error)
    {
        normalizedOutputPath = string.Empty;
        var output = NormalizeDirectory(outputPath);
        var project = NormalizeDirectory(projectDirectory);
        var target = NormalizeDirectory(targetDirectory);
        var root = Path.GetPathRoot(output);
        if (string.IsNullOrWhiteSpace(root)
            || PathsEqual(output, root)
            || PathsEqual(output, project)
            || PathsEqual(output, target)
            || !IsDescendantOf(output, target)
            || !PathsEqual(Path.GetDirectoryName(output) ?? string.Empty, target)
            || !string.Equals(Path.GetFileName(output), requiredDirectoryName, PathComparison)
            || IsSourceDirectory(target, project))
        {
            error = $"It must be a dedicated child directory named '{requiredDirectoryName}' directly under "
                    + "TargetDir, and TargetDir must not be a source directory.";
            return false;
        }

        normalizedOutputPath = output;
        error = string.Empty;
        return true;
    }

    public static bool TryValidateArchive(
        string outputPath,
        string projectDirectory,
        out string normalizedOutputPath,
        out string error)
    {
        normalizedOutputPath = string.Empty;
        var output = Path.GetFullPath(outputPath);
        var project = NormalizeDirectory(projectDirectory);
        var outputDirectoryValue = Path.GetDirectoryName(output);
        if (string.IsNullOrWhiteSpace(outputDirectoryValue))
        {
            error = "It must have a parent directory.";
            return false;
        }

        var outputDirectory = NormalizeDirectory(outputDirectoryValue);
        var root = Path.GetPathRoot(outputDirectory);
        if (string.IsNullOrWhiteSpace(root)
            || PathsEqual(outputDirectory, root)
            || IsSourceDirectory(outputDirectory, project))
        {
            error = "It must be written outside source directories and filesystem roots.";
            return false;
        }
        if (!string.Equals(Path.GetExtension(output), SunderPackageFormat.Extension, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(output)))
        {
            error = $"It must be a file with the '{SunderPackageFormat.Extension}' extension.";
            return false;
        }
        if (Directory.Exists(output))
        {
            error = "It resolves to an existing directory.";
            return false;
        }
        if (File.Exists(output) && (File.GetAttributes(output) & FileAttributes.ReparsePoint) != 0)
        {
            error = "It must not be a symbolic link or reparse point.";
            return false;
        }

        normalizedOutputPath = output;
        error = string.Empty;
        return true;
    }

    public static bool IsReparsePoint(string path)
        => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static string NormalizeDirectory(string path)
        => NormalizeTrustedSystemAliases(path);

    public static string NormalizeTrustedSystemAliases(string path)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!OperatingSystem.IsMacOS()) return fullPath;
        foreach (var name in new[] { "var", "tmp", "etc" })
        {
            var alias = Path.Combine(Path.DirectorySeparatorChar.ToString(), name);
            if ((string.Equals(fullPath, alias, StringComparison.Ordinal)
                 || fullPath.StartsWith(alias + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                && IsTrustedMacOsSystemAlias(alias))
            {
                return "/private" + fullPath;
            }
        }
        return fullPath;
    }

    internal static bool PathsEqual(string left, string right)
        => string.Equals(left, right, PathComparison);

    public static bool IsDescendantOf(string path, string parent)
    {
        var normalizedPath = NormalizeDirectory(path);
        var normalizedParent = NormalizeDirectory(parent);
        var prefix = normalizedParent + Path.DirectorySeparatorChar;
        return normalizedPath.StartsWith(prefix, PathComparison);
    }

    private static bool IsSourceDirectory(string candidate, string project)
        => PathsEqual(candidate, project)
           || PathsEqual(candidate, Path.Combine(project, "Assets"))
           || IsDescendantOf(candidate, Path.Combine(project, "Assets"))
           || PathsEqual(candidate, Path.Combine(project, "src"))
           || IsDescendantOf(candidate, Path.Combine(project, "src"));

    private static StringComparison PathComparison
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static void EnsureExistingDirectory(string path, string label)
    {
        if (!TryGetAttributes(path, out var attributes)
            || (attributes & FileAttributes.Directory) == 0
            || (attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"The {label} '{path}' has unsafe filesystem root '{path}'.");
        }
    }

    private static bool TryGetAttributes(string path, out FileAttributes attributes)
    {
        try
        {
            attributes = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            attributes = default;
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            attributes = default;
            return false;
        }
    }

    private static bool HasLinkTarget(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget is not null
                   || new DirectoryInfo(path).LinkTarget is not null;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or IOException)
        {
            return false;
        }
    }

    private static bool IsTrustedMacOsSystemAlias(string path)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        var name = Path.GetFileName(path);
        if (name is not ("var" or "tmp" or "etc")
            || !string.Equals(
                Path.TrimEndingDirectorySeparator(path),
                Path.Combine(Path.DirectorySeparatorChar.ToString(), name),
                StringComparison.Ordinal))
        {
            return false;
        }
        try
        {
            var target = new DirectoryInfo(path).ResolveLinkTarget(returnFinalTarget: true);
            return target is not null
                   && string.Equals(
                       Path.TrimEndingDirectorySeparator(target.FullName),
                       Path.Combine(Path.DirectorySeparatorChar.ToString(), "private", name),
                       StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
