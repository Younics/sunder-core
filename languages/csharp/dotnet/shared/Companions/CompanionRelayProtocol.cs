using System.Security.Cryptography;

namespace Sunder.Companions;

// Relay metadata only. A registration credential permits receiving connections
// for its route. It has no role in TLS, enrollment or application authorization.
internal static class CompanionRelayProtocol
{
    internal static string BrowserOrigin => CompanionOrigin.Current;
    internal const string Protocol = "sunder-relay-v1";
    internal const string Listen = "listen";
    internal const string Connect = "connect";
    internal const int CredentialBytes = 32;
    internal const int BlockBytes = 16 * 1024;
    internal const int MaxSessions = 64;
    internal const int MaxAdmissions = 8;
    internal const byte Ready = 1;
    internal const byte Joined = 2;

    internal static bool ValidRoute(string? route)
        => route is { Length: 32 } && route.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static string Route(ReadOnlySpan<byte> credential)
    {
        if (credential.Length != CredentialBytes) throw new InvalidDataException("Invalid registration credential.");
        return Convert.ToHexStringLower(SHA256.HashData(credential).AsSpan(0, 16));
    }

    internal static Uri Endpoint(string route, string role)
    {
        if (!ValidRoute(route) || role is not (Listen or Connect)) throw new InvalidDataException("Invalid relay address.");
        return new Uri($"wss://{BrowserOrigin["https://".Length..]}/{route}/{role}");
    }
}
