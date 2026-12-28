using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Sunder.Runtime.LocalState;

namespace Sunder.Companions;

// Windows returns a DPAPI envelope. External vaults keep the secret under
// the opaque account and return an empty envelope. No file-only fallback.
internal interface ICompanionKeyVault
{
    byte[] Store(string account, byte[] seed);
    byte[] Load(string account, byte[] envelope);
    void Delete(string account);
}

internal static class CompanionKeyVault
{
    internal static ICompanionKeyVault Native()
    {
        if (OperatingSystem.IsWindows()) return new WindowsVault();
        if (OperatingSystem.IsMacOS()) return new MacCompanionKeychain();
        if (OperatingSystem.IsLinux()) return new LinuxCompanionVault(CapturedProcessRunner.Run);
        throw new PlatformNotSupportedException("No protected companion key store is available.");
    }

    // Do not put Host IDs, routes, names or enrollment IDs in platform tool
    // arguments. Changing a route does not invalidate an enrolled identity.
    internal static string Account(CompanionHost host, Guid? deviceId, string fingerprint, string? origin = null, Guid? link = null)
    {
        host.Validate();
        if (!CompanionHost.IsHex(fingerprint, 64) || deviceId == Guid.Empty || link == Guid.Empty
            || link is not null && deviceId is null
            || (deviceId is null) != (host.Fingerprint == fingerprint)) throw Invalid();
        var purpose = deviceId is null ? "host" : "device";
        var binding = $"sunder/companion/v1/{purpose}/{host.Id:N}/{host.Fingerprint}/{deviceId:N}/{fingerprint}";
        // Preserve the original account only on the original test origin. A
        // changed origin in a state file must not redirect a stored credential.
        origin = origin is null ? CompanionOrigin.Current : CompanionOrigin.Require(origin);
        if (origin != CompanionOrigin.Reserved) binding += "/" + origin;
        if (link is not null) binding += $"/hub/{CompanionHub.Origin}/{link:N}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(binding)));
    }

    internal static CompanionKey Open(ICompanionKeyVault vault, string account, byte[] envelope, string expected)
    {
        var seed = vault.Load(account, envelope);
        try
        {
            if (seed.Length != 32) throw Invalid();
            var key = new CompanionKey(seed);
            if (key.Fingerprint != expected) throw Invalid();
            return key;
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    // Verify the actual vault entry before publishing a profile or acknowledging
    // staging. Keep the key if replacement succeeded but directory sync failed.
    internal static void Commit(ICompanionKeyVault vault, CompanionStateFile file, string account,
        byte[] seed, string fingerprint, Func<byte[], byte[]> serialize, CancellationToken token,
        Action? beforeCommit = null)
    {
        token.ThrowIfCancellationRequested();
        if (seed.Length is not (32 or 64) || new CompanionKey(seed.AsSpan(0, 32)).Fingerprint != fingerprint)
            throw Invalid();
        file.VerifyCurrent();
        var prior = file.Contents;
        var envelope = StoreVerified(vault, account, seed, token);
        try
        {
            var data = serialize(envelope);
            token.ThrowIfCancellationRequested();
            file.VerifyCurrent();
            beforeCommit?.Invoke();
            file.Commit(data);
        }
        catch
        {
            if (ReferenceEquals(file.Contents, prior)) vault.Delete(account);
            throw;
        }
    }

    // Check the entire entry, including an independent Host routing
    // credential when present. A key-only readback would lose it.
    internal static byte[] StoreVerified(ICompanionKeyVault vault, string account, byte[] seed, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var envelope = vault.Store(account, seed);
        try
        {
            token.ThrowIfCancellationRequested();
            var stored = vault.Load(account, envelope);
            try { if (!CryptographicOperations.FixedTimeEquals(stored, seed)) throw Invalid(); }
            finally { CryptographicOperations.ZeroMemory(stored); }
            return envelope;
        }
        catch
        {
            vault.Delete(account);
            throw;
        }
    }

    internal static InvalidDataException Invalid() => new("The protected companion identity is missing or does not match.");

    [SupportedOSPlatform("windows")]
    private sealed class WindowsVault : ICompanionKeyVault
    {
        public byte[] Store(string account, byte[] seed)
            => ProtectedData.Protect(seed, Convert.FromHexString(account), DataProtectionScope.CurrentUser);

        public byte[] Load(string account, byte[] envelope)
            => ProtectedData.Unprotect(envelope, Convert.FromHexString(account), DataProtectionScope.CurrentUser);

        public void Delete(string account) { } // The envelope lives only in the private document.
    }
}

internal sealed class LinuxCompanionVault(
    Func<string, IReadOnlyList<string>, string?, TimeSpan, CapturedProcessResult> run) : ICompanionKeyVault
{
    private const string Attribute = "sunder-companion-key-v1";

    public byte[] Store(string account, byte[] seed)
    {
        Execute(["store", "--label=Sunder companion key", Attribute, account], Convert.ToBase64String(seed));
        return [];
    }

    public byte[] Load(string account, byte[] envelope)
    {
        if (envelope.Length != 0) throw CompanionKeyVault.Invalid();
        var text = Execute(["lookup", Attribute, account], null).TrimEnd('\r', '\n');
        if (text.Length is not (44 or 88)) throw CompanionKeyVault.Invalid();
        var bytes = new byte[text.Length == 44 ? 32 : 64];
        if (Convert.TryFromBase64String(text, bytes, out var size) && size == bytes.Length) return bytes;
        CryptographicOperations.ZeroMemory(bytes);
        throw CompanionKeyVault.Invalid();
    }

    public void Delete(string account) => Execute(["clear", Attribute, account], null);

    private string Execute(string[] arguments, string? input)
    {
        CapturedProcessResult result;
        try { result = run("/usr/bin/secret-tool", arguments, input, TimeSpan.FromSeconds(5)); }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new IOException("The desktop Secret Service requires /usr/bin/secret-tool.");
        }
        if (result.ExitCode != 0 || result.TimedOut || result.OutputTruncated)
            throw new IOException("The desktop Secret Service could not access a companion key.");
        return result.StandardOutput;
    }
}
