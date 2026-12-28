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
        var target = AggregateSunderPackageTask.BrowserManifest("example.ui", app, [settings, home]);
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

        static MemoryStream Compile(string source, Platform platform)
        {
            var compilation = CSharpCompilation.Create("Example.App", [CSharpSyntaxTree.ParseText(source)],
                [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, platform: platform));
            var output = new MemoryStream();
            var result = compilation.Emit(output);
            Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
            output.Position = 0;
            return output;
        }
    }
}
