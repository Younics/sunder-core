using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sunder.Core.TestSupport;
using Sunder.Package.Build.Authoring;
using Sunder.Package.Build.Tasks;
using Sunder.Package.Format;
using Sunder.Sdk.Abstractions;
using Xunit;

namespace Sunder.Package.Build.Tests;

public sealed class BrowserPresentationBuildTests
{
    [Fact]
    public void BrowserPublisherAcceptsAssemblyBuildMetadataWithoutChangingTheRelease()
    {
        foreach (var value in new[] { "12.2.2", "12.2.2+abcd123" })
            Assert.Equal(new Version(12, 2, 2), AggregateSunderPackageTask.BrowserAvaloniaVersion(value));
        foreach (var value in new[] { null, "12.2", "12.2.2-preview.1+abc", "12.2.2+bad;Version=other" })
            Assert.Throws<InvalidDataException>(() => AggregateSunderPackageTask.BrowserAvaloniaVersion(value));
    }

    [Fact]
    public void AlternateCompilationPreservesViewsAndAddsOnlyTheBrowserSymbol()
    {
        static JsonElement Plan(string[] symbols, string view = "example.ui.home", string rid = "linux-x64") =>
            JsonSerializer.SerializeToElement(new
            {
                schemaVersion = 1, hasApp = true, projectIdentity = "Example", configuration = "Release",
                targetFramework = "net11.0", runtimeIdentifier = rid, assemblyName = "Example",
                packageId = "example.ui", packageVersion = "1.2.0", lockSha256 = new string('a', 64),
                views = new[] { new { viewId = view } }, defineConstants = symbols,
            });
        string[] symbols = ["RELEASE", "SUNDER_BROWSER", "TRACE"];
        var native = Plan(["RELEASE", "TRACE"]);
        var portable = Plan(symbols);
        AggregateSunderPackageTask.RequireMatchingAppPlans(native, portable);
        foreach (var other in new[] { native, Plan(symbols, "example.ui.other"), Plan(symbols, rid: "win-x64"),
                     Plan(["RELEASE", "SUNDER_BROWSER"]), Plan(["EXTRA", .. symbols]) })
            Assert.Throws<InvalidDataException>(() => AggregateSunderPackageTask.RequireMatchingAppPlans(native, other));
        Assert.Throws<InvalidDataException>(() => AggregateSunderPackageTask.RequireMatchingAppPlans(portable, portable));
    }

    [Fact]
    public void AlternateAppCannotChangeTheContractOrRequestAdditionalRights()
    {
        static SunderPackageManifest Manifest(string capability = "app-bridge.v1", string id = "example.ui") => new()
        {
            Id = id,
            Targets = [new() { Role = "app", Kind = "avalonia", RequiredHostCapabilities = [capability] }],
        };
        AggregateSunderPackageTask.RequireMatchingAppManifests(Manifest(), Manifest());
        foreach (var other in new[] { Manifest("rpc.v1"), Manifest(id: "example.other"), new SunderPackageManifest() })
            Assert.Throws<InvalidDataException>(() => AggregateSunderPackageTask.RequireMatchingAppManifests(Manifest(), other));

        static string Receipt(string input, string action = "invoke") => JsonSerializer.Serialize(new
        {
            inputFingerprint = input, role = "app", contracts = new[] { new { contractId = "example.api", actions = new[] { action } } },
        });
        ManageSunderPackageRoleInputsTask.RequireMatchingBrowserReceipt(Receipt("native"), Receipt("browser"), "browser");
        foreach (var other in new[] { Receipt("stale"), Receipt("browser", "subscribe") })
            Assert.Throws<InvalidDataException>(() => ManageSunderPackageRoleInputsTask.RequireMatchingBrowserReceipt(
                Receipt("native"), other, "browser"));
    }

    [Fact]
    public void AlternateAppMayOmitDesktopServicesWithoutChangingNativeRequirements()
    {
        static SunderPackageManifest App(string[] capabilities, string rid = "linux-x64") => new()
        {
            Id = "example.ui",
            Targets = [new() { Role = "app", Kind = "avalonia", Rid = rid, RequiredHostCapabilities = capabilities }],
        };
        string[] common = ["app-bridge.v1", "core.v1", "rpc.consumer-requirements.v1", "rpc.v1", "settings.v1", "views.v1"];
        string[] desktop = ["app-state-updates.v1", "package-development.v1", "storage.v1", "worker-execution-observations.v1"];
        var native = App([.. common, .. desktop]);
        var portable = App(common);
        AggregateSunderPackageTask.RequireMatchingAppManifests(native, portable);
        AggregateSunderPackageTask.RequireMatchingAppManifests(native, App([.. common, "storage.v1"]));
        Assert.Equal(common.Concat(desktop), native.Targets!.Single()!.RequiredHostCapabilities!);
        Assert.Equal(common, portable.Targets!.Single()!.RequiredHostCapabilities!);

        foreach (var other in new[] { native, App([.. common, "notifications.v1"]), App([.. common, "rpc.call-ownership.v1"]),
                     App([.. common, "unknown.v1"]), App([.. common, "views.v1"]), App(common, "win-x64") })
            Assert.Throws<InvalidDataException>(() => AggregateSunderPackageTask.RequireMatchingAppManifests(portable, other));
        foreach (var required in common.Append("unknown.v1"))
        {
            var without = App(common.Where(item => item != required).ToArray());
            var withRequirement = required == "unknown.v1" ? App([.. common, required]) : native;
            Assert.Throws<InvalidDataException>(() => AggregateSunderPackageTask.RequireMatchingAppManifests(withRequirement, without));
        }
    }

    [Fact]
    public void PrebuiltAlternateAppKeepsTheSourceTreeRestoreAndAccessPolicy()
    {
        static SunderPrebuiltFile File(string path, char hash = 'a') => new(path, 20, new string(hash, 64));
        var native = new SunderPrebuiltFrame("example.ui", "1.0.0", "Example.csproj", "Example", "Release", "net11.0",
            "linux-x64", "Example", "owned.json", new string('b', 64), "lock.json", new string('c', 64),
            new(StringComparer.Ordinal) { ["DefineConstants"] = "RELEASE", ["SunderBrowserSetting"] = "theme" },
            [new("compile", "Desktop.cs", new())], [File("Browser.cs"), File("Desktop.cs")], [File("Build.dll")],
            [File("compile:Desktop.cs"), File("restore:graph")]);
        var portable = native with
        {
            Properties = new(native.Properties, StringComparer.Ordinal) { ["DefineConstants"] = "SUNDER_BROWSER;RELEASE" },
            Items = [new("compile", "Browser.cs", new())],
            ExternalInputs = [File("compile:Browser.cs"), File("restore:graph")],
        };
        ManageSunderPackageRoleInputsTask.RequireMatchingBrowserInputs(native, portable);
        var app = new SunderPrebuiltRole("app", [], [File("generated.cs")], [], [], "{}");
        var hash = new string('e', 64);
        var evidence = new SunderPrebuiltEvidence(1, native, new(hash, hash, true, [app with { Role = "worker" }, app]),
            "sunder-dev", [File("manifest/sunder-package.json")], new(portable, hash, hash, app));
        using var schema = JsonDocument.Parse(System.IO.File.ReadAllBytes(Path.Combine(
            PackageManifestFixture.FindRepositoryRoot(), "specs/package/v1/prebuilt-role-inputs/evidence.schema.json")));
        bool Matches(SunderPrebuiltEvidence value)
        {
            using var document = JsonDocument.Parse(SunderPrebuiltRoleInputs.Write(value));
            return JsonSchemaTestValidator.IsValid(schema.RootElement, document.RootElement);
        }
        Assert.True(Matches(evidence));
        Assert.True(Matches(evidence with { BrowserApp = null }));
        Assert.False(Matches(evidence with { BrowserApp = evidence.BrowserApp! with { App = app with { Role = "worker" } } }));
        foreach (var other in new[]
        {
            portable with { Sources = [File("Browser.cs")] },
            portable with { Toolset = [File("Build.dll", 'f')] },
            portable with { ExternalInputs = [File("restore:graph", 'f')] },
            portable with { ExternalInputs = [File("generator:Different.dll"), File("restore:graph")] },
            portable with { Properties = native.Properties },
            portable with { Properties = new(portable.Properties, StringComparer.Ordinal) { ["DefineConstants"] = "SUNDER_BROWSER;DEBUG" } },
            portable with { Properties = new(portable.Properties, StringComparer.Ordinal) { ["SunderBrowserSetting"] = "apiKey" } },
            portable with { PackageVersion = "2.0.0" },
        })
            Assert.Throws<InvalidDataException>(() => ManageSunderPackageRoleInputsTask.RequireMatchingBrowserInputs(native, other));
    }

    [Fact]
    public void PrebuiltBrowserLinksBindTheExactViewOwnersAndParameterNames()
    {
        const string route = "example.ui:example.ui.source:example.other:example.other.target:sessionId,turnId";
        const string local = "example.ui:example.ui.source:example.ui:example.ui.target:sessionId";
        var target = new SunderPackageTargetManifest
        {
            Views =
            [
                new() { ViewId = "example.ui.source", ShowInHotbar = true },
                new() { ViewId = "example.ui.target", ShowInHotbar = true },
                new() { ViewId = "example.ui.settings", ShowInHotbar = false },
            ],
        };
        var properties = new Dictionary<string, string> { ["SunderBrowserViewLink"] = local + ";" + route };
        var bytes = AggregateSunderPackageTask.BrowserLinks("example.ui", target, properties["SunderBrowserViewLink"]);
        Assert.Equal(route + "\n" + local, System.Text.Encoding.UTF8.GetString(bytes));
        var file = new SunderPrebuiltFile("payload/app/browser-wasm/sunder-view-links.v1.txt",
            bytes.Length, SunderPrebuiltRoleInputs.Hash(bytes));
        void Check(params SunderPrebuiltFile[] files)
            => ManageSunderPackageRoleInputsTask.RequireBrowserLinks("example.ui", properties, target, files);
        Check(file);
        Assert.Throws<InvalidDataException>(() => Check());
        Assert.Throws<InvalidDataException>(() => Check(file with { Path = "payload/shared/sunder-view-links.v1.txt" }));
        Assert.Throws<InvalidDataException>(() => Check(file with { Sha256 = new('e', 64) }));
        foreach (var invalid in new[] { local + ";" + local, local.Replace("target", "settings"),
                     local.Replace("source", "unknown"), route + ",*", route.Replace("example.other:", "wrong:") })
            Assert.Throws<InvalidDataException>(() => AggregateSunderPackageTask.BrowserLinks("example.ui", target, invalid));
        properties["SunderBrowserViewLink"] = route;
        Assert.Throws<InvalidDataException>(() => Check(file));
        properties["SunderBrowserViewLink"] = "";
        Assert.Throws<InvalidDataException>(() => Check(file));
        Check();
        properties.Clear();
        Assert.Throws<InvalidDataException>(() => Check());
    }

    [Fact]
    public void PrebuiltPresentationRequiresTheEvaluatedMethodAndSettingSelections()
    {
        var properties = new Dictionary<string, string>
        {
            ["SunderBrowserRpcMethod"] = "example.api:users:watch;example.api:users:list",
            ["SunderBrowserSetting"] = "theme;locale",
            ["SunderBrowserStackProvider"] = "example.workspaces;example.profiles",
        };
        var leaf = new SunderPackageTargetManifest
        {
            BrowserAccess = new(["example.api:users:list", "example.api:users:watch"], ["locale", "theme"])
                { StackProviders = ["example.profiles", "example.workspaces"] },
        };
        void Verify() => ManageSunderPackageRoleInputsTask.RequireBrowserAccess(properties, leaf);
        Verify();
        foreach (var key in properties.Keys.ToArray())
        {
            var original = properties[key];
            properties[key] = original.Split(';')[0];
            Assert.Throws<InvalidDataException>(Verify);
            properties[key] = "";
            Assert.Throws<InvalidDataException>(Verify);
            properties.Remove(key);
            Assert.Throws<InvalidDataException>(Verify);
            properties[key] = original;
        }
        Verify();
        Assert.Throws<InvalidDataException>(() => ManageSunderPackageRoleInputsTask.RequireBrowserAccess(properties, new()));
    }

    [Fact]
    public void DerivesViewsAndPortableRequirementsFromTheAppPlan()
    {
        var app = new SunderPackageTargetManifest
        {
            Role = "app", Kind = "avalonia", Rid = "linux-x64", SdkVersion = "1.3.0",
            AvaloniaVersion = "12.2.2", TargetFramework = "net11.0",
            RequiredHostCapabilities = ["app-bridge.v1", "rpc.v1", "rpc.call-ownership.v1", "native-browser.v1",
                "settings-views.v1", "settings.v1", "settings.schema.v1", "storage.v1"],
        };
        SunderPackageRoleView home = new("Home", "Model", false, "example.ui.home", "Home",
            "Assets/home.svg", (int)PackageViewPlacement.RightBottom);
        SunderPackageRoleView settings = new("Settings", null, true, null, null, null, 0);
        var target = AggregateSunderPackageTask.BrowserManifest("example.ui", app, [settings, home],
            "example.directory:users:watch;example.directory:users:list", "theme;locale", "example.workspaces;example.profiles");
        Assert.Equal(["example.directory:users:list", "example.directory:users:watch"], target.BrowserAccess!.RpcMethods);
        Assert.Equal(["locale", "theme"], target.BrowserAccess.Settings);
        Assert.Equal(["example.profiles", "example.workspaces"], target.BrowserAccess.StackProviders);
        var visual = AggregateSunderPackageTask.BrowserManifest("example.ui", app, [home]);
        Assert.Empty(visual.BrowserAccess!.RpcMethods);
        Assert.Empty(visual.BrowserAccess.Settings);
        Assert.Null(visual.BrowserAccess.StackProviders);
        Assert.Throws<InvalidDataException>(() => AggregateSunderPackageTask.BrowserManifest("example.ui", app, [home],
            stackProviders: "example.profiles;example.profiles"));
        Assert.Throws<InvalidDataException>(() => AggregateSunderPackageTask.BrowserManifest("example.ui", app, [home],
            "example.directory:users:*"));
        Assert.Throws<InvalidDataException>(() => AggregateSunderPackageTask.BrowserManifest("example.ui", app, [settings],
            settings: "theme;theme"));
        Assert.Equal(("app", "browser", "browser-wasm", "index.html", app.SdkVersion),
            (target.Role, target.Kind, target.Rid, target.EntryPoint, target.SdkVersion));
        Assert.Null(target.AvaloniaVersion);
        Assert.Null(target.TargetFramework);
        Assert.Null(target.ExecutionRuntime);
        Assert.Equal(["browser-bridge.v1", "core.v1", "rpc.call-ownership.v1", "rpc.v1", "settings.v1", "views.v1"],
            target.RequiredHostCapabilities!);
        Assert.DoesNotContain("settings.v1", AggregateSunderPackageTask.BrowserManifest("example.ui", app, [home])
            .RequiredHostCapabilities!);
        Assert.Collection(target.Views!,
            view =>
            {
                Assert.Equal(("example.ui.home", "Home", "/example.ui.home", "assets/home.svg", "rightBottom"),
                    (view!.ViewId, view.DisplayName, view.Route, view.Icon, view.DefaultPlacement));
                Assert.True(view.ShowInHotbar);
            },
            view =>
            {
                Assert.Equal("example.ui.settings", view!.ViewId);
                Assert.False(view.ShowInHotbar);
            });
        Assert.Throws<InvalidDataException>(() => AggregateSunderPackageTask.BrowserManifest("example.ui", app, []));
        Assert.Throws<InvalidDataException>(() => AggregateSunderPackageTask.BrowserManifest("example.ui", app,
            [settings, home with { ViewId = "example.ui.settings" }]));
        Assert.Throws<InvalidDataException>(() => AggregateSunderPackageTask.BrowserManifest("other.ui", app, [home]));
    }

    [Fact]
    public void RejectsNativeImportsAndArchitectureSpecificAssembliesEvenWhenTheyContainManagedMetadata()
    {
        using var portable = Compile("public class Portable {}", Platform.AnyCpu);
        AggregateSunderPackageTask.RequireBrowserAssembly(portable, "Example.App", entryPoint: true);
        using var native = Compile("""
            public class Native {
                [System.Runtime.InteropServices.DllImport("library")] public static extern int GetValue();
            }
            """, Platform.AnyCpu);
        using var arm = Compile("public class Portable {}", Platform.Arm64);
        Assert.Throws<InvalidDataException>(() => AggregateSunderPackageTask.RequireBrowserAssembly(native, "Example.App", true));
        Assert.Throws<InvalidDataException>(() => AggregateSunderPackageTask.RequireBrowserAssembly(arm, "Example.App", true));
    }

    [Fact]
    public void SatelliteMustBelongToTheExactSelectedAppDependency()
    {
        var parent = Path.GetFullPath("lib/Editor.dll");
        var selected = Path.GetFullPath("lib/zh-Hans/Editor.resources.dll");
        var other = Path.GetFullPath("other/zh-Hans/Editor.resources.dll");
        var plan = JsonSerializer.SerializeToElement(new
        {
            appDependencies = new
            {
                runtimePaths = new[] { parent, selected },
                inputs = new[]
                {
                    new { path = parent, sha256 = "parent" },
                    new { path = selected, sha256 = "selected" },
                    new { path = other, sha256 = "other" },
                },
            },
        });
        var inputs = AggregateSunderPackageTask.BrowserRuntimeInputs(plan);
        Assert.DoesNotContain(other, inputs.Keys);
        Dictionary<string, JsonElement> references = new()
        {
            ["Editor"] = JsonSerializer.SerializeToElement(new { path = parent, sha256 = "parent" }),
        };
        const string resource = "zh-Hans/Editor.resources.dll";
        (string, string) Verify(string path, string hash = "selected")
            => AggregateSunderPackageTask.RequireSatelliteInput(path, hash, references, inputs);
        Assert.Equal(("Editor", "zh-Hans"), Verify(resource));
        Assert.Throws<InvalidDataException>(() => Verify(resource, "other"));
        Assert.Throws<InvalidDataException>(() => Verify("zh-Hans/Editor.dll"));
        Assert.Throws<InvalidDataException>(() => Verify("../Editor.resources.dll"));
        Assert.Throws<InvalidDataException>(() => Verify("zh-Hans/extra/Editor.resources.dll"));
        Assert.Throws<InvalidDataException>(() => Verify("fr/Editor.resources.dll"));
        Assert.Throws<InvalidDataException>(() => Verify("zh-Hans/Unrelated.resources.dll"));
        inputs.Add(Path.GetFullPath("lib/zh-hans/Editor.resources.dll"), "selected");
        Assert.Throws<InvalidDataException>(() => Verify("zh-hans/Editor.resources.dll"));
        inputs.Remove(selected);
        Assert.Throws<InvalidDataException>(() => Verify(resource));
        inputs.Add(selected, "selected");
        inputs[parent] = "replaced";
        Assert.Throws<InvalidDataException>(() => Verify(resource));
    }

    [Fact]
    public void SatelliteMustEmbedResourcesForItsDeclaredCultureWithoutExecutableCode()
    {
        const string name = "Editor.resources";
        const string source = """[assembly: System.Reflection.AssemblyCulture("zh-Hans")]""";
        static void Verify(string text, string culture, bool embed = true)
        {
            using var stream = Compile(text, Platform.AnyCpu, name, embed);
            AggregateSunderPackageTask.RequireBrowserAssembly(stream, name, false, culture);
        }
        Verify(source, "zh-Hans");
        Assert.Throws<InvalidDataException>(() => Verify(source, "fr"));
        Assert.Throws<InvalidDataException>(() => Verify(source, "zh-Hans", embed: false));
        Assert.Throws<InvalidDataException>(() => Verify(source + " public class Code { }", "zh-Hans"));
    }

    [Fact]
    public void PublishedSatellitesMustCoverEveryCultureWithoutAmbiguousMatches()
    {
        const string zh = "_framework/zh-Hans/Editor.resources.123xyz.wasm";
        const string fr = "_framework/fr/Editor.resources.wasm";
        static void Verify(params string[] assets) => AggregateSunderPackageTask.RequirePublishedSatellites(
            ["zh-Hans/Editor.resources.dll", "fr/Editor.resources.dll"], assets);
        Verify(zh, fr);
        Assert.Throws<InvalidDataException>(() => Verify(zh));
        Assert.Throws<InvalidDataException>(() => Verify(zh, "_framework/Editor.resources.wasm"));
        Assert.Throws<InvalidDataException>(() => Verify(zh, "_framework/fr/Editor.resources.More.resources.x.wasm"));
        Assert.Throws<InvalidDataException>(() => Verify(zh, fr, "_framework/fr/Editor.resources.abcdef.wasm"));
    }

    private static MemoryStream Compile(string source, Platform platform, string name = "Example.App", bool embed = false)
    {
        var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, platform: platform));
        var output = new MemoryStream();
        var result = compilation.Emit(output, manifestResources: embed
            ? [new ResourceDescription("Text.zh-Hans.resources", () => new MemoryStream([1, 2, 3]), true)] : []);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        output.Position = 0;
        return output;
    }
}
