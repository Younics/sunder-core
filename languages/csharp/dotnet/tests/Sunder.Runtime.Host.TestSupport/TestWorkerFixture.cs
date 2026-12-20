using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sunder.Runtime.Host.Services;

namespace Sunder.Runtime.Host.TestSupport;

internal static class TestWorkerFixture
{
    internal const string AssemblyFileName = "Sunder.Runtime.Host.TestWorker.dll";
    private const string DependencyFileName = "Sunder.Runtime.Host.TestWorker.deps.json";
    private const string RuntimeConfigFileName = "Sunder.Runtime.Host.TestWorker.runtimeconfig.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    internal static string AssemblyPath => Path.Combine(OutputDirectory, AssemblyFileName);

    internal static string CopyAppHost(string destination)
    {
        const string baseName = "Sunder.Runtime.Host.Tests.TestWorkerAppHost";
        var fileName = OperatingSystem.IsWindows() ? baseName + ".exe" : baseName;
        var source = Path.Combine(AppContext.BaseDirectory, fileName);
        var target = Path.Combine(destination, fileName);
        File.Copy(source, target, overwrite: true);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(target, File.GetUnixFileMode(source));
        }
        // This synthetic runtime root must boot without DOTNET_ROOT or a global
        // install, just like a real execution-runtime root. Copy only the running
        // framework and matching hostfxr; never symlink or re-enable ambient lookup.
        var runtime = new DirectoryInfo(Path.TrimEndingDirectorySeparator(RuntimeEnvironment.GetRuntimeDirectory()));
        var dotNetRoot = Path.GetDirectoryName(DotNetHostPath)!;
        CopyRuntimeTree(Path.Combine(dotNetRoot, "host", "fxr", runtime.Name),
            Path.Combine(destination, "host", "fxr", runtime.Name));
        CopyRuntimeTree(runtime.FullName, Path.Combine(destination, "shared", "Microsoft.NETCore.App", runtime.Name));
        return target;
    }

    private static void CopyRuntimeTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var path in Directory.EnumerateFiles(source))
        {
            var target = Path.Combine(destination, Path.GetFileName(path));
            File.Copy(path, target);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(target, File.GetUnixFileMode(path));
        }
        foreach (var path in Directory.EnumerateDirectories(source))
        {
            CopyRuntimeTree(path, Path.Combine(destination, Path.GetFileName(path)));
        }
    }

    internal static string DotNetHostPath
    {
        get
        {
            var runtimeDirectory = new DirectoryInfo(Path.TrimEndingDirectorySeparator(
                RuntimeEnvironment.GetRuntimeDirectory()));
            var dotNetRoot = runtimeDirectory.Parent?.Parent?.Parent
                             ?? throw new DirectoryNotFoundException("The current .NET root is unavailable.");
            var path = Path.Combine(
                dotNetRoot.FullName,
                OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (!File.Exists(path))
            {
                throw new FileNotFoundException("The current .NET host is unavailable.", path);
            }
            return path;
        }
    }

    internal static void CopyPayload(string destination, string? rid = null, int dotNetMajor = 11)
    {
        Directory.CreateDirectory(destination);
        foreach (var fileName in new[] { AssemblyFileName, DependencyFileName, RuntimeConfigFileName })
        {
            var source = Path.Combine(OutputDirectory, fileName);
            var target = Path.Combine(destination, fileName);
            if (fileName == DependencyFileName)
            {
                WriteDependencyManifestForRid(
                    source,
                    target,
                    rid ?? PackageTargetSelection.GetCurrentRuntimeIdentifier(),
                    dotNetMajor);
            }
            else if (fileName == RuntimeConfigFileName && dotNetMajor != Environment.Version.Major)
            {
                // Historical metadata is for inactive installation fixtures only.
                var config = JsonNode.Parse(File.ReadAllBytes(source))!;
                var options = config["runtimeOptions"]!;
                options["tfm"] = $"net{dotNetMajor}.0";
                options["framework"]!["version"] = $"{dotNetMajor}.0.0";
                File.WriteAllText(target, config.ToJsonString(JsonOptions));
            }
            else
            {
                File.Copy(source, target, overwrite: true);
            }
        }
    }

    internal static ProcessStartInfo CreateProcessStartInfo(
        string workingDirectory,
        string? assemblyPath = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = DotNetHostPath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add(Path.GetFullPath(assemblyPath ?? AssemblyPath));
        return startInfo;
    }

    internal static ProcessStartInfo CreateAppHostProcessStartInfo(
        string appHostPath,
        string workingDirectory)
        => new()
        {
            FileName = Path.GetFullPath(appHostPath),
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

    private static string OutputDirectory
    {
        get
        {
            // Bind the fixture to its actual project dependency, including alternate
            // output layouts. Parent-directory names are not build configurations.
            var path = typeof(TestWorkerFixture).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .SingleOrDefault(attribute => attribute.Key == "Sunder.TestWorker.AssemblyPath")?.Value;
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path))
                throw new FileNotFoundException("Build the owning test project to produce its exact Worker dependency.", path);
            return Path.GetDirectoryName(path)!;
        }
    }

    private static void WriteDependencyManifestForRid(string sourcePath, string destinationPath, string rid, int dotNetMajor)
    {
        var document = JsonNode.Parse(File.ReadAllText(sourcePath))?.AsObject()
                       ?? throw new InvalidDataException("The test Worker dependency manifest is empty.");
        var runtimeTarget = document["runtimeTarget"]?.AsObject()
                            ?? throw new InvalidDataException("The test Worker dependency manifest has no runtime target.");
        var sourceTargetName = runtimeTarget["name"]?.GetValue<string>()
                               ?? throw new InvalidDataException("The test Worker dependency manifest has no runtime target name.");
        var targets = document["targets"]?.AsObject()
                      ?? throw new InvalidDataException("The test Worker dependency manifest has no target graph.");
        var targetGraph = targets[sourceTargetName]
                          ?? throw new InvalidDataException("The test Worker dependency manifest has no selected target graph.");
        var targetName = $".NETCoreApp,Version=v{dotNetMajor}.0/{rid}";
        if (!string.Equals(sourceTargetName, targetName, StringComparison.Ordinal))
        {
            targets.Remove(sourceTargetName);
            targets[targetName] = targetGraph;
            runtimeTarget["name"] = targetName;
        }
        File.WriteAllText(destinationPath, document.ToJsonString(JsonOptions));
    }
}
