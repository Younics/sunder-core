using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace Sunder.Companions;

internal sealed record CompanionHost(Guid Id, string Fingerprint, string Route)
{
    internal const string Origin = "https://companion.invalid/";
    internal string Address => Origin + Route;

    internal void Validate()
    {
        if (Id == Guid.Empty || !IsHex(Fingerprint, 64) || !IsHex(Route, 32))
            throw new InvalidDataException("Invalid companion Host profile.");
    }

    internal static bool IsHex(string? value, int length)
        => value?.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}

// Only the public route is sent to the web origin. UI code must strip the
// fragment before loading other resources. Never log or persist the full link.
internal sealed class CompanionInvitation : IDisposable
{
    private const string Marker = "#pair-v1.";
    private byte[]? _secret;

    internal CompanionInvitation(CompanionHost host, ReadOnlySpan<byte> secret)
    {
        host.Validate();
        if (secret.Length != 32) throw new ArgumentException("Invalid invitation.", nameof(secret));
        Host = host;
        _secret = secret.ToArray();
    }

    internal CompanionHost Host { get; }
    private byte[] Secret => _secret ?? throw new ObjectDisposedException(nameof(CompanionInvitation));
    internal string CreateLink() => $"{Host.Address}{Marker}{Host.Id:N}.{Host.Fingerprint}.{Convert.ToHexStringLower(Secret)}";

    internal static CompanionInvitation ParseLink(string link)
    {
        // Match the single canonical encoding, including the exact origin.
        if (link is not { Length: < 320 } || !link.StartsWith(CompanionHost.Origin, StringComparison.Ordinal)
            || link[CompanionHost.Origin.Length..].Split(Marker, StringSplitOptions.None) is not [var route, var fragment]
            || fragment.Split('.') is not [var id, var pin, var secret]
            || !CompanionHost.IsHex(id, 32) || !CompanionHost.IsHex(secret, 64))
            throw new InvalidDataException("Invalid companion invitation.");
        var bytes = Convert.FromHexString(secret);
        try { return new CompanionInvitation(new CompanionHost(Guid.ParseExact(id, "N"), pin, route), bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal byte[] CreateRequest(string deviceName)
    {
        if (!CompanionPairing.ValidName(deviceName)) throw new ArgumentException("Invalid device name.", nameof(deviceName));
        return [CompanionPairing.Enroll, .. Secret, .. Encoding.UTF8.GetBytes(deviceName)];
    }

    public void Dispose()
    {
        if (_secret is { } secret) CryptographicOperations.ZeroMemory(secret);
        _secret = null;
    }
}

internal sealed record CompanionProfile(CompanionHost Host, Guid DeviceId);

internal static class CompanionPairing
{
    internal const byte Enroll = 1;
    internal const byte Resume = 2;
    internal const int MaxRequestBytes = 33 + 64 * 3;

    internal static bool ValidName(string? value)
        => value is { Length: > 0 and <= 64 } && value == value.Trim()
            && value.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '.' or '_' or '(' or ')' or '\'' or '’');

    // Stage the proposed profile with this key before allowing approval. If the
    // last reply is lost, the caller can reconnect without replaying enrollment.
    // A staged profile is never proof that the owner approved this device.
    internal static Task<(CompanionProfile Profile, CompanionChannel Channel)> PairAsync(
        WebSocket socket, CompanionKey key, CompanionInvitation invitation, string name,
        Func<CompanionProfile, CancellationToken, Task> stage, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(stage);
        return OpenAsync(socket, key, new CompanionProfile(invitation.Host, Guid.Empty),
            invitation.CreateRequest(name), stage, token);
    }

    internal static async Task<CompanionChannel> ReconnectAsync(
        WebSocket socket, CompanionKey key, CompanionProfile profile, CancellationToken token)
    {
        if (profile.DeviceId == Guid.Empty) throw new InvalidDataException("No paired device selected.");
        var result = await OpenAsync(socket, key, profile,
            [Resume, .. profile.DeviceId.ToByteArray(bigEndian: true)], null, token).ConfigureAwait(false);
        return result.Channel;
    }

    private static async Task<(CompanionProfile Profile, CompanionChannel Channel)> OpenAsync(
        WebSocket socket, CompanionKey key, CompanionProfile profile, byte[] request,
        Func<CompanionProfile, CancellationToken, Task>? stage, CancellationToken token)
    {
        CompanionChannel? channel = null;
        try
        {
            profile.Host.Validate();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(stage is null ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(3));
            channel = await CompanionChannel.ConnectAsync(socket, key, profile.Host.Fingerprint, deadline.Token)
                .ConfigureAwait(false);
            await channel.WriteAsync(profile.Host.Id.ToByteArray(bigEndian: true), deadline.Token).ConfigureAwait(false);
            var hostId = await ReadIdAsync(channel, deadline.Token).ConfigureAwait(false);
            if (hostId != profile.Host.Id) throw new InvalidDataException("Unexpected companion Host.");
            await channel.WriteAsync(request, deadline.Token).ConfigureAwait(false);
            CryptographicOperations.ZeroMemory(request);
            if (stage is not null)
            {
                var proposal = await ReadIdAsync(channel, deadline.Token).ConfigureAwait(false);
                profile = profile with { DeviceId = proposal };
                await stage(profile, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
                await channel.WriteAsync(proposal.ToByteArray(bigEndian: true), deadline.Token).ConfigureAwait(false);
            }
            var deviceId = await ReadIdAsync(channel, deadline.Token).ConfigureAwait(false);
            if (deviceId != profile.DeviceId) throw new InvalidDataException("Unexpected companion device.");
            return (profile, channel);
        }
        catch
        {
            channel?.Dispose();
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(request); }
    }

    private static async Task<Guid> ReadIdAsync(CompanionChannel channel, CancellationToken token)
    {
        var bytes = await channel.ReadAsync(token, 16).ConfigureAwait(false);
        var id = bytes.Length == 16 ? new Guid(bytes, bigEndian: true) : Guid.Empty;
        if (id == Guid.Empty) throw new InvalidDataException("Invalid companion identity.");
        return id;
    }
}
