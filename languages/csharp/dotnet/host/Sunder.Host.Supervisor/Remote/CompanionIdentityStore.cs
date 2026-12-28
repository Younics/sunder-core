using System.Security.Cryptography;
using System.Text.Json;
using Sunder.Companions;

namespace Sunder.Host.Supervisor;

// Only explicit first-time setup can create a Host key. Ordinary startup
// cannot replace a lost key, a corrupt identity or a missing vault entry.
internal sealed class CompanionIdentityStore(string hostRoot, Guid hostId, ICompanionKeyVault vault, CompanionHub? hub = null)
{
    internal CompanionIdentityStore(string hostRoot, Guid hostId) : this(hostRoot, hostId, CompanionKeyVault.Native()) { }

    internal sealed record RecoveryState(string IdentityDigest, string DevicesDigest);

    internal RecoveryState PrepareRecovery()
    {
        using var file = new CompanionStateFile(hostRoot, "identity");
        using var devices = new CompanionStateFile(hostRoot, "devices");
        if (file.Contents is null && devices.Contents is null)
            throw new InvalidOperationException("No existing companion setup to recover.");
        return Capture(file, devices);
    }

    private static RecoveryState Capture(CompanionStateFile file, CompanionStateFile devices)
        => new(Digest(file.Contents), Digest(devices.Contents));

    private static string Digest(byte[]? data) => data is null ? "" : Convert.ToHexStringLower(SHA256.HashData(data));

    internal CompanionHost Provision(CancellationToken token) => Replace(null, token);

    internal void Recover(RecoveryState expected, CancellationToken token)
        => Replace(expected ?? throw new ArgumentNullException(nameof(expected)), token);

    private CompanionHost Replace(RecoveryState? recovery, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var file = new CompanionStateFile(hostRoot, "identity");
        using var devices = new CompanionStateFile(hostRoot, "devices");
        if (recovery is null && (file.Contents is not null || devices.Contents is not null))
            throw new InvalidOperationException("Companion setup already exists. Open it or recover the existing identity.");
        if (recovery is not null && recovery != Capture(file, devices))
            throw new InvalidOperationException("Companion state changed during recovery.");
        var previous = recovery is null ? null : PreviousAccount(file);

        // Store two independent random values under one protected account.
        // Only the second value can ever be sent to the routing service.
        var seed = RandomNumberGenerator.GetBytes(32 + CompanionRelayProtocol.CredentialBytes);
        try
        {
            var key = new CompanionKey(seed.AsSpan(0, 32));
            var host = new CompanionHost(hostId, key.Fingerprint, CompanionRelayProtocol.Route(seed.AsSpan(32)));
            var account = CompanionKeyVault.Account(host, null, key.Fingerprint);
            // A vault error or cancellation before this point leaves both files
            // intact. Once replacement starts, bind the empty list to the new
            // key first. A crash between files then blocks both old and new
            // access until the local owner repeats recovery.
            CompanionKeyVault.Commit(vault, file, account, seed, key.Fingerprint,
                envelope => JsonSerializer.SerializeToUtf8Bytes(new Identity(3, host, envelope, CompanionOrigin.Current),
                    CompanionStateFile.Options),
                token, recovery is null ? devices.VerifyCurrent : () => PairedDeviceStore.Reset(devices, host));
            if (previous is not null && previous != account)
            {
                // This vault entry may already be missing. Its deletion is
                // independent of revocation, which is durable at this point.
                try { vault.Delete(previous); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException) { }
            }
            return host;
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    private string? PreviousAccount(CompanionStateFile file)
    {
        try
        {
            if (file.Read<Identity>() is { Host: { } old } identity && old.Id == hostId)
                return CompanionKeyVault.Account(old, null, old.Fingerprint, identity.BoundOrigin());
        }
        catch (InvalidDataException) { } // Never guess which vault account to remove.
        return null;
    }

    internal CompanionAccess Open()
    {
        using var file = new CompanionStateFile(hostRoot, "identity");
        var identity = file.Read<Identity>() ?? throw CompanionKeyVault.Invalid();
        if (identity.Host.Id != hostId || identity.BoundOrigin() != CompanionOrigin.Current)
            throw CompanionKeyVault.Invalid();
        var host = identity.Host;
        var account = CompanionKeyVault.Account(host, null, host.Fingerprint);
        var bytes = vault.Load(account, identity.Envelope);
        try
        {
            if (bytes.Length != (identity.Version == 1 ? 32 : 64)) throw CompanionKeyVault.Invalid();
            var key = new CompanionKey(bytes.AsSpan(0, 32));
            var registration = bytes.AsSpan(32);
            if (key.Fingerprint != host.Fingerprint
                || !registration.IsEmpty && CompanionRelayProtocol.Route(registration) != host.Route)
                throw CompanionKeyVault.Invalid();
            file.VerifyCurrent();
            return new CompanionAccess(hostRoot, hostId, key, host.Route, registration: registration, vault: vault, hub: hub);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private sealed record Identity(int Version, CompanionHost Host, byte[] Envelope, string? RelayOrigin = null)
    {
        internal string BoundOrigin() => Version switch
        {
            1 or 2 when RelayOrigin is null => CompanionOrigin.Reserved,
            3 when RelayOrigin is not null => CompanionOrigin.Require(RelayOrigin),
            _ => throw CompanionKeyVault.Invalid(),
        };
    }
}
