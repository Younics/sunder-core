using System.Text;

namespace Sunder.Package.Build.Rpc.Authoring.CSharp;

// The stable reader admits raw bytes. Semantic accounting never rewrites the
// source: the compiler, fingerprints and role snapshots keep the original input.
internal static class SunderCSharpSourceBudget
{
    internal const int MaximumFiles = 4096;
    internal const int MaximumFileBytes = 4 * 1024 * 1024;
    internal const int MaximumRawBytes = 16 * 1024 * 1024;
    internal const int MaximumNormalizedBytes = 6 * 1024 * 1024;

    internal static string? Check(IEnumerable<SunderRpcCSharpSourceFile> files, string phase)
    {
        var sizes = new List<(string Path, int Bytes)>();
        long normalized = 0, raw = 0, generated = 0;
        foreach (var (path, text) in files)
        {
            if (sizes.Count == MaximumFiles)
                return $"{phase}: more than {MaximumFiles} C# source files, including generated imports.";
            var bytes = Encoding.UTF8.GetByteCount(text);
            raw += bytes;
            if (bytes > MaximumFileBytes || raw > MaximumRawBytes)
                return $"{phase}: '{Path.GetFileName(path)}' is {bytes} raw bytes (limit {MaximumFileBytes}); project total {raw} (limit {MaximumRawBytes}).";

            // Fold CRLF and lone CR to LF, with exactly one final LF per file.
            var body = text.AsSpan().TrimEnd("\r\n");
            var size = Encoding.UTF8.GetByteCount(body) - body.Count("\r\n") + 1;
            normalized += size;
            sizes.Add((path, size));
            if (path.EndsWith(".GlobalUsings.g.cs", StringComparison.OrdinalIgnoreCase)) generated += size;
        }
        if (normalized <= MaximumNormalizedBytes) return null;
        var largest = sizes.OrderByDescending(item => item.Bytes).ThenBy(item => item.Path, StringComparer.Ordinal)
            .Take(3).Select(item => $"{Path.GetFileName(item.Path)} ({item.Bytes})");
        return $"{phase}: {normalized} normalized UTF-8 bytes across {sizes.Count} C# files, including {generated} bytes of generated global imports "
            + $"(limit {MaximumNormalizedBytes}; {raw} raw bytes). Largest inputs: {string.Join(", ", largest)}.";
    }
}
