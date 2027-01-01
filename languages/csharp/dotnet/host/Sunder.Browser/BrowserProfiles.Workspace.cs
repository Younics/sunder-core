using System.Runtime.InteropServices.JavaScript;
using System.Security.Cryptography;
using System.Text.Json;
using Sunder.Companions;

namespace Sunder.Browser;

internal sealed partial class BrowserProfiles
{
    [JSImport("saveWorkspace", "profiles")]
    private static partial Task SaveWorkspace(string metadata, byte[] seed);

    [JSImport("loadWorkspace", "profiles")]
    private static partial Task<JSObject> LoadWorkspace();

    private string? _workspaceLayout;

    internal async Task<IRemoteSession?> OpenWorkspaceAsync(string? launch, RememberedHost? expected, CancellationToken token)
    {
        byte[]? seed = null;
        byte[]? ticket = null;
        try
        {
            RememberedHost local;
            if (launch is not null)
            {
                var host = CompanionHost.ParseWorkspace(launch, out var value);
                ticket = Convert.FromHexString(value);
                seed = RandomNumberGenerator.GetBytes(32);
                local = new("This device", new(host, Guid.Empty), new CompanionKey(seed).Fingerprint);
            }
            else
            {
                using var stored = await LoadWorkspace();
                if (!stored.HasProperty("metadata")) return null;
                try
                {
                    var text = stored.GetPropertyAsString("metadata") ?? throw new InvalidDataException();
                    local = JsonSerializer.Deserialize(text, Json.RememberedHost) ?? throw new InvalidDataException();
                    if (!local.Workspace || Metadata(local) != text) throw new InvalidDataException();
                    seed = stored.GetPropertyAsByteArray("seed") ?? throw new InvalidDataException();
                }
                finally { Clear(stored); }
            }
            // A new launch in another tab can replace the saved workspace.
            // Never use the replacement key to reconnect this tab.
            if (expected is not null && local != expected) throw new InvalidDataException();
            var key = new CompanionKey(seed);
            if (key.Fingerprint != local.DeviceFingerprint) throw new InvalidDataException();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var socket = await CompanionRelaySocket.OpenWorkspaceAsync(timeout.Token);
            var channel = await CompanionChannel.ConnectAsync(socket, key, local.Profile.Host.Fingerprint, timeout.Token);
            try
            {
                byte[] proof = ticket is null ? [2] : [1, .. ticket];
                try { await channel.WriteAsync(proof, timeout.Token); }
                finally { CryptographicOperations.ZeroMemory(proof); }
                var received = await channel.ReadAsync(timeout.Token, 16);
                if (received.Length != 16 || new Guid(received, true) != local.Profile.Host.Id) throw new InvalidDataException();
                timeout.Token.ThrowIfCancellationRequested();
                if (ticket is not null) await SaveWorkspace(Metadata(local), seed);
                if (!await CompanionPresence.RuntimeReadyAsync(channel, token)) throw new RemoteRuntimeOfflineException();
                token.ThrowIfCancellationRequested();
                // There is no enrollment ID. Scope display preferences to the
                // authenticated local Host, across Supervisor restarts.
                _workspaceLayout = "local:" + Convert.ToHexStringLower(SHA256.HashData(received));
                return new CompanionConnections.Session(local, new CompanionApplicationClient(channel));
            }
            catch { channel.Dispose(); throw; }
        }
        finally
        {
            if (seed is not null) CryptographicOperations.ZeroMemory(seed);
            if (ticket is not null) CryptographicOperations.ZeroMemory(ticket);
        }
    }
}
