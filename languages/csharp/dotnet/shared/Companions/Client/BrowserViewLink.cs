using System.Text;
using Sunder.Sdk.Packaging;

namespace Sunder.Companions;

// Shared by the build task and the two companion shells. Bind both ends of
// a link by package AND view: a view ID is not proof of its owner's identity.
internal sealed record BrowserViewLink(string FromPackage, string FromView, string ToPackage, string ToView, string Keys)
{
    internal const string FileName = "sunder-view-links.v1.txt";
    private const int MaxBytes = 16 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static byte[] Encode(string package, IEnumerable<string> views, string declarations)
    {
        if (declarations.Length == 0) return [];
        if (declarations.Length > MaxBytes || declarations.Contains('\n')) throw Invalid();
        var entries = declarations.Split(';').Order(StringComparer.Ordinal);
        var bytes = Utf8.GetBytes(string.Join('\n', entries));
        _ = Read(package, views, bytes);
        return bytes;
    }

    internal static BrowserViewLink[] Read(string package, IEnumerable<string> views, byte[] bytes, bool portable = false)
    {
        if (bytes.Length == 0 || bytes.Length > (portable ? 144 * 1024 : MaxBytes)) throw Invalid();
        var entries = Utf8.GetString(bytes).Split('\n');
        if (entries.Length > 64) throw Invalid();
        var local = views.ToHashSet(StringComparer.Ordinal);
        var links = new List<BrowserViewLink>(entries.Length);
        var targets = new HashSet<(string, string, string)>();
        string? previous = null;
        foreach (var entry in entries)
        {
            if (string.CompareOrdinal(previous, entry) >= 0
                || entry.Split(':') is not [var from, var source, var to, var target, var keys]
                || !Endpoint(from, source) || !Endpoint(to, target) || source == target
                || from != package && to != package
                || from == package && !local.Contains(source) || to == package && !local.Contains(target)
                || !targets.Add((from, source, target))) throw Invalid();
            var names = portable && keys.Length == 0 ? [] : keys.Split(',');
            if (names.Length > 16 || names.Any(k => !Key(k))
                || names.Distinct(portable ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).Count() != names.Length
                || portable && !names.SequenceEqual(names.Order(StringComparer.Ordinal))) throw Invalid();
            links.Add(new(from, source, to, target, keys));
            previous = entry;
        }
        return links.ToArray();
    }

    internal bool Allows(IEnumerable<string> parameters)
    {
        var keys = Keys.Split(',', StringSplitOptions.RemoveEmptyEntries);
        return parameters.All(key => keys.Contains(key, StringComparer.Ordinal));
    }

    private static bool Endpoint(string package, string view)
        => PackageId.TryParse(package, out _) && view.Length <= 256 && view.Length > package.Length + 1
           && view.StartsWith(package + ".", StringComparison.Ordinal) && view != package + ".settings"
           && view.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    private static bool Key(string key) => key.Length is > 0 and <= 64 && char.IsAsciiLetter(key[0])
        && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static InvalidDataException Invalid() => new("Invalid or ambiguous Browser view link.");
}
