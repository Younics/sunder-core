using System.Linq;

namespace Sunder.Sdk.Packaging;

// The portable compiler also needs the grammar before the SDK is available.
internal static class PackageIdSyntax
{
    internal const int MaximumLength = 128;

    internal static bool IsCanonical(string? value)
        => !string.IsNullOrEmpty(value) && value!.Length <= MaximumLength
            && value.Split('.').All(segment => segment.Length != 0
                && segment.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9'));
}
