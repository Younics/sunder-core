using System.Security.Cryptography;
using System.Text.Json;
using Sunder.Companions;

namespace Sunder.Host.Supervisor;

// Only explicit first-time setup can create a Host key. Ordinary startup
// cannot replace a lost key, a corrupt identity or a missing vault entry.
internal sealed class CompanionIdentityStore(string hostRoot, Guid hostId, ICompanionKeyVault vault)
{
    internal CompanionIdentityStore(string hostRoot, Guid hostId) : this(hostRoot, hostId, CompanionKeyVault.Native()) { }

    internal CompanionHost Provision(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var file = new CompanionStateFile(hostRoot, "identity");
        using var devices = new CompanionStateFile(hostRoot, "devices");
        if (file.Contents is not null || devices.Contents is not null)
            throw new InvalidOperationException("Companion setup already exists. Open it or recover the existing identity.");

        var seed = RandomNumberGenerator.GetBytes(32);
        try
        {
            var key = new CompanionKey(seed);
            var host = new CompanionHost(hostId, key.Fingerprint, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));
            var account = CompanionKeyVault.Account(host, null, key.Fingerprint);
            CompanionKeyVault.Commit(vault, file, account, seed, key.Fingerprint,
                envelope => JsonSerializer.SerializeToUtf8Bytes(new Identity(1, host, envelope), CompanionStateFile.Options), token);
            return host;
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    internal CompanionAccess Open()
    {
        using var file = new CompanionStateFile(hostRoot, "identity");
        var identity = file.Read<Identity>() ?? throw CompanionKeyVault.Invalid();
        if (identity.Version != 1 || identity.Host.Id != hostId) throw CompanionKeyVault.Invalid();
        var host = identity.Host;
        var account = CompanionKeyVault.Account(host, null, host.Fingerprint);
        var key = CompanionKeyVault.Open(vault, account, identity.Envelope, host.Fingerprint);
        file.VerifyCurrent();
        return new CompanionAccess(hostRoot, hostId, key, host.Route);
    }

    private sealed record Identity(int Version, CompanionHost Host, byte[] Envelope);
}
