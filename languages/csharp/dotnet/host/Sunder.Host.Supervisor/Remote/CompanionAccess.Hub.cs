using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Sunder.Companions;
using Sunder.Host.Contracts;

namespace Sunder.Host.Supervisor;

internal sealed record LinkRequest(string Approval, string Verifier, string Name, Guid HostId, string Route,
    string Fingerprint, string Origin, string Account)
{
    public override string ToString() => nameof(LinkRequest);
}
internal sealed record LinkReply(Guid HostId, Guid LinkId, string Credential)
{
    public override string ToString() => nameof(LinkReply);
}
internal sealed record CheckRequest(string Credential, Guid HostId, string HostFingerprint, Guid DeviceId,
    string DeviceFingerprint, string Origin)
{
    public override string ToString() => nameof(CheckRequest);
}
internal sealed record CheckReply(Guid HostId, Guid DeviceId, string DeviceFingerprint, string Name, long Expires);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(LinkRequest))]
[JsonSerializable(typeof(LinkReply))]
[JsonSerializable(typeof(CheckRequest))]
[JsonSerializable(typeof(CheckReply))]
internal sealed partial class HubJson : JsonSerializerContext
{
    internal static readonly HubJson Strict = new(CompanionHub.StrictJson());
}

internal sealed partial class CompanionAccess
{
    private readonly CompanionHub _hub;
    private readonly ICompanionKeyVault? _vault;
    private readonly Dictionary<CompanionSession, HubLease> _leases = [];
    private byte[]? _credential;

    private sealed record HubLease(Guid Link, string Name, long Started, DateTimeOffset Until);

    private string HubAccount(Guid link) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(
        $"sunder/companion/hub/v1/{CompanionHub.Origin}/{CompanionOrigin.Current}/{_host.Id:N}/{_host.Fingerprint}/{link:N}")));

    internal async Task LinkAsync(HostCompanionLink approval, CancellationToken token)
    {
        lock (_gate)
        {
            if (_closed || _vault is null || _store.Hub is not null || _invitation is not null
                || approval.Origin != CompanionOrigin.Current || !CompanionHost.ValidName(approval.Name)
                || !CompanionHost.IsHex(approval.Account, 12)
                || !CompanionHost.IsHex(approval.Approval, 64) || !CompanionHost.IsHex(approval.Verifier, 64)) throw Denied();
        }
        var reply = await _hub.PostAsync("link", new LinkRequest(approval.Approval, approval.Verifier, approval.Name,
            _host.Id, _host.Route, _host.Fingerprint, approval.Origin, approval.Account), HubJson.Strict.LinkRequest, HubJson.Strict.LinkReply, token)
            .ConfigureAwait(false);
        if (reply.HostId != _host.Id || reply.LinkId == Guid.Empty || !CompanionHost.IsHex(reply.Credential, 64)) throw Denied();
        var account = HubAccount(reply.LinkId);
        var bytes = Convert.FromHexString(reply.Credential);
        try
        {
            token.ThrowIfCancellationRequested();
            var envelope = CompanionKeyVault.StoreVerified(_vault, account, bytes, token);
            try
            {
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (_closed || _store.Hub is not null || _invitation is not null) throw Denied();
                    Save(_devices, new(reply.LinkId, approval.Name, approval.Account, envelope, []));
                    _credential = bytes.ToArray();
                    StartRelay();
                }
            }
            catch
            {
                // Preserve a possibly committed credential on an uncertain write.
                if (!Closed) _vault.Delete(account);
                throw;
            }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal async Task UnlinkAsync()
    {
        CompanionSession[] retired;
        CancellationTokenSource? relayStop;
        Task? tunnel;
        string account;
        lock (_gate)
        {
            if (_closed || _store.Hub is not { } registration) throw Denied();
            account = HubAccount(registration.LinkId);
            Save(_devices.Where(d => !d.Synced).ToArray(), null);
            relayStop = _relayStop;
            tunnel = _tunnel;
            _relayStop = null;
            _tunnel = null;
            ClearHubCredential();
            retired = _sessions.Where(s => s.Device.Synced).ToArray();
            foreach (var session in retired) _sessions.Remove(session);
        }
        if (relayStop is not null) await relayStop.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(RetireAsync(retired), tunnel ?? Task.CompletedTask).ConfigureAwait(false);
        relayStop?.Dispose();
        _vault?.Delete(account);
    }

    private void ClearHubCredential()
    {
        if (_credential is { } bytes) CryptographicOperations.ZeroMemory(bytes);
        _credential = null;
    }

    // Only a peer who already knows this exact link can cause a Hub lookup.
    // No link, invitation, package or relay value can select an HTTP origin.
    private async Task<HubLease> VerifyHubAsync(Guid link, Guid id, string fingerprint, CancellationToken token)
    {
        HubRegistration registration;
        string? secret;
        lock (_gate)
        {
            registration = RequireLink(link, id, fingerprint);
            secret = _credential is null ? null : Convert.ToHexStringLower(_credential);
        }
        if (secret is null)
        {
            var loaded = _vault!.Load(HubAccount(link), registration.Envelope);
            try
            {
                if (loaded.Length != 32) throw Denied();
                lock (_gate)
                {
                    RequireLink(link, id, fingerprint);
                    _credential ??= loaded.ToArray();
                    secret = Convert.ToHexStringLower(_credential);
                }
            }
            finally { CryptographicOperations.ZeroMemory(loaded); }
        }
        var started = _clock.GetTimestamp();
        var reply = await _hub.PostAsync("check", new CheckRequest(secret, _host.Id, _host.Fingerprint, id,
            fingerprint, CompanionOrigin.Current), HubJson.Strict.CheckRequest, HubJson.Strict.CheckReply, token)
            .ConfigureAwait(false);
        if (reply.HostId != _host.Id || reply.DeviceId != id || reply.DeviceFingerprint != fingerprint
            || !CompanionHost.ValidName(reply.Name) || reply.Expires <= _clock.GetUtcNow().ToUnixTimeSeconds()
            || reply.Expires > _clock.GetUtcNow().ToUnixTimeSeconds() + 90) throw Denied();
        return new HubLease(link, reply.Name, started, DateTimeOffset.FromUnixTimeSeconds(reply.Expires));
    }

    private HubRegistration RequireLink(Guid link, Guid id, string fingerprint)
    {
        if (_closed || _vault is null || _store.Hub is not { } registration || registration.LinkId != link
            || id == Guid.Empty || registration.Revoked.Contains(id) || fingerprint == _host.Fingerprint
            || _devices.Any(d => (d.Id == id || d.Fingerprint == fingerprint)
                && (!d.Synced || d.Id != id || d.Fingerprint != fingerprint))) throw Denied();
        return registration;
    }

    private PairedDevice AdmitHub(HubLease lease, Guid id, string fingerprint, PairedDevice? device)
    {
        var hub = RequireLink(lease.Link, id, fingerprint);
        if (!Current(lease)) throw Denied();
        if (device is not null)
        {
            if (device.Name == lease.Name) return device;
            var renamed = device with { Name = lease.Name };
            Save(_devices.Select(d => d == device ? renamed : d).ToArray(), hub);
            return renamed;
        }
        // Reserve any pending guest slot. A Hub check grants no package
        // management authority, even when the same name was approved before.
        if (_devices.Length >= PairedDeviceStore.Capacity - (_invitation is null ? 0 : 1)
            || _invitation?.Pending?.DeviceFingerprint == fingerprint || _invitation?.DeviceId == id
            || hub.Revoked.Length >= HubRegistration.MaxRevocations) throw Denied();
        device = new(id, lease.Name, fingerprint, _clock.GetUtcNow(), Synced: true);
        Save([.. _devices, device], hub);
        return device;
    }

    private TimeSpan Remaining(HubLease lease)
    {
        var wall = lease.Until - _clock.GetUtcNow();
        var monotonic = TimeSpan.FromSeconds(60) - _clock.GetElapsedTime(lease.Started);
        return wall < monotonic ? wall : monotonic;
    }

    private bool Current(HubLease lease) => _store.Hub?.LinkId == lease.Link && Remaining(lease) > TimeSpan.Zero;

    private async Task RenewHubAsync(CompanionSession session, HubLease lease)
    {
        try
        {
            var token = session.Lifetime;
            while (!token.IsCancellationRequested)
            {
                var remaining = Remaining(lease);
                if (remaining <= TimeSpan.Zero) return;
                session.LimitLifetime(remaining);
                await Task.Delay(remaining > TimeSpan.FromSeconds(20) ? remaining - TimeSpan.FromSeconds(15) : remaining,
                    _clock, token).ConfigureAwait(false);
                session.EnsureActive();
                var updated = await VerifyHubAsync(lease.Link, session.Device.Id, session.Device.Fingerprint, token).ConfigureAwait(false);
                lock (_gate)
                {
                    session.EnsureActive();
                    if (!Current(updated)) return;
                    _leases[session] = lease = updated;
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or InvalidDataException
            or UnauthorizedAccessException or CryptographicException or ObjectDisposedException) { }
        finally { await session.DisposeAsync().ConfigureAwait(false); }
    }
}
