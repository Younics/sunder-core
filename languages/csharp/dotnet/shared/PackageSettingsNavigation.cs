using Sunder.Runtime.Contracts;

namespace Sunder.Presentation;

internal static class PackageSettingsNavigation
{
    // Resolve through packages without editors too. Only one unambiguous,
    // visible settings root can own a child. Unknown graphs stay flat.
    internal static IReadOnlyDictionary<string, string> Parents(IEnumerable<string> sectionIds,
        IEnumerable<SessionPackageDescriptor> packages)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var graph = packages.ToDictionary(package => package.PackageId, comparer);
        var sections = sectionIds.ToHashSet(comparer);
        var memo = new Dictionary<string, string?>(comparer);
        var parents = new Dictionary<string, string>(comparer);
        var visiting = new HashSet<string>(comparer);
        foreach (var id in sections)
        {
            if (Root(id) is { Length: > 0 } root && !comparer.Equals(root, id)) parents.Add(id, root);
        }
        return parents;

        // Empty means a resolved branch with no settings. Null means missing,
        // cyclic, too deep or shared across different settings roots.
        string? Root(string id)
        {
            if (memo.TryGetValue(id, out var cached)) return cached;
            if (visiting.Count >= 256 || !visiting.Add(id)) return null;
            string? result = null;
            if (graph.TryGetValue(id, out var package) && package.RequiredPackageIds is { } dependencies)
            {
                result = "";
                foreach (var dependency in dependencies)
                {
                    var root = Root(dependency);
                    if (root == "") continue;
                    if (root is null || result.Length != 0 && !comparer.Equals(result, root))
                    {
                        result = null;
                        break;
                    }
                    result = root;
                }
                if (result == "" && sections.TryGetValue(id, out var section)) result = section;
            }
            visiting.Remove(id);
            return memo[id] = result;
        }
    }

    internal static string ChildTitle(string parent, string title)
    {
        var prefix = parent.Trim();
        if (prefix.Length == 0 || !title.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return title;
        var suffix = title[prefix.Length..].TrimStart();
        if (suffix.Length == 0 || suffix[0] is not ('-' or '–' or '—' or ':')) return title;
        var shortened = suffix[1..].Trim();
        return shortened.Length > 0 ? shortened : title;
    }
}
