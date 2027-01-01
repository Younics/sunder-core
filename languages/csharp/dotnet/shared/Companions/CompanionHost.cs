using System.Net;

namespace Sunder.Companions;

internal sealed record CompanionHost(Guid Id, string Fingerprint, string Route)
{
    internal static string Origin => CompanionOrigin.Current + "/";
    private const string Marker = "#pair-v1.";
    internal string Address => Origin + Route;
    internal string InvitationPrefix => $"{Address}{Marker}{Id:N}.{Fingerprint}.";
    internal static string WorkspacePrefix => Origin + "#local-v1.";
    internal const string DesktopMarker = "/#desktop-v1.";

    // The desktop listener has its own ephemeral origin. Only the authenticated
    // owner reply can select it. Never take a port from a profile or invitation.
    internal static string DesktopOrigin(int port) => port is >= 1024 and <= 65535
        ? $"http://127.0.0.1:{port}" : throw new InvalidDataException("Invalid Desktop port.");

    internal static CompanionHost ParseDesktop(string link, out int port, out string ticket)
    {
        if (link is not { Length: < 320 } || !Uri.TryCreate(link, UriKind.Absolute, out var address)
            || address.Scheme != "http") throw new InvalidDataException("Invalid Desktop launch.");
        port = address.Port;
        return ParseWorkspace(link, DesktopOrigin(port) + DesktopMarker, out ticket);
    }

    internal static CompanionHost ParseWorkspace(string link, out string ticket)
        => ParseWorkspace(link, WorkspacePrefix, out ticket);

    private static CompanionHost ParseWorkspace(string link, string prefix, out string ticket)
    {
        if (link is not { Length: < 512 } || !link.StartsWith(prefix, StringComparison.Ordinal)
            || link[prefix.Length..].Split('.') is not [var id, var instance, var pin, var value]
            || !IsHex(id, 32) || !IsHex(value, 64)) throw new InvalidDataException("Invalid Browser launch.");
        var host = new CompanionHost(Guid.ParseExact(id, "N"), pin, instance);
        host.Validate();
        ticket = value;
        return host;
    }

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
        => ParseLink(link, out secret, out _);

    internal static CompanionHost ParseLink(string link, out string secret, out string? direct)
    {
        direct = null;
        var prefix = Origin + "#pair-v2.";
        if (link is { Length: < 512 } && link.StartsWith(prefix, StringComparison.Ordinal))
        {
            // Keep the entire private address list and Host identity in the
            // fragment. No lookup of a public route is needed to pair.
            if (link[prefix.Length..].Split('.', 5) is not [var hostId, var key, var path, var code, var addresses]
                || !IsHex(hostId, 32) || !IsHex(code, 64) || !CompanionDirect.Valid(addresses))
                throw new InvalidDataException("Invalid direct invitation.");
            var target = new CompanionHost(Guid.ParseExact(hostId, "N"), key, path);
            target.Validate();
            secret = code;
            direct = addresses;
            return target;
        }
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

// Invitations can select only a short list of canonical private IP literals.
// No DNS, redirects, public destinations, zone IDs or caller-selected ports.
internal static class CompanionDirect
{
    internal const int Port = 5276;
    internal const string Path = "/companion/v1/direct";
    internal const string Protocol = "sunder-companion-direct-v1";

    internal static bool Private(IPAddress? address) => address is not null &&
        (address.GetAddressBytes() is [10, _, _, _] or [172, >= 16 and <= 31, _, _]
            or [192, 168, _, _] or [100, >= 64 and <= 127, _, _] || address.IsIPv6UniqueLocal);

    internal static bool Valid(string? addresses)
    {
        if (addresses is not { Length: > 0 and <= 159 }) return false;
        var parts = addresses.Split(',');
        return parts.Length <= 4 && parts.Distinct(StringComparer.Ordinal).Count() == parts.Length
            && parts.All(s => !s.Contains('%') && IPAddress.TryParse(s, out var address)
                && Private(address) && s == address.ToString());
    }

    internal static IPAddress[] Parse(string? addresses)
        => Valid(addresses) ? addresses!.Split(',').Select(IPAddress.Parse).ToArray()
            : throw new InvalidDataException("A private LAN or VPN address is required.");
}
