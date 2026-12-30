using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace Sunder.Companions;

// Only the public route is sent to the web origin. UI code must strip the
// fragment before loading other resources. Never log or persist the full link.
internal sealed class CompanionInvitation : IDisposable
{
    private byte[]? _secret;

    internal CompanionInvitation(CompanionHost host, ReadOnlySpan<byte> secret, string? direct = null)
    {
        host.Validate();
        if (secret.Length != 32) throw new ArgumentException("Invalid invitation.", nameof(secret));
        Host = host;
        if (direct is not null && !CompanionDirect.Valid(direct)) throw new InvalidDataException();
        Direct = direct;
        _secret = secret.ToArray();
    }

    internal CompanionHost Host { get; }
    internal string? Direct { get; }
    private byte[] Secret => _secret ?? throw new ObjectDisposedException(nameof(CompanionInvitation));
    internal string CreateLink() => Direct is null ? Host.InvitationPrefix + Convert.ToHexStringLower(Secret)
        : $"{CompanionHost.Origin}#pair-v2.{Host.Id:N}.{Host.Fingerprint}.{Host.Route}.{Convert.ToHexStringLower(Secret)}.{Direct}";

    internal static CompanionInvitation ParseLink(string link)
    {
        var host = CompanionHost.ParseLink(link, out var secret, out var direct);
        var bytes = Convert.FromHexString(secret);
        try { return new CompanionInvitation(host, bytes, direct); }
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

internal sealed record CompanionProfile(CompanionHost Host, Guid DeviceId)
{
    // Omit for guest profiles: the canonical metadata is authenticated as part
    // of an existing browser profile's sealed key.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? LinkId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Direct { get; init; }
}

internal static class CompanionPairing
{
    internal const byte Enroll = 1;
    internal const byte Resume = 2;
    internal const byte Synced = 3;
    internal const int MaxRequestBytes = 33 + 64 * 3;

    internal static bool ValidName(string? value)
        => CompanionHost.ValidName(value);

    // Stage the proposed profile with this key before allowing approval. If the
    // last reply is lost, the caller can reconnect without replaying enrollment.
    // A staged profile is never proof that the owner approved this device.
    internal static Task<(CompanionProfile Profile, CompanionChannel Channel)> PairAsync(
        WebSocket socket, CompanionKey key, CompanionInvitation invitation, string name,
        Func<CompanionProfile, CancellationToken, Task> stage, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(stage);
        return OpenAsync(socket, key, new CompanionProfile(invitation.Host, Guid.Empty) { Direct = invitation.Direct },
            invitation.CreateRequest(name), stage, token);
    }

    internal static async Task<CompanionChannel> ReconnectAsync(
        WebSocket socket, CompanionKey key, CompanionProfile profile, CancellationToken token)
    {
        if (profile.DeviceId == Guid.Empty || profile.LinkId == Guid.Empty) throw new InvalidDataException("No paired device selected.");
        byte[] request = profile.LinkId is { } link
            ? [Synced, .. profile.DeviceId.ToByteArray(bigEndian: true), .. link.ToByteArray(bigEndian: true)]
            : [Resume, .. profile.DeviceId.ToByteArray(bigEndian: true)];
        var result = await OpenAsync(socket, key, profile, request, null, token).ConfigureAwait(false);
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
