namespace Sunder.Companions;

// A device stores only the sorted SHA-256 identities reviewed on the local
// Desktop. One space between entries; no package prefixes or wildcard grants.
internal static class CompanionFieldGrants
{
    internal const int Limit = 32;

    internal static bool Valid(string? value)
    {
        if (value is not { Length: > 0 and <= Limit * 65 - 1 }) return false;
        string? previous = null;
        foreach (var id in value.Split(' '))
        {
            if (id.Length != 64 || id.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                || string.CompareOrdinal(previous, id) >= 0) return false;
            previous = id;
        }
        return true;
    }
}
