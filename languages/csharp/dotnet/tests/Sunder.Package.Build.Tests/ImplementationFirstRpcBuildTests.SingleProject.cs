using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using Sunder.Core.TestSupport;
using Sunder.Package.Build.Tasks;
using Sunder.Package.Format;
using Xunit;

namespace Sunder.Package.Build.Tests;

public sealed partial class ImplementationFirstRpcBuildTests
{
    [Fact]
    [Trait("Category", "Artifact")]
    [Trait("Capability", "Process")]
    public async Task SingleProject_PortablePackUsesOneBundleWithOrWithoutCompiledWorker()
    {
        await using var scope = TemporaryDirectoryScope.Create("sunder-portable-package");
        var root = ResolvePhysicalTemporaryPath(scope.GetPath("fixture"));
        var project = Path.Combine(root, "SingleProject.csproj");
        var settings = """
            <PropertyGroup>
              <SunderPackageId>example.generated</SunderPackageId>
              <SunderPackageName>Single Project</SunderPackageName>
              <SunderUiRoot>ui</SunderUiRoot><SunderUiEntry>entry.mjs</SunderUiEntry>
            </PropertyGroup>
            <ItemGroup>
              <SunderUiView Include="example.generated.hello" DisplayName="Hello" Route="/hello"
                            DefaultPlacement="middle" ShowInHotbar="true" />
              <SunderUiView Include="example.generated.settings" DisplayName="Settings" Route="/settings"
                            DefaultPlacement="middle" ShowInHotbar="false" Settings="$(PanelSettings)" />
            </ItemGroup>
            <Target Name="RejectPrebuiltCompilation" BeforeTargets="Build;Compile;CoreCompile;Restore;ResolveReferences;GenerateGlobalUsings"
                    Condition="'$(SunderPackageUsePrebuiltLeaves)' == 'true'"><Error Text="Unexpected prebuilt compilation or restore." /></Target>
            <Target Name="EditAfterBuild" BeforeTargets="_PackSunderPackageAggregateForRid" Condition="'$(ChangeSource)' == 'true'">
              <WriteLinesToFile File="Mixed.cs" Lines="// changed after compiling the Worker" />
            </Target>
            """;
        Directory.CreateDirectory(Path.Combine(root, "ui"));
        await File.WriteAllTextAsync(Path.Combine(root, "ui", "entry.mjs"), "export function mount(){return {dispose(){}}}");
        var sdk = SecurityElement.Escape(Path.Combine(FindRepositoryRoot(), "languages/csharp/dotnet/packages/Sunder.Package.Build/Sdk"));
        await File.WriteAllTextAsync(project, $$"""
            <Project>
              <Import Project="{{sdk}}/Sdk.props" />
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework><Version>7.6.5</Version>
                <SunderPackageUiOnly>true</SunderPackageUiOnly>
                <SunderPackageBuildTaskAssembly>{{SecurityElement.Escape(typeof(GenerateSunderRpcBindingsTask).Assembly.Location)}}</SunderPackageBuildTaskAssembly>
                <SunderPackageBuildTaskSourceIsImmutable>true</SunderPackageBuildTaskSourceIsImmutable>
              </PropertyGroup>
              {{settings}}
              <Import Project="{{sdk}}/Sdk.targets" />
            </Project>
            """);
        var output = Path.Combine(root, "bin/Debug/net11.0");
        var archive = Path.Combine(output, "SingleProject.7.6.5.sunderpkg");
        var dev = Path.Combine(output, "sunder-dev");
        string[] build = ["build", project, "--no-restore", "--disable-build-servers", "--nologo", "-v:quiet"];
        string[] pack = ["msbuild", project, "-t:PackSunderPackage", "-nodeReuse:false", "-nologo", "-v:quiet"];
        AssertSuccess(await RunDotnetAsync(root, ["restore", project, "--disable-build-servers", "--nologo"]));
        using (var assets = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(root, "obj/project.assets.json"))))
        {
            Assert.Empty(assets.RootElement.GetProperty("libraries").EnumerateObject());
            Assert.Equal("net11.0", Assert.Single(assets.RootElement.GetProperty("targets").EnumerateObject()).Name);
        }
        AssertSuccess(await RunDotnetAsync(root, build));
        var standalone = await SunderPortableArchive.InspectDirectoryAsync(dev);
        Assert.False(File.Exists(archive));
        AssertSuccess(await RunDotnetAsync(root, pack));
        Assert.False(Directory.Exists(Path.Combine(output, "sunder-roles")));
        Assert.Empty(standalone.WorkerRids);
        using (var stream = File.OpenRead(archive))
            Assert.Equal(standalone.ContentIdentity, (await SunderPortableArchive.InspectAsync(stream)).ContentIdentity);
        var prior = await File.ReadAllBytesAsync(archive);
        await Reject([.. build, "-p:SunderStacks=true"], "package-authoring.stacks-invalid");
        AssertSuccess(await RunDotnetAsync(root, ["clean", project, "--disable-build-servers", "--nologo", "-v:quiet"]));
        Assert.False(Directory.Exists(dev));

        Assert.Equal(project, await CreateSingleProjectFixtureAsync(root, immutableTasks: true));
        var text = await File.ReadAllTextAsync(project);
        const string portable = "<PropertyGroup><SunderPackagePortable>true</SunderPackagePortable></PropertyGroup>";
        await File.WriteAllTextAsync(project, text.Replace("<Import Project=", portable + settings + "<Import Project=", StringComparison.Ordinal));
        await File.WriteAllTextAsync(Path.Combine(root, "Mixed.cs"),
            SingleProjectSource[..SingleProjectSource.IndexOf("[SunderPackageView", StringComparison.Ordinal)]);
        AssertSuccess(await RunDotnetAsync(root, build));
        var hybrid = await SunderPortableArchive.InspectDirectoryAsync(dev);
        AssertSuccess(await RunDotnetAsync(root, pack));
        Assert.Equal(RuntimeInformation.RuntimeIdentifier, Assert.Single(hybrid.WorkerRids));
        Assert.NotEmpty(hybrid.Package.Provides!);
        Assert.NotEqual(standalone.ContentIdentity, hybrid.ContentIdentity);
        Assert.Equal(standalone.Inventory!.Sha256, hybrid.Inventory!.Sha256);
        Assert.False(Directory.Exists(Path.Combine(output, "sunder-roles", "app", RuntimeInformation.RuntimeIdentifier, "sunder-dev")));
        using (var stream = File.OpenRead(archive))
            Assert.Equal(hybrid.ContentIdentity, (await SunderPortableArchive.InspectAsync(stream)).ContentIdentity);

        var rid = RuntimeInformation.RuntimeIdentifier;
        var handoff = Path.Combine(output, "sunder-targets", rid);
        var evidence = await File.ReadAllBytesAsync(Path.Combine(handoff, "role-inputs.v1.json"));
        var selection = Path.Combine(handoff, "selection.json");
        await File.WriteAllBytesAsync(selection, JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1,
            inputs = new[] { new { runtimeIdentifier = rid, path = "role-inputs.v1.json", sha256 = Convert.ToHexStringLower(SHA256.HashData(evidence)) } } }));
        string[] prebuilt = [.. pack, "-p:SunderPackageUsePrebuiltLeaves=true", "-p:BuildProjectReferences=false",
            "-p:SunderPackagePrebuiltRoleInputsFile=" + selection];
        prior = await File.ReadAllBytesAsync(archive);
        var inputs = HashTree(handoff);
        File.Delete(archive);
        AssertSuccess(await RunDotnetAsync(root, prebuilt));
        Assert.Equal(prior, await File.ReadAllBytesAsync(archive));
        await Reject([.. prebuilt, "-p:SunderPackageUiOnly=true"], "package-authoring.portable-invalid");
        await Reject([.. build, "-p:SunderPackageBrowser=true"], "package-authoring.portable-invalid");
        await Reject([.. build, "-p:SunderStacks=enabled"], "package-authoring.stacks-invalid");
        await Reject([.. build, "-p:OutputType=Exe"], "package-authoring.portable-invalid");
        await Reject([.. prebuilt, "-p:PanelSettings=theme"], "PortableBinding");
        var entry = Path.Combine(root, "ui", "entry.mjs");
        var original = await File.ReadAllBytesAsync(entry);
        await File.AppendAllTextAsync(entry, " // modified after qualification");
        await Reject(prebuilt, "PortableBinding");
        await File.WriteAllBytesAsync(entry, original);
        Assert.Equal(inputs, HashTree(handoff));
        await Reject([.. pack, "-p:ChangeSource=true"], "Worker source or referenced assemblies changed");
        await Reject(["clean", project, "--disable-build-servers", "--nologo", "-v:quiet", "-p:SunderUiRoot=" + dev],
            "separate from generated package outputs");
        Assert.Equal(hybrid.ContentIdentity, (await SunderPortableArchive.InspectDirectoryAsync(dev)).ContentIdentity);
        AssertSuccess(await RunDotnetAsync(root, ["clean", project, "--disable-build-servers", "--nologo", "-v:quiet"]));
        Assert.False(Directory.Exists(dev));
        Assert.Equal(original, await File.ReadAllBytesAsync(entry));

        async Task Reject(string[] args, string error)
        {
            var invalid = await RunDotnetAsync(root, args);
            Assert.NotEqual(0, invalid.ExitCode);
            Assert.Contains(error, invalid.StandardOutput + invalid.StandardError, StringComparison.Ordinal);
            Assert.Equal(prior, await File.ReadAllBytesAsync(archive));
        }
    }

    [Fact]
    [Trait("Category", "Artifact")]
    [Trait("Capability", "Process")]
    public async Task SingleProject_BrowserCompilationIsIsolatedAndRejectsDifferentViewsBeforeWasmPublish()
    {
        await using var scope = TemporaryDirectoryScope.Create("sunder-browser-app");
        var root = ResolvePhysicalTemporaryPath(scope.GetPath("fixture"));
        var project = await CreateSingleProjectFixtureAsync(root, immutableTasks: true);
        var code = SingleProjectSource.Replace(
            """[SunderPackageView("example.generated.view", "Greeting", ViewModel = typeof(GreetingViewModel))]""",
            """
            #if SUNDER_BROWSER
            [SunderPackageView("example.generated.other", "Greeting", ViewModel = typeof(GreetingViewModel))]
            #else
            [SunderPackageView("example.generated.view", "Greeting", ViewModel = typeof(GreetingViewModel))]
            #endif
            """, StringComparison.Ordinal);
        await File.WriteAllTextAsync(Path.Combine(root, "Mixed.cs"), code.Replace(
            "class GreetingView : Avalonia.Controls.UserControl;",
            """
            class GreetingView : Avalonia.Controls.UserControl
            {
            #if SUNDER_BROWSER
                public sealed class PortableControl;
            #else
                public sealed class NativeControl;
                [System.Runtime.InteropServices.DllImport("desktop")]
                public static extern int ReadNativeValue();
            #endif
            }
            """, StringComparison.Ordinal));
        string[] build = ["build", project, "--no-restore", "--disable-build-servers", "--nologo", "-v:quiet",
            "-p:SunderPackageBrowserCompile=true"];
        AssertSuccess(await RunDotnetAsync(root, build));
        var output = Path.Combine(root, "bin/Debug/net11.0");
        var dev = Path.Combine(output, "sunder-dev");
        var before = HashTree(dev);
        var rid = RuntimeInformation.RuntimeIdentifier;
        string Assembly(string role) => Path.Combine(output, "sunder-roles", role, rid, "SingleProject.App.dll");
        foreach (var (option, error) in new[]
        {
            ("SunderBrowserApp=true", "SunderBrowserApp is assigned by the Browser producer"),
            ("DefineConstants=SUNDER_BROWSER", "reserves SUNDER_BROWSER"),
            ("SunderPackageBrowserCompile=auto", "SunderPackageBrowserCompile must be true or false"),
        })
        {
            var rejected = await RunDotnetAsync(root, [.. build[..^1], "-p:" + option]);
            Assert.NotEqual(0, rejected.ExitCode);
            Assert.Contains(error, rejected.StandardOutput + rejected.StandardError, StringComparison.Ordinal);
        }
        Assert.Equal(before, HashTree(dev));
        Assert.False(File.Exists(Assembly("browser")));
        var invalid = await RunDotnetAsync(root, [.. build, "-p:SunderPackageBrowser=true"]);
        Assert.NotEqual(0, invalid.ExitCode);
        var diagnostics = invalid.StandardOutput + invalid.StandardError;
        Assert.True(diagnostics.Contains("differs from the native App in 'views'", StringComparison.Ordinal), diagnostics);
        Assert.Equal(before, HashTree(dev));
        AssertRole(Assembly("app"), ["NativeControl"], ["PortableControl"], ["Sunder.Sdk.Worker"]);
        AssertRole(Assembly("browser"), ["PortableControl"], ["NativeControl"], ["Sunder.Sdk.Worker"]);
        using (var stream = File.OpenRead(Assembly("browser")))
            AggregateSunderPackageTask.RequireBrowserAssembly(stream, "SingleProject.App", entryPoint: true);
        AssertSuccess(await RunDotnetAsync(root, ["clean", project, "--disable-build-servers", "--nologo", "-v:quiet"]));
        Assert.False(File.Exists(Assembly("browser")));
        Assert.False(Directory.Exists(Path.Combine(root, "obj/Debug/net11.0/sunder-browser-analysis", rid, "sunder-rpc")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Artifact")]
    [Trait("Capability", "Process")]
    public async Task SingleProject_OrdinaryBuildCompilesIsolatedRolesAndPreservesOutputsOnInvalidSource(bool immutableTasks)
    {
        await using var scope = TemporaryDirectoryScope.Create("sunder-single-project-build");
        var root = ResolvePhysicalTemporaryPath(scope.GetPath("fixture"));
        var project = await CreateSingleProjectFixtureAsync(root, immutableTasks);
        var sourcePath = Path.Combine(root, "Mixed.cs");
        await File.WriteAllTextAsync(Path.Combine(root, "StorageMigrations.cs"), """
            using Sunder.Sdk.Storage;
            using Sunder.Sdk.Worker;
            namespace Example;
            public sealed class StorageMigrations : ISunderWorkerStorageMigrationProvider, ISunderWorkerStorageMigrationPreparation
            {
                public IReadOnlyList<PackageStorageKeyMigration> StateMigrations { get; } =
                    [PackageStorageKeyMigration.Exact("legacy.value", "current.value")];
                public ValueTask PrepareStorageMigrationsAsync(SunderWorkerMigrationPreparationContext context,
                    CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
            }
            """);
        AssertSuccess(await Build());
        var worker = Path.Combine(root, "bin/Debug/net11.0/sunder-roles/worker", RuntimeInformation.RuntimeIdentifier, "SingleProject.dll");
        var app = Path.Combine(root, "bin/Debug/net11.0/sunder-roles/app", RuntimeInformation.RuntimeIdentifier, "SingleProject.App.dll");
        var analysis = Path.Combine(root, "obj/Debug/net11.0/sunder-analysis", RuntimeInformation.RuntimeIdentifier, "sunder-rpc");
        Assert.True(File.Exists(worker), worker); Assert.True(File.Exists(app), app);
        Assert.True(File.Exists(Path.Combine(analysis, "package-role-plan.v1.json")));
        Assert.False(File.Exists(Path.Combine(root, "bin/Debug/net11.0/SingleProject.dll")));
        foreach (var path in new[] { worker, app })
        {
            using var pdb = File.OpenRead(Path.ChangeExtension(path, ".pdb"));
            using var provider = MetadataReaderProvider.FromPortablePdbStream(pdb);
            var metadata = provider.GetMetadataReader();
            Assert.Contains(sourcePath, metadata.Documents.Select(handle => metadata.GetString(metadata.GetDocument(handle).Name)));
        }
        AssertRole(worker, ["GreetingService", "WorkerEntryPoint", "BackendFormatter", "GreetingLifecycle", "StorageMigrations"], ["GreetingView", "GreetingViewModel", "AppModule"], ["Avalonia.Base", "Avalonia.Controls", "Sunder.Sdk.Avalonia"]);
        AssertRole(app, ["GreetingView", "GreetingViewModel", "AppModule"], ["GreetingService", "WorkerEntryPoint", "BackendFormatter", "GreetingLifecycle", "StorageMigrations"], ["Sunder.Sdk.Worker", "SingleProject"]);
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(app)!, "Sunder.Sdk.Worker.dll")));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(worker)!, "Avalonia.Controls.dll")));
        Assert.DoesNotContain("Sunder.Sdk.Worker", await File.ReadAllTextAsync(Path.ChangeExtension(app, ".deps.json")), StringComparison.Ordinal);
        Assert.DoesNotContain("Avalonia", await File.ReadAllTextAsync(Path.ChangeExtension(worker, ".deps.json")), StringComparison.Ordinal);
        var dev = Path.Combine(root, "bin/Debug/net11.0/sunder-dev");
        var validation = await SunderPackageArchiveInspector.ValidateExtractedPackageAsync(dev);
        Assert.True(validation.Success, string.Join(Environment.NewLine, validation.Errors));
        Assert.Equal(2, validation.Manifest!.Targets!.Count);
        Assert.Contains("storage.key-migration.v1", Assert.Single(validation.Manifest.Targets, target => target!.Role == "runtime")!.RequiredHostCapabilities!);
        Assert.Equal("runtime", Assert.Single(validation.Manifest.Provides!)!.Role);
        var use = Assert.Single(validation.Manifest.UsesContracts!);
        Assert.Equal("app", use!.Role); Assert.True(use.Required);
        var before = new[] { File.GetLastWriteTimeUtc(worker), File.GetLastWriteTimeUtc(app) };
        var beforeDev = HashTree(dev);
        AssertSuccess(await Build());
        Assert.Equal(before, new[] { File.GetLastWriteTimeUtc(worker), File.GetLastWriteTimeUtc(app) });
        foreach (var concurrent in await Task.WhenAll(Build(), Build())) AssertSuccess(concurrent);
        Assert.Equal(before, new[] { File.GetLastWriteTimeUtc(worker), File.GetLastWriteTimeUtc(app) });
        await File.WriteAllTextAsync(sourcePath, SingleProjectSource.Replace("IGreetingService service", "GreetingService service", StringComparison.Ordinal));
        var invalid = await Build();
        Assert.NotEqual(0, invalid.ExitCode); Assert.Contains("role-conflict", invalid.StandardOutput + invalid.StandardError, StringComparison.Ordinal);
        Assert.Equal(before, new[] { File.GetLastWriteTimeUtc(worker), File.GetLastWriteTimeUtc(app) });
        Assert.Equal(beforeDev, HashTree(dev));
        await File.WriteAllTextAsync(sourcePath, SingleProjectSource.Replace("BackendFormatter : IBackendFormatter", "BackendFormatter", StringComparison.Ordinal));
        var missingBinding = await Build();
        Assert.NotEqual(0, missingBinding.ExitCode); Assert.Contains("package-authoring.di-unresolved", missingBinding.StandardOutput + missingBinding.StandardError, StringComparison.Ordinal);
        Assert.Equal(before, new[] { File.GetLastWriteTimeUtc(worker), File.GetLastWriteTimeUtc(app) });
        Assert.Equal(beforeDev, HashTree(dev));
        await File.WriteAllTextAsync(sourcePath, SingleProjectSource);
        var projectText = await File.ReadAllTextAsync(project);
        await File.WriteAllTextAsync(Path.Combine(root, "obj/role-only.cs"), "internal sealed class UnexpectedRoleOnlySource;");
        await File.WriteAllTextAsync(project, projectText.Replace("</Project>", "<ItemGroup Condition=\"'$(SunderPackageCompilationRole)' == 'worker'\"><Compile Include=\"obj/role-only.cs\" /></ItemGroup></Project>", StringComparison.Ordinal));
        var changedEvaluation = await Build();
        Assert.NotEqual(0, changedEvaluation.ExitCode);
        Assert.Contains("evaluated source set changed", changedEvaluation.StandardOutput + changedEvaluation.StandardError, StringComparison.Ordinal);
        Assert.Equal(before, new[] { File.GetLastWriteTimeUtc(worker), File.GetLastWriteTimeUtc(app) });
        await File.WriteAllTextAsync(project, projectText);
        AssertSuccess(await RunDotnetAsync(root, ["build", project, "--no-restore", "--disable-build-servers", "-t:Rebuild", "--nologo", "-v:quiet"]));
        Assert.True(File.Exists(worker)); Assert.True(File.Exists(app));
        AssertSuccess(await RunDotnetAsync(root, ["msbuild", project, "-t:PackSunderPackage", "-nodeReuse:false", "-nologo", "-v:quiet"]));
        Assert.False(File.Exists(Path.Combine(root, "sunder-contracts.owned.json")));
        var archive = Path.Combine(root, "bin/Debug/net11.0/SingleProject.7.6.5.sunderpkg");
        Assert.True(File.Exists(archive));
        var packed = await SunderPackageArchiveInspector.ExtractAndValidateAsync(archive, Path.Combine(root, "extracted"));
        Assert.True(packed.Success, string.Join(Environment.NewLine, packed.Errors));
        Assert.Equal(2, packed.Manifest!.Targets!.Count);
        await File.WriteAllTextAsync(sourcePath, SingleProjectSource[..SingleProjectSource.IndexOf("[SunderPackageView", StringComparison.Ordinal)]);
        AssertSuccess(await Build());
        Assert.False(File.Exists(app));
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(app)!, "sunder-dev")));
        var headless = await SunderPackageArchiveInspector.ValidateExtractedPackageAsync(dev);
        Assert.True(headless.Success, string.Join(Environment.NewLine, headless.Errors));
        Assert.Equal("runtime", Assert.Single(headless.Manifest!.Targets!)!.Role);
        AssertSuccess(await RunDotnetAsync(root, ["clean", project, "--disable-build-servers", "--nologo", "-v:quiet"]));
        Assert.False(File.Exists(worker)); Assert.False(File.Exists(app));
        Assert.False(Directory.Exists(Path.Combine(root, "obj/Debug/net11.0/sunder-rpc")));
        Assert.False(Directory.Exists(analysis));
        Assert.False(Directory.Exists(Path.Combine(root, "bin/Debug/net11.0/sunder-targets", RuntimeInformation.RuntimeIdentifier, "sunder-dev")));
        Assert.False(Directory.Exists(dev));

        Task<ProcessResult> Build() => RunDotnetAsync(root, ["build", project, "--no-restore", "--disable-build-servers", "--nologo", "-v:quiet"]);
    }

    private static async Task<string> CreateSingleProjectFixtureAsync(string root, bool immutableTasks)
    {
        Directory.CreateDirectory(root);
        var repository = FindRepositoryRoot();
        var existing = Path.Combine(repository, "languages/csharp/dotnet/tests/Sunder.Package.Build.TestFixtures/ImplementationFirstRpc");
        File.Copy(Path.Combine(existing, "sunder-contracts.lock.json"), Path.Combine(root, "sunder-contracts.lock.json"));
        await File.WriteAllTextAsync(Path.Combine(root, "Mixed.cs"), SingleProjectSource);
        // Repository generated-file policy must retain the authored nullable context.
        await File.WriteAllTextAsync(Path.Combine(root, ".editorconfig"), "root = true\n\n[*.cs]\ngenerated_code = false\n\n[**/obj/**/*.cs]\ngenerated_code = true\n");
        var taskAssembly = typeof(GenerateSunderRpcBindingsTask).Assembly.Location;
        var references = new[]
        {
            "Sunder.Sdk", "Sunder.Sdk.Worker", "Sunder.Sdk.Avalonia", "Sunder.App.Bridge", "Avalonia.Base", "Avalonia.Controls",
            "Microsoft.Extensions.DependencyInjection",
        };
        var project = Path.Combine(root, "SingleProject.csproj");
        await File.WriteAllTextAsync(project, $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                <Version>7.6.5</Version><SunderPackageProject>true</SunderPackageProject>
                <RuntimeIdentifiers>{{RuntimeInformation.RuntimeIdentifier}}</RuntimeIdentifiers>
                <SelfContained>false</SelfContained><UseAppHost>false</UseAppHost>
                <SunderPackageBuildTaskAssembly>{{SecurityElement.Escape(taskAssembly)}}</SunderPackageBuildTaskAssembly>
                <SunderPackageBuildTaskSourceIsImmutable>{{immutableTasks.ToString().ToLowerInvariant()}}</SunderPackageBuildTaskSourceIsImmutable>
              </PropertyGroup>
              <ItemGroup>
                {{string.Join(Environment.NewLine, references.Select(name => $"<Reference Include=\"{name}\" HintPath=\"{SecurityElement.Escape(Path.Combine(Path.GetDirectoryName(taskAssembly)!, name + ".dll"))}\" Private=\"true\" />"))}}
              </ItemGroup>
              <Import Project="{{SecurityElement.Escape(Path.Combine(repository, "languages/csharp/dotnet/packages/Sunder.Package.Build/build/Sunder.Package.Build.targets"))}}" />
            </Project>
            """);
        AssertSuccess(await RunDotnetAsync(root, ["restore", project, "--disable-parallel", "--nologo"]));
        return project;
    }

    private static void AssertRole(string path, string[] present, string[] absent, string[] forbiddenReferences)
    {
        using var stream = File.OpenRead(path); using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        Assert.Equal(new Version(7, 6, 5, 0), metadata.GetAssemblyDefinition().Version);
        var types = metadata.TypeDefinitions.Select(handle => metadata.GetString(metadata.GetTypeDefinition(handle).Name)).ToArray();
        var references = metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name)).ToArray();
        Assert.All(present, name => Assert.Contains(name, types)); Assert.All(absent, name => Assert.DoesNotContain(name, types));
        Assert.All(forbiddenReferences, name => Assert.DoesNotContain(name, references));
    }

    private const string SingleProjectSource = """
        using Sunder.Generated.Packages.Example_Generated_Services;
        using Sunder.Sdk.Packaging;
        using Sunder.Sdk.Services;
        [assembly: SunderPackage(Id = "example.generated", Name = "Single Project")]
        namespace Example.Generated;
        [SunderService]
        public sealed partial class GreetingService(IBackendFormatter formatter)
        {
            public ValueTask<GreetingResult> GreetAsync(GreetingRequest request, CancellationToken cancellationToken)
                => ValueTask.FromResult(new GreetingResult { Message = formatter.Format(request.Name) });
        }
        public sealed record GreetingRequest { public required string Name { get; init; } }
        public sealed record GreetingResult { public required string Message { get; init; } }
        public interface IBackendFormatter { string Format(string name); }
        public sealed class BackendFormatter : IBackendFormatter { public string? OptionalName { get; set; } public string Format(string name) => name; }
        public sealed class GreetingLifecycle(IGreetingService greeting) : Sunder.Sdk.Worker.ISunderWorkerLifecycleService
        {
            public ValueTask PrepareCandidateAsync(CancellationToken token = default) => ValueTask.CompletedTask;
            public ValueTask CommitGenerationAsync(Sunder.Sdk.Worker.SunderWorkerGenerationContext context, CancellationToken token = default) => ValueTask.CompletedTask;
            public async ValueTask ActivateAsync(Sunder.Sdk.Worker.SunderWorkerContext context, CancellationToken token = default)
                => _ = await greeting.GreetAsync(new GreetingRequest { Name = "activated" }, token);
            public Task Completion => Task.CompletedTask;
            public ValueTask ShutdownAsync(Sunder.Sdk.Worker.SunderWorkerShutdownContext context, CancellationToken token = default) => ValueTask.CompletedTask;
        }
        [SunderPackageView("example.generated.view", "Greeting", ViewModel = typeof(GreetingViewModel))]
        public sealed class GreetingView : Avalonia.Controls.UserControl;
        public sealed class GreetingViewModel(IGreetingService service)
        {
            public ValueTask<GreetingResult> ReadAsync() => service.GreetAsync(new() { Name = "UI" }, default);
        }
        """;
}
