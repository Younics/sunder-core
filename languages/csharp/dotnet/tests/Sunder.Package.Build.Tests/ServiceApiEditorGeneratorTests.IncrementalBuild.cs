using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;
using Sunder.Core.TestSupport;
using Xunit;

namespace Sunder.Package.Build.Tests;

public sealed partial class ServiceApiEditorGeneratorTests
{
    [Fact]
    [Trait("Category", "Artifact")]
    [Trait("Capability", "Process")]
    [Trait("Capability", "Filesystem")]
    public async Task PortableAnalyzer_RestoreRebuildsOlderSelectedContractsWithoutDisablingIncrementality()
    {
        await using var scope = TemporaryDirectoryScope.Create("sunder-editor-restore-inputs");
        var editor = XDocument.Load(EditorProjectPath()).Root!;
        var target = Assert.Single(editor.Elements("Target"),
            element => (string?)element.Attribute("Name") == "_BuildSunderEditorGenerator");
        var project = scope.GetPath("EditorContract.csproj");
        // Exercise the real compile target in isolation, not a second copy of its
        // incremental policy or a rebuild of every task/package dependency.
        new XDocument(new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            XElement.Parse("""
                <PropertyGroup>
                  <TargetFramework>net11.0</TargetFramework>
                  <NuGetAudit>false</NuGetAudit>
                </PropertyGroup>
                """),
            new XElement("PropertyGroup", editor.Elements("PropertyGroup").Elements()
                .Where(element => element.Name.LocalName.StartsWith("_SunderEditor", StringComparison.Ordinal))),
            new XElement("ItemGroup", editor.Elements("ItemGroup").Elements("PackageDownload"),
                new XElement("_SunderEditorSource", new XAttribute("Include", "Contract.cs")),
                editor.Elements("ItemGroup").Elements("_SunderEditorReference")),
            new XElement("Target", new XAttribute("Name", "_AcquireSunderPackageBuildTaskSourceLockForOwner")),
            new XElement(target))).Save(project);
        scope.WriteAllText("Contract.cs", """
            public static class SelectedContract
            {
                public static System.Collections.Immutable.ImmutableArray<int> Value => default;
            }
            """);
        var output = scope.GetPath("obj/Debug/net11.0/sunder-editor-generator/Sunder.Package.Build.Editor.dll");
        await Restore("11.0.1");
        await Build("11.0.1");
        Assert.Equal(new Version(11, 0, 0, 0), ImmutableVersion());
        var stamp = File.GetLastWriteTimeUtc(output);
        await Build("11.0.1");
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(output));

        var projectStamp = File.GetLastWriteTimeUtc(project);
        await Restore("9.0.21");
        Assert.Equal(projectStamp, File.GetLastWriteTimeUtc(project));
        await Build("9.0.21");
        Assert.Equal(new Version(9, 0, 0, 0), ImmutableVersion());
        stamp = File.GetLastWriteTimeUtc(output);
        await Build("9.0.21");
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(output));

        Task Restore(string version) => Run("restore", project, "--nologo", "--disable-parallel",
            "-p:RestoreLockedMode=false", "-p:_SunderEditorImmutableVersion=" + version);
        Task Build(string version) => Run("msbuild", project, "-nologo", "-nodeReuse:false",
            "-t:_BuildSunderEditorGenerator", "-p:_SunderEditorImmutableVersion=" + version);

        async Task Run(params string[] arguments)
        {
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                WorkingDirectory = scope.RootPath, UseShellExecute = false,
            };
            start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            // An explicit cache can lack the trailing separator of the default NuGet root.
            start.Environment["NUGET_PACKAGES"] = Path.TrimEndingDirectorySeparator(
                Environment.GetEnvironmentVariable("NUGET_PACKAGES") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages"));
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            await using var process = CapturedProcess.Start(start);
            await process.EnsureSuccessAsync(TimeSpan.FromMinutes(2));
        }

        Version ImmutableVersion()
        {
            using var stream = File.OpenRead(output);
            using var pe = new PEReader(stream);
            var metadata = pe.GetMetadataReader();
            return Assert.Single(metadata.AssemblyReferences.Select(metadata.GetAssemblyReference),
                reference => metadata.GetString(reference.Name) == "System.Collections.Immutable").Version;
        }
    }

    private static string EditorProjectPath()
        => Path.Combine(PackageManifestFixture.FindRepositoryRoot(),
            "languages/csharp/dotnet/packages/Sunder.Package.Build/Sunder.Package.Build.csproj");
}
