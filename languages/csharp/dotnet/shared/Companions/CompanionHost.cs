namespace Sunder.Companions;

internal sealed record CompanionHost(Guid Id, string Fingerprint, string Route)
{
    internal static string Origin => CompanionOrigin.Current + "/";
    private const string Marker = "#pair-v1.";
    internal string Address => Origin + Route;
    internal string InvitationPrefix => $"{Address}{Marker}{Id:N}.{Fingerprint}.";

    internal void Validate()
    {
        if (Id == Guid.Empty || !IsHex(Fingerprint, 64) || !IsHex(Route, 32))
            throw new InvalidDataException("Invalid companion Host profile.");
    }

    internal static bool IsHex(string? value, int length)
        => value?.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static bool ValidName(string? value)
        => value is { Length: > 0 and <= 64 } && value == value.Trim()
            && value.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '.' or '_' or '(' or ')' or '\'' or '’');

    // Match the single canonical encoding before showing a QR code or using a
    // link. Keep the invitation secret out of diagnostics and Host profiles.
    internal static CompanionHost ParseLink(string link, out string secret)
    {
        if (link is not { Length: < 320 } || !link.StartsWith(Origin, StringComparison.Ordinal)
            || link[Origin.Length..].Split(Marker, StringSplitOptions.None) is not [var route, var fragment]
            || fragment.Split('.') is not [var id, var pin, var value]
            || !IsHex(id, 32) || !IsHex(value, 64))
            throw new InvalidDataException("Invalid companion invitation.");
        var host = new CompanionHost(Guid.ParseExact(id, "N"), pin, route);
        host.Validate();
        secret = value;
        return host;
    }
}
