namespace Sunder.Companions;

// The operator selects one HTTPS origin before startup. An invitation, saved
// profile, request header or reconnect can never select a different destination.
internal static class CompanionOrigin
{
    internal const string Variable = "SUNDER_COMPANION_ORIGIN";
    internal const string Reserved = "https://companion.invalid";
    private static readonly Lazy<string> Configured = new(() =>
        Require(Environment.GetEnvironmentVariable(Variable) ?? Reserved));

    internal static string Current => Configured.Value;

    // Local Desktop remains available if remote access was misconfigured.
    // Never substitute a different origin for remote traffic or saved keys.
    internal static string? ForStatus
    {
        get
        {
            try { return Current; }
            catch (InvalidDataException) { return null; }
        }
    }

    internal static string Require(string value)
    {
        // The canonical invitation adds 204 characters and must fit in 319.
        // Require the same spelling in a browser Origin header and a native URI.
        if (value is not { Length: > 8 and <= 115 }
            || !value.StartsWith("https://", StringComparison.Ordinal)
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.HostNameType != UriHostNameType.Dns || uri.Port == 0
            || value != "https://" + uri.Authority || uri.UserInfo.Length != 0
            || !char.IsAsciiLetter(uri.Host[(uri.Host.LastIndexOf('.') + 1)..].FirstOrDefault())
            || uri.Host.Split('.').Any(label => label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-'
                || label.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-')))
            throw new InvalidDataException("Expected a canonical HTTPS companion origin.");
        return value;
    }
}
