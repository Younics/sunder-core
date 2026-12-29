using System.Collections.Immutable;
using Avalonia.Controls;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sunder.Package.Build.Authoring;
using Sunder.Package.Build.Rpc.Authoring.CSharp;
using Sunder.Sdk.Packaging;
using Xunit;

namespace Sunder.Package.Build.Tests;

public sealed class SunderPackageRolePlannerTests
{
    [Fact]
    public void Plan_ReportsAppOnlySdkCallsAtTheirWorkerUseSite()
    {
        const string source = """
            using Sunder.Sdk.Packaging;
            using Sunder.Sdk.Rpc;
            public sealed class Evidence
            {
                public bool Check(System.Exception error) => SunderRpcException.HasTrustedNoDispatchEvidence(error);
            }
            """;
        var compilation = Compile(("Evidence.cs", source));
        var error = Assert.Single(SunderPackageRolePlanner.Plan(compilation, compilation.SyntaxTrees.ToArray()).Diagnostics);
        Assert.Equal("package-authoring.unsupported-capability", error.Id);
        Assert.Equal("Evidence.cs", error.Path);
        Assert.Equal(5, error.Line);
        Assert.Contains("Worker", error.Message);
        Assert.Contains("worker-execution-observations.v1", error.Message);
        Assert.Contains("HasTrustedNoDispatchEvidence", error.Message);
        compilation = Compile(("Evidence.cs", source.Replace("public sealed class",
            "[SunderPackageCodeRole(SunderPackageCodeRole.App)] public sealed class", StringComparison.Ordinal)));
        Assert.True(SunderPackageRolePlanner.Plan(compilation, compilation.SyntaxTrees.ToArray()).Success);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void Plan_ChargesTheSameNormalizedBytesAsCompilationIncludingGeneratedImports(string end)
    {
        const int limit = SunderCSharpSourceBudget.MaximumNormalizedBytes;
        var imports = "// π" + end + "// a" + end + end;
        var text = "//" + new string('x', limit / 2 - 3);
        var inputs = new SunderRpcCSharpSourceFile[]
        {
            new("A.cs", text + end), new("B.cs", text[..^11] + end), new("Example.GlobalUsings.g.cs", imports),
        };
        Assert.Null(SunderCSharpSourceBudget.Check(inputs, "RPC compilation"));
        var compilation = Compile(inputs.Select(file => (file.Path, file.Text)).ToArray());
        var plan = SunderPackageRolePlanner.Plan(compilation, compilation.SyntaxTrees.ToArray());
        Assert.True(plan.Success, Errors(plan));
        inputs[1] = inputs[1] with { Text = text[..^10] };
        compilation = Compile(inputs.Select(file => (file.Path, file.Text)).ToArray());
        var error = Assert.Single(SunderPackageRolePlanner.Plan(compilation, compilation.SyntaxTrees.ToArray()).Diagnostics);
        Assert.Contains($"{limit + 1} normalized", error.Message);
        Assert.Contains("11 bytes of generated global imports", error.Message);
        Assert.Contains("A.cs", error.Message);
        var result = new SunderRpcCSharpSourceCompiler().Compile(new("example.package", "1.0.0", inputs, []));
        Assert.Equal(error.Message.Replace("Role analysis", "RPC compilation", StringComparison.Ordinal), Assert.Single(result.Diagnostics).Message);
    }

    [Fact]
    public void Plan_UsesSemanticRootsAndBodiesInsteadOfFoldersOrFileBoundaries()
    {
        var compilation = Compile(("mixed.cs", """
            using Sunder.Sdk.Packaging;
            using Sunder.Sdk.Services;
            using System.Threading.Tasks;
            namespace Example;
            [SunderService]
            public sealed partial class NotesService
            {
                public Task<Note> GetAsync() => Task.FromResult(new Note { Text = Store.Read() });
            }
            public static class Store { public static string Read() => "worker"; }
            public sealed record Note { public required string Text { get; init; } }
            [SunderPackageView("example.notes", "Notes", ViewModel = typeof(NotesViewModel), IconPath = "icons/notes.png")]
            public sealed class NotesView : Avalonia.Controls.UserControl;
            public sealed class NotesViewModel { public string Label => UiHelper.Read(); public Note? Selection { get; set; } }
            public static class UiHelper { public static string Read() => "ui"; }
            public sealed class UnusedSource;
            """));
        var plan = SunderPackageRolePlanner.Plan(compilation, compilation.SyntaxTrees.ToArray(), [compilation.GetTypeByMetadataName("Example.Note")!]);
        Assert.True(plan.Success, Errors(plan));
        Assert.Equal(SunderPackageRoleMembership.Worker, Type(plan, "NotesService").Roles);
        Assert.Equal(SunderPackageRoleMembership.Worker, Type(plan, "Store").Roles);
        Assert.Equal(SunderPackageRoleMembership.Worker, Type(plan, "UnusedSource").Roles);
        Assert.Equal(SunderPackageRoleMembership.App, Type(plan, "NotesView").Roles);
        Assert.Equal(SunderPackageRoleMembership.App, Type(plan, "NotesViewModel").Roles);
        Assert.Equal(SunderPackageRoleMembership.App, Type(plan, "UiHelper").Roles);
        Assert.Equal(SunderPackageRoleMembership.Shared, Type(plan, "Note").Roles);
        Assert.True(Type(plan, "Note").IsPortableValue);
        Assert.Equal("global::Example.NotesViewModel", Assert.Single(plan.Views).ViewModelMetadataName);
        Assert.All(plan.Types, type => Assert.Equal(["mixed.cs"], type.SourcePaths));
    }

    [Theory]
    [InlineData("public sealed class Ui { private Backend? Value; }")]
    [InlineData("public sealed class Ui { public object Value() => new Backend(); }")]
    [InlineData("public sealed class Ui { public string Value() => Backend.Read(); }")]
    [InlineData("public sealed class Ui { public System.Collections.Generic.List<Backend> Value = []; }")]
    public void Plan_RejectsCrossRoleReferencesInSignaturesBodiesAndGenericArguments(string consumer)
    {
        var compilation = Compile(("boundary.cs", $$"""
            using Sunder.Sdk.Packaging;
            namespace Example;
            [SunderPackageCodeRole(SunderPackageCodeRole.Worker)]
            public sealed class Backend { public static string Read() => "backend"; }
            [SunderPackageCodeRole(SunderPackageCodeRole.App)]
            {{consumer}}
            """));
        var plan = SunderPackageRolePlanner.Plan(compilation, compilation.SyntaxTrees.ToArray());
        Assert.False(plan.Success);
        var error = Assert.Single(plan.Diagnostics, error => error.Id == "package-authoring.role-conflict");
        Assert.Equal("boundary.cs", error.Path); Assert.NotNull(error.Line); Assert.NotNull(error.Column);
        Assert.Contains("Example.Ui", error.Message); Assert.Contains("Example.Backend", error.Message);
    }

    [Fact]
    public void Plan_DoesNotSilentlyDuplicateHelperStateAcrossProcesses()
    {
        const string source = """
            using Sunder.Sdk.Packaging;
            namespace Example;
            [SunderPackageCodeRole(SunderPackageCodeRole.App)] public sealed class Ui { public int Read() => Counter.Value; }
            [SunderPackageCodeRole(SunderPackageCodeRole.Worker)] public sealed class Worker { public int Read() => Counter.Value; }
            public static class Counter { public static int Value; }
            """;
        var compilation = Compile(("state.cs", source));
        var plan = SunderPackageRolePlanner.Plan(compilation, compilation.SyntaxTrees.ToArray());
        Assert.Equal("package-authoring.role-ambiguous", Assert.Single(plan.Diagnostics).Id);
        var explicitCompilation = Compile(("state.cs", source.Replace("public static class Counter", "[SunderPackageCodeRole(SunderPackageCodeRole.Shared)] public static class Counter", StringComparison.Ordinal)));
        var explicitPlan = SunderPackageRolePlanner.Plan(explicitCompilation, explicitCompilation.SyntaxTrees.ToArray());
        Assert.True(explicitPlan.Success, Errors(explicitPlan)); Assert.True(Type(explicitPlan, "Counter").HasExplicitRole);
        Assert.Equal(SunderPackageRoleMembership.Shared, Type(explicitPlan, "Counter").Roles);
    }

    [Fact]
    public void Plan_RejectsSharedClosureThatReachesAWorkerImplementation()
    {
        var compilation = Compile(("shared.cs", """
            using Sunder.Sdk.Packaging;
            namespace Example;
            [SunderPackageCodeRole(SunderPackageCodeRole.Shared)] public static class Helper { public static int Read() => Backend.Read(); }
            [SunderPackageCodeRole(SunderPackageCodeRole.Worker)] public static class Backend { public static int Read() => 1; }
            """));
        var plan = SunderPackageRolePlanner.Plan(compilation, compilation.SyntaxTrees.ToArray());
        Assert.Equal("package-authoring.role-conflict", Assert.Single(plan.Diagnostics).Id);
    }

    [Fact]
    public void Plan_PartialTypesAndNestedDeclarationsStayTogetherAndOrderIsDeterministic()
    {
        var compilation = Compile(("z.cs", """
            using Sunder.Sdk.Packaging;
            namespace Example;
            [SunderPackageCodeRole(SunderPackageCodeRole.App)] public partial class Ui { public sealed class Nested { public string Read() => Helper.Value; } }
            public static class Helper { public static string Value => "app"; }
            """), ("a.cs", "namespace Example; public partial class Ui { public string Read() => Helper.Value; }"));
        var first = SunderPackageRolePlanner.Plan(compilation, compilation.SyntaxTrees.ToArray());
        var second = SunderPackageRolePlanner.Plan(compilation, compilation.SyntaxTrees.Reverse().ToArray());
        Assert.True(first.Success, Errors(first));
        Assert.Equal(["a.cs", "z.cs"], Type(first, "Ui").SourcePaths);
        Assert.Equal(first.Types.Select(type => (type.MetadataName, type.Roles)), second.Types.Select(type => (type.MetadataName, type.Roles)));
        Assert.DoesNotContain(first.Types, type => type.MetadataName.Contains("Nested", StringComparison.Ordinal));
        Assert.Equal(SunderPackageRoleMembership.App, Type(first, "Helper").Roles);
    }

    [Fact]
    public void Plan_ChargesDistinctConstructedDependenciesInTypeOrder()
    {
        // Each source depends on Bag and all 255 of its arguments. Repeating
        // the alias must not consume a second edge for any of those types.
        var targets = Enumerable.Range(0, 255).Select(i => $"Target{i}").ToArray();
        var inputs = new List<(string Path, string Source)>
        {
            ("Targets.cs", $$"""
                global using Bundle = Bag<{{string.Join(",", targets)}}>;
                public class Bag<{{string.Join(",", targets.Select(name => "T" + name))}}>;
                {{string.Join("\n", targets.Select(name => $"public class {name};"))}}
                """),
        };
        for (var i = 257; i >= 0; i--)
            inputs.Add(($"Source{i:D3}.cs", $"public class Source{i:D3} {{ public Bundle? A; public Bundle? B; }}"));
        var compilation = Compile(inputs.ToArray());
        var plan = SunderPackageRolePlanner.Plan(compilation, compilation.SyntaxTrees.ToArray());
        var error = Assert.Single(plan.Diagnostics);
        Assert.Equal("package-authoring.source-limit-exceeded", error.Id);
        Assert.Equal("Source256.cs", error.Path);
        Assert.Empty(plan.Types);
    }

    [Fact]
    public void Plan_ReportsTheFirstUseAcrossPartialDeclarationsRegardlessOfWorkOrder()
    {
        var compilation = Compile(("z.cs", """
            using Sunder.Sdk.Packaging;
            [SunderPackageCodeRole(SunderPackageCodeRole.App)]
            public partial class Ui { public Backend Last() => new Backend(); }
            [SunderPackageCodeRole(SunderPackageCodeRole.Worker)]
            public sealed class Backend;
            """), ("a.cs", """
            public partial class Ui
            {
                public Backend First() => new();
                public Backend Again() => new();
            }
            """));
        var plan = SunderPackageRolePlanner.Plan(compilation, compilation.SyntaxTrees.ToArray());
        var error = Assert.Single(plan.Diagnostics);
        Assert.Equal("package-authoring.role-conflict", error.Id);
        Assert.Equal("a.cs", error.Path);
        Assert.Equal(3, error.Line);
        Assert.Equal(12, error.Column);
    }

    [Fact]
    public void Plan_ViewModelRoleConflictDoesNotDependOnTypeSortOrder()
    {
        foreach (var name in new[] { "AView", "ZView" })
        {
            var compilation = Compile(("views.cs", $$"""
                using Sunder.Sdk.Packaging;
                namespace Example;
                [SunderPackageView("example.view", "View", ViewModel = typeof(Model))] public sealed class {{name}} : Avalonia.Controls.UserControl;
                [SunderPackageCodeRole(SunderPackageCodeRole.Worker)] public sealed class Model;
                """));
            var plan = SunderPackageRolePlanner.Plan(compilation, compilation.SyntaxTrees.ToArray());
            Assert.False(plan.Success); Assert.Contains(plan.Diagnostics, error => error.Id == "package-authoring.role-conflict");
        }
    }

    [Theory]
    [InlineData("[SunderPackageView(\"\", \"View\")] public sealed class View : Avalonia.Controls.UserControl;", "view-invalid")]
    [InlineData("[SunderPackageView(\"example.view\", \"View\")] public sealed class View;", "view-invalid")]
    [InlineData("[SunderPackageView(\"example.view\", \"View\")] public abstract class View : Avalonia.Controls.UserControl;", "view-invalid")]
    [InlineData("[SunderPackageView(\"example.view\", \"View\", IconPath = \"../escape.png\")] public sealed class View : Avalonia.Controls.UserControl;", "view-invalid")]
    [InlineData("[SunderPackageCodeRole((SunderPackageCodeRole)42)] public sealed class Value;", "role-invalid")]
    [InlineData("public class Outer { [SunderPackageCodeRole(SunderPackageCodeRole.App)] public class Inner; }", "role-invalid")]
    [InlineData("[SunderPackageSettingsView] public class First : Avalonia.Controls.UserControl; [SunderPackageSettingsView] public class Second : Avalonia.Controls.UserControl;", "settings-view-duplicate")]
    [InlineData("[SunderPackageView(\"same\", \"First\")] public class First : Avalonia.Controls.UserControl; [SunderPackageView(\"same\", \"Second\")] public class Second : Avalonia.Controls.UserControl;", "view-id-duplicate")]
    public void Plan_RejectsInvalidIntentWithStableDiagnostics(string source, string code)
    {
        var compilation = Compile(("invalid.cs", "using Sunder.Sdk.Packaging; namespace Example; " + source));
        var plan = SunderPackageRolePlanner.Plan(compilation, compilation.SyntaxTrees.ToArray());
        Assert.False(plan.Success); Assert.Contains(plan.Diagnostics, error => error.Id == "package-authoring." + code);
    }

    [Fact]
    public void Plan_DoesNotExecuteStaticInitializersAndIgnoresLookalikeAttributes()
    {
        var compilation = Compile(("source.cs", """
            namespace Example;
            [System.AttributeUsage(System.AttributeTargets.Class)] public sealed class SunderPackageViewAttribute : System.Attribute;
            [SunderPackageView] public sealed class Lookalike { static Lookalike() => throw new System.Exception("must not run"); }
            """));
        var plan = SunderPackageRolePlanner.Plan(compilation, compilation.SyntaxTrees.ToArray());
        Assert.True(plan.Success, Errors(plan)); Assert.Empty(plan.Views);
        Assert.Equal(SunderPackageRoleMembership.Worker, Type(plan, "Lookalike").Roles);
    }

    [Fact]
    public void Plan_RejectsInvalidCompilationAndForeignTrees()
    {
        var invalid = Compile(("invalid.cs", "public sealed class Invalid { public int Value => \"text\"; }"));
        var failed = SunderPackageRolePlanner.Plan(invalid, invalid.SyntaxTrees.ToArray());
        Assert.False(failed.Success); Assert.Empty(failed.Types); Assert.Contains(failed.Diagnostics, error => error.Id == "package-authoring.source-invalid");
        var valid = Compile(("valid.cs", "public sealed class Valid;"));
        Assert.False(SunderPackageRolePlanner.Plan(valid, invalid.SyntaxTrees.ToArray()).Success);
    }

    private static readonly ImmutableArray<MetadataReference> References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(SunderPackageCodeRoleAttribute).Assembly.Location)
        .Append(typeof(Control).Assembly.Location).Append(typeof(Avalonia.AvaloniaObject).Assembly.Location)
        .Distinct(StringComparer.OrdinalIgnoreCase).Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToImmutableArray();
    private static CSharpCompilation Compile(params (string Path, string Source)[] source)
        => CSharpCompilation.Create("PackageRoleFixture", source.Select(value => CSharpSyntaxTree.ParseText(value.Source,
                new CSharpParseOptions(LanguageVersion.CSharp15), value.Path)), References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    private static SunderPackageRoleType Type(SunderPackageRolePlan plan, string name) => Assert.Single(plan.Types, value => value.MetadataName == "global::Example." + name);
    private static string Errors(SunderPackageRolePlan plan) => string.Join(Environment.NewLine, plan.Diagnostics.Select(value => value.Message));
}
