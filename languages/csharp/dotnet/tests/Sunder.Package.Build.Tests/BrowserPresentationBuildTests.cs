using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sunder.Package.Build.Authoring;
using Sunder.Package.Build.Tasks;
using Sunder.Package.Format;
using Sunder.Sdk.Abstractions;
using Xunit;

namespace Sunder.Package.Build.Tests;

public sealed class BrowserPresentationBuildTests
{
    [Fact]
    public void PrebuiltPresentationRequiresTheEvaluatedMethodAndSettingSelections()
    {
        var properties = new Dictionary<string, string>
        {
            ["SunderBrowserRpcMethod"] = "example.api:users:watch;example.api:users:list",
            ["SunderBrowserSetting"] = "theme;locale",
        };
        var leaf = new SunderPackageTargetManifest
        {
            BrowserAccess = new(["example.api:users:list", "example.api:users:watch"], ["locale", "theme"]),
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
            "example.directory:users:watch;example.directory:users:list", "theme;locale");
        Assert.Equal(["example.directory:users:list", "example.directory:users:watch"], target.BrowserAccess!.RpcMethods);
        Assert.Equal(["locale", "theme"], target.BrowserAccess.Settings);
        var visual = AggregateSunderPackageTask.BrowserManifest("example.ui", app, [home]);
        Assert.Empty(visual.BrowserAccess!.RpcMethods);
        Assert.Empty(visual.BrowserAccess.Settings);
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
