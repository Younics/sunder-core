using System.Runtime.InteropServices;
using System.Security;
using System.Text.Json;
using Sunder.Core.TestSupport;
using Sunder.Package.Build.Tasks;
using Sunder.Package.Format;
using Xunit;

namespace Sunder.Package.Build.Tests;

public sealed partial class ImplementationFirstRpcBuildTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Artifact")]
    [Trait("Capability", "Process")]
    public async Task SingleProject_NugetAndProjectAssetsStayWithinTheirRole(bool sourceSdk)
    {
        await using var scope = TemporaryDirectoryScope.Create("sunder-role-restore-build");
        // Exercise ordinary long package checkout paths too: repeating the analysis
        // dimensions below the immutable cache used to lose Windows NuGet imports.
        var root = ResolvePhysicalTemporaryPath(scope.CreateDirectory("Sunder.Package.Role.Restore.Fixture"));
        var backend = ResolvePhysicalTemporaryPath(scope.CreateDirectory("backend"));
        var feed = scope.CreateDirectory("offline-feed");
        var repository = FindRepositoryRoot();
        var packages = Path.Combine(repository, "languages/csharp/dotnet/packages");
        var baseline = Path.Combine(repository, "languages/csharp/dotnet/tests/Sunder.Package.Build.TestFixtures/ImplementationFirstRpc");
        File.Copy(Path.Combine(baseline, "sunder-contracts.lock.json"), Path.Combine(root, "sunder-contracts.lock.json"));
        await File.WriteAllTextAsync(Path.Combine(backend, "Backend.Library.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><Nullable>enable</Nullable><NuGetAudit>false</NuGetAudit></PropertyGroup>
              <ItemGroup><PackageReference Include="Microsoft.Data.Sqlite" Version="11.0.1" /></ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(backend, "Engine.cs"), """
            namespace Backend;
            public static class Engine
            {
                public static string Render(string name)
                {
                    using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = "select $name";
                    command.Parameters.AddWithValue("$name", name);
                    return (string)command.ExecuteScalar()!;
                }
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "Mixed.cs"), "using Avalonia.Controls;\n" + SingleProjectSource
            .Replace("public string Format(string name) => name;", "public string Format(string name) => Backend.Engine.Render(name);", StringComparison.Ordinal)
            .Replace("GreetingView : Avalonia.Controls.UserControl", "GreetingView : UserControl", StringComparison.Ordinal));
        var taskAssembly = typeof(GenerateSunderRpcBindingsTask).Assembly.Location;
        var sdkReferences = sourceSdk
            ? string.Join(Environment.NewLine, new[] { "Sunder.Sdk.Worker", "Sunder.Sdk.Avalonia" }
                .Select(name => $"<ProjectReference Include=\"{SecurityElement.Escape(Path.Combine(packages, name, name + ".csproj"))}\" />"))
            : string.Join(Environment.NewLine, new[] { "Sunder.Sdk", "Sunder.Sdk.Worker", "Sunder.Sdk.Avalonia", "Sunder.App.Bridge" }
                .Select(name => $"<Reference Include=\"{name}\" HintPath=\"{SecurityElement.Escape(Path.Combine(Path.GetDirectoryName(taskAssembly)!, name + ".dll"))}\" Private=\"true\" />"));
        var project = Path.Combine(root, "RestoreRoles.csproj");
        await File.WriteAllTextAsync(project, $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>
                <Version>7.6.5</Version><SunderPackageProject>true</SunderPackageProject><NuGetAudit>false</NuGetAudit>
                <RuntimeIdentifiers>{{RuntimeInformation.RuntimeIdentifier}}</RuntimeIdentifiers><SelfContained>false</SelfContained><UseAppHost>false</UseAppHost>
                <SunderPackageBuildTaskAssembly>{{SecurityElement.Escape(taskAssembly)}}</SunderPackageBuildTaskAssembly>
                <SunderPackageBuildTaskSourceIsImmutable>true</SunderPackageBuildTaskSourceIsImmutable>
                <SunderPackageBuildProject>no-task-source.csproj</SunderPackageBuildProject>
              </PropertyGroup>
              <ItemGroup>
                {{sdkReferences}}
                <ProjectReference Include="../backend/Backend.Library.csproj" />
                <PackageReference Include="Avalonia" Version="12.2.2" />
                <PackageReference Include="Microsoft.Extensions.DependencyInjection" Version="11.0.1" />
              </ItemGroup>
              <Import Project="{{SecurityElement.Escape(Path.Combine(packages, "Sunder.Package.Build/build/Sunder.Package.Build.targets"))}}" />
              <Target Name="AssertRoleBuildImports" BeforeTargets="CoreCompile" Condition="'$(SunderPackageCompilationRole)' != ''">
                <Error Condition="'$(SunderPackageCompilationRole)' == 'worker' and '$(AvaloniaBuildTasksLocation)' != ''" Text="UI NuGet build imports leaked into Worker." />
                <Error Condition="'$(SunderPackageCompilationRole)' == 'app' and '$(AvaloniaBuildTasksLocation)' == ''" Text="App lost its evaluated UI build imports." />
              </Target>
            </Project>
            """);
        AssertSuccess(await RunDotnetAsync(root, ["restore", project, "--disable-parallel", "--nologo"]));
        var offline = $"-p:RestoreSources={feed}";
        AssertSuccess(await RunDotnetAsync(root, ["build", project, "--no-restore", "--disable-build-servers", "--nologo", "-v:quiet", offline]));
        var worker = Path.Combine(root, "bin/Debug/net11.0/sunder-roles/worker", RuntimeInformation.RuntimeIdentifier);
        var app = Path.Combine(root, "bin/Debug/net11.0/sunder-roles/app", RuntimeInformation.RuntimeIdentifier);
        Assert.True(File.Exists(Path.Combine(worker, "Backend.Library.dll")));
        Assert.True(File.Exists(Path.Combine(worker, "Microsoft.Data.Sqlite.dll")));
        Assert.Contains(Directory.EnumerateFiles(worker, "*", SearchOption.AllDirectories), path => Path.GetFileName(path) is "libe_sqlite3.dylib" or "libe_sqlite3.so" or "e_sqlite3.dll");
        Assert.DoesNotContain(Directory.EnumerateFiles(app, "*", SearchOption.AllDirectories), path => Path.GetFileName(path).Contains("sqlite", StringComparison.OrdinalIgnoreCase));
        Assert.False(File.Exists(Path.Combine(app, "Backend.Library.dll")));
        Assert.DoesNotContain("Avalonia", await File.ReadAllTextAsync(Path.Combine(worker, "RestoreRoles.deps.json")), StringComparison.Ordinal);
        var appDependencies = await File.ReadAllTextAsync(Path.Combine(app, "RestoreRoles.App.deps.json"));
        Assert.DoesNotContain("Sqlite", appDependencies, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Backend.Library", appDependencies, StringComparison.Ordinal);
        await AssertRoleDependencyProbeAsync(scope.CreateDirectory("native probe"), worker);
        using (var plan = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(root, "obj/Debug/net11.0/sunder-analysis", RuntimeInformation.RuntimeIdentifier, "sunder-rpc/package-role-plan.v1.json"))))
        {
            Assert.Equal(Path.Combine(root, "obj", "sunder-package-compilations"), plan.RootElement.GetProperty("compilationCacheRoot").GetString());
            // SQLitePCLRaw 3 sources the native e_sqlite3 assets from the SQLite package.
            var workerLibraries = plan.RootElement.GetProperty("workerDependencies").GetProperty("libraries").EnumerateArray();
            var appLibraries = plan.RootElement.GetProperty("appDependencies").GetProperty("libraries").EnumerateArray();
            Assert.Contains(workerLibraries, value => value.GetString()!.StartsWith("SQLite/", StringComparison.Ordinal));
            Assert.DoesNotContain(appLibraries, value => value.GetString()!.StartsWith("SQLite/", StringComparison.Ordinal)
                || value.GetString()!.StartsWith("Backend.Library/", StringComparison.Ordinal));
        }
        AssertSuccess(await RunDotnetAsync(root, ["msbuild", project, "-t:PackSunderPackage", "-nodeReuse:false", "-nologo", "-v:quiet", offline]));
        var archive = Path.Combine(root, "bin/Debug/net11.0/RestoreRoles.7.6.5.sunderpkg");
        var inspection = await SunderPackageArchiveInspector.ExtractAndValidateAsync(archive, scope.GetPath("extracted"));
        Assert.True(inspection.Success, string.Join(Environment.NewLine, inspection.Errors));
        Assert.Equal(2, inspection.Manifest!.Targets!.Count);
        foreach (var result in await Task.WhenAll(
                     RunDotnetAsync(root, ["build", project, "--no-restore", "--disable-build-servers", "--nologo", "-v:quiet", offline]),
                     RunDotnetAsync(root, ["clean", project, "--disable-build-servers", "--nologo", "-v:quiet", "-p:BuildProjectReferences=false", offline]))) AssertSuccess(result);
        AssertSuccess(await RunDotnetAsync(root, ["build", project, "--no-restore", "--disable-build-servers", "--nologo", "-v:quiet", offline]));
        Assert.True(File.Exists(Path.Combine(worker, "Backend.Library.dll")));
    }

    private static async Task AssertRoleDependencyProbeAsync(string root, string worker)
    {
        // Native provider caches can outlive a collectible load context. A child
        // process retains the real SQLite probe and releases every image handle
        // before the subsequent build/clean race and strict directory cleanup.
        var project = Path.Combine(root, "NativeProbe.csproj");
        await File.WriteAllTextAsync(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType>
                <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>
                <UseAppHost>false</UseAppHost><NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "Program.cs"), """
            using System.Reflection;
            using System.Runtime.Loader;
            var context = new RoleDependencyLoadContext(args[0]);
            var assembly = context.LoadFromAssemblyPath(Path.Combine(args[0], "Backend.Library.dll"));
            Console.WriteLine(assembly.GetType("Backend.Engine", throwOnError: true)!.GetMethod("Render")!.Invoke(null, ["native role closure"]));
            sealed class RoleDependencyLoadContext(string root) : AssemblyLoadContext
            {
                protected override Assembly? Load(AssemblyName name)
                {
                    var path = Path.Combine(root, name.Name + ".dll");
                    return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
                }
                protected override nint LoadUnmanagedDll(string name)
                {
                    foreach (var file in new[] { name, name + ".dll", "lib" + name + ".so", "lib" + name + ".dylib" })
                    {
                        var path = Path.Combine(root, file);
                        if (File.Exists(path)) return LoadUnmanagedDllFromPath(path);
                    }
                    return 0;
                }
            }
            """);
        AssertSuccess(await RunDotnetAsync(root, ["build", project, "--disable-build-servers", "--nologo", "-v:quiet"]));
        var result = await RunDotnetAsync(root, [Path.Combine(root, "bin/Debug/net11.0/NativeProbe.dll"), worker]);
        AssertSuccess(result);
        Assert.Equal("native role closure", result.StandardOutput.Trim());
    }
}
