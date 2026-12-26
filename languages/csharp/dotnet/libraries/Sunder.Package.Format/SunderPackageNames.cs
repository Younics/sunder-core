using System;
using System.Linq;

namespace Sunder.Package.Format;

// Also compiled into the portable Roslyn generator, which cannot load the
// build tasks or the runtime SDK. Keep this file netstandard2.0-compatible.
public static class SunderPackageNames
{
    public const int MaximumDisplayNameLength = 256;

    internal static bool IsCanonicalId(string? value) => Sunder.Sdk.Packaging.PackageIdSyntax.IsCanonical(value);

    internal static string Stem(string id)
        => string.Join("_", id.Split('.').Select(segment => char.ToUpperInvariant(segment[0]) + segment.Substring(1)));

    public static string GeneratedNamespace(string packageId, string area)
    {
        if (!IsCanonicalId(packageId))
            throw new ArgumentException("Generated package names require a canonical Sunder package ID.", nameof(packageId));
        if (area is not ("Services" or "Models" or "Internal"))
            throw new ArgumentException("Unknown generated package namespace area.", nameof(area));
        var stem = Stem(packageId);
        // Neither the digit escape nor the segment separator can occur in an ID.
        if (stem[0] is >= '0' and <= '9') stem = "_" + stem;
        return "Sunder.Generated.Packages." + stem + "_" + area;
    }

    // Template file and CLR name only. Never use it as package identity.
    public static string ProjectName(string displayName)
    {
        var name = new string(displayName.Where(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9')
            .Take(64).ToArray());
        return name.Length == 0 ? "SunderPackage" : name[0] is >= '0' and <= '9' ? "Package" + name : name;
    }
}
