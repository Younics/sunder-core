using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sunder.Package.Build.Authoring;

// One immutable semantic frame per role. Never rebind the entire compilation for
// each authored file, or replace syntax trees whose imports did not change.
internal static class SunderPackageRoleUsingPruner
{
    internal sealed record Result(CSharpCompilation Compilation, IReadOnlyDictionary<string, string> UpdatedSources,
        IReadOnlySet<string> SemanticAssemblies);

    internal static Result Prune(CSharpCompilation compilation, IReadOnlySet<string> authoredPaths)
    {
        var usage = CollectUsage(compilation);
        var namespaces = usage.Namespaces.Select(ns => ns.ToDisplayString()).ToHashSet(StringComparer.Ordinal);
        var types = usage.Definitions.Select(TypeKey).ToHashSet(StringComparer.Ordinal);

        var changes = new Dictionary<string, string>(StringComparer.Ordinal);
        var replacements = new List<(SyntaxTree Original, SyntaxTree Updated)>();
        foreach (var tree in compilation.SyntaxTrees.Where(tree => authoredPaths.Contains(tree.FilePath)))
        {
            var directives = tree.GetRoot().DescendantNodes().OfType<UsingDirectiveSyntax>().ToArray();
            if (directives.Length == 0) continue;
            var model = compilation.GetSemanticModel(tree);
            char[]? text = null;
            foreach (var directive in directives)
            {
                var symbol = directive.Name is null ? null : model.GetSymbolInfo(directive.Name).Symbol;
                var used = symbol switch
                {
                    INamespaceSymbol ns => NamespaceUsed(ns.ToDisplayString()),
                    INamedTypeSymbol type => types.Contains(TypeKey(type)),
                    _ => true,
                };
                if (used) continue;
                text ??= tree.GetText().ToString().ToCharArray();
                for (var position = directive.SpanStart; position < directive.Span.End; position++)
                    if (text[position] is not ('\r' or '\n')) text[position] = ' ';
            }
            if (text is null) continue;
            var updated = new string(text);
            changes.Add(tree.FilePath, updated);
            replacements.Add((tree, CSharpSyntaxTree.ParseText(updated, (CSharpParseOptions)tree.Options, tree.FilePath)));
        }
        // All lookups above use the original semantic frame. The final role still
        // undergoes full emission/reference-closure validation after these edits.
        foreach (var (original, updated) in replacements) compilation = compilation.ReplaceSyntaxTree(original, updated);
        return new(compilation, changes, usage.Assemblies);

        bool NamespaceUsed(string name) => namespaces.Any(used => used == name || used.StartsWith(name + ".", StringComparison.Ordinal));
    }

    private sealed class Usage
    {
        internal readonly HashSet<INamespaceSymbol> Namespaces = new(ReferenceEqualityComparer.Instance);
        internal readonly HashSet<INamedTypeSymbol> Definitions = new(ReferenceEqualityComparer.Instance);
        internal readonly HashSet<string> Assemblies = new(StringComparer.Ordinal);
    }

    private static Usage CollectUsage(CSharpCompilation compilation)
    {
        var trees = compilation.SyntaxTrees;
        if (trees.Length == 1) return Collect(compilation, trees[0]);

        // Start large generated files early. Each tree owns its semantic model
        // and results. Merge in source order to preserve dependency diagnostics.
        var results = new Usage[trees.Length];
        var order = Enumerable.Range(0, trees.Length).OrderByDescending(index => trees[index].Length);
        Parallel.ForEach(order, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount) },
            index => results[index] = Collect(compilation, trees[index]));

        var combined = new Usage();
        foreach (var result in results)
        {
            combined.Namespaces.UnionWith(result.Namespaces);
            combined.Definitions.UnionWith(result.Definitions);
            combined.Assemblies.UnionWith(result.Assemblies);
        }
        return combined;
    }

    private static Usage Collect(CSharpCompilation compilation, SyntaxTree tree)
    {
        var usage = new Usage();
        var roleAssembly = compilation.Assembly;
        var model = compilation.GetSemanticModel(tree);
        foreach (var node in tree.GetRoot().DescendantNodes(descendIntoChildren: node => node is not UsingDirectiveSyntax))
        {
            if (node is UsingDirectiveSyntax) continue;
            if (node is TypeSyntax or ExpressionSyntax)
            {
                var info = model.GetTypeInfo(node);
                Record(info.Type);
                if (!ReferenceEquals(info.Type, info.ConvertedType)) Record(info.ConvertedType);
            }
            if (node is ExpressionSyntax or AttributeSyntax)
            {
                var symbol = model.GetSymbolInfo(node).Symbol;
                Record(symbol as ITypeSymbol, assemblies: false);
                Record(symbol?.ContainingType);
                if (symbol is IMethodSymbol method)
                    foreach (var argument in method.TypeArguments) Record(argument, imports: false);
                if (symbol?.ContainingNamespace is { IsGlobalNamespace: false } ns) usage.Namespaces.Add(ns);
            }
        }
        return usage;

        // The import key uses the original definition. Each construction still
        // contributes its own arguments, including assembly-only method uses.
        void Record(ITypeSymbol? type, bool imports = true, bool assemblies = true)
        {
            if (type is IArrayTypeSymbol array) { Record(array.ElementType, imports, assemblies); return; }
            if (type is not INamedTypeSymbol named) return;
            if (imports && usage.Definitions.Add(named.OriginalDefinition) && !named.ContainingNamespace.IsGlobalNamespace)
                usage.Namespaces.Add(named.ContainingNamespace);
            if (assemblies && !SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, roleAssembly))
                usage.Assemblies.Add(named.ContainingAssembly.Identity.Name);
            foreach (var argument in named.TypeArguments)
                if (!SymbolEqualityComparer.Default.Equals(argument, type)) Record(argument, imports, assemblies);
        }
    }

    private static string TypeKey(INamedTypeSymbol type)
        => type.ContainingAssembly.Identity + ":" + type.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
}
