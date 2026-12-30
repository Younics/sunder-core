using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Sunder.Companions;

internal sealed record HubReturn(string Approval, string? Account)
{
    public override string ToString() => nameof(HubReturn);
}

// The initiating window holds the verifier. Its digest also identifies the
// unique pending return. The callback never supplies the verifier or a URL.
internal sealed class HubChallenge : IDisposable
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private readonly TimeProvider _clock;
    private readonly DateTimeOffset _expires;
    private readonly long _started;
    private byte[]? _verifier;

    internal HubChallenge(string purpose, TimeProvider? clock = null)
    {
        if (purpose is not ("host" or "device" or "pairings")) throw new ArgumentException(nameof(purpose));
        _clock = clock ?? TimeProvider.System;
        _expires = _clock.GetUtcNow() + Lifetime;
        _started = _clock.GetTimestamp();
        _verifier = RandomNumberGenerator.GetBytes(32);
        Digest = Convert.ToHexStringLower(SHA256.HashData(_verifier));
        Purpose = purpose;
        Address = new Uri($"{CompanionHub.Origin}/remote?purpose={purpose}&challenge={Digest}");
    }

    internal static readonly Uri Management = new($"{CompanionHub.Origin}/remote");
    internal Uri Address { get; }
    internal string Digest { get; }
    internal string Purpose { get; }
    private bool Linking => Purpose == "host";
    internal bool Expired => _verifier is null || _clock.GetUtcNow() >= _expires
        || _clock.GetElapsedTime(_started) >= Lifetime;

    internal HubReturn? ReadReturn(string value)
    {
        if (Expired || value.Length > 160) return null;
        var parts = value.Split('.');
        if (parts.Length != (Linking ? 4 : 3) || parts[0] != "#hub-v1" || parts[1] != Digest
            || !CompanionHost.IsHex(parts[2], 64) || Linking && !CompanionHost.IsHex(parts[3], 12)) return null;
        return new(parts[2], Linking ? parts[3] : null);
    }

    internal string Consume()
    {
        try
        {
            if (Expired) throw CompanionHub.Invalid();
            return Convert.ToHexStringLower(_verifier!);
        }
        finally { Dispose(); }
    }

    public void Dispose()
    {
        if (_verifier is { } bytes) CryptographicOperations.ZeroMemory(bytes);
        _verifier = null;
    }
}

internal sealed record KnownDevice(Guid DeviceId, string Fingerprint);
internal sealed record ConnectRequest(string Approval, string Verifier, string Name, string[] Fingerprints,
    string Origin, KnownDevice[] Known, Guid[]? Skip)
{
    public override string ToString() => nameof(ConnectRequest);
}
internal sealed record DirectoryHost(Guid HostId, string Name, string Route, string Fingerprint,
    Guid LinkId, Guid DeviceId = default, string? DeviceFingerprint = null);
internal sealed record ConnectReply(DirectoryHost[] Hosts);

// A label is an address book entry only. Never serialize a profile, route,
// enrollment, local permissions or key material as part of this exchange.
internal sealed record PairingLabel(string Name, string Fingerprint);
internal sealed record PairingsRequest(string Approval, string Verifier, string Origin, PairingLabel[] Pairings)
{
    public override string ToString() => nameof(PairingsRequest);
}
internal sealed record PairingsReply(int Saved);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ConnectRequest))]
[JsonSerializable(typeof(ConnectReply))]
[JsonSerializable(typeof(PairingsRequest))]
[JsonSerializable(typeof(PairingsReply))]
internal sealed partial class AccountJson : JsonSerializerContext
{
    internal static readonly AccountJson Strict = new(CompanionHub.StrictJson());
}

internal sealed class CompanionAccount(ICompanionProfiles profiles, CompanionHub hub)
{
    internal Task SavePairingsAsync(HubReturn response, HubChallenge challenge, RememberedHost[] current, CancellationToken token)
        => SavePairingsAsync(hub, response, challenge, current.Where(h => h.Profile.LinkId is null)
            .Select(h => new PairingLabel(h.Name, h.Profile.Host.Fingerprint)).ToArray(), token);

    internal static async Task SavePairingsAsync(CompanionHub destination, HubReturn response, HubChallenge challenge,
        PairingLabel[] pairings, CancellationToken token)
    {
        if (challenge.Purpose != "pairings" || response.Account is not null || !CompanionHost.IsHex(response.Approval, 64)
            || pairings.Length is 0 or > RememberedHost.Capacity
            || pairings.Any(p => !CompanionHost.ValidName(p.Name) || !CompanionHost.IsHex(p.Fingerprint, 64))
            || pairings.Select(p => p.Fingerprint).Distinct(StringComparer.Ordinal).Count() != pairings.Length)
            throw CompanionHub.Invalid();
        var request = new PairingsRequest(response.Approval, challenge.Consume(), CompanionOrigin.Current, pairings);
        var reply = await destination.PostAsync("pairings", request, AccountJson.Strict.PairingsRequest,
            AccountJson.Strict.PairingsReply, token).ConfigureAwait(false);
        if (reply.Saved != pairings.Length) throw CompanionHub.Invalid();
    }

    internal async Task<(int Synced, int Guests)> SyncAsync(string name, string approval, HubChallenge challenge,
        RememberedHost[] expected, CancellationToken token)
    {
        if (challenge.Purpose != "device" || !CompanionHost.ValidName(name) || !CompanionHost.IsHex(approval, 64))
            throw CompanionHub.Invalid();
        // Compare pins and capacity before granting access. The only skipped
        // identifiers sent back are link IDs from this very directory.
        var remaining = await profiles.VerifySyncedAsync(expected, token).ConfigureAwait(false);
        var preview = new ConnectRequest(approval, challenge.Consume(), name, [], CompanionOrigin.Current, [], null);
        var inventory = await ExchangeAsync(preview, token).ConfigureAwait(false);
        var selected = new List<DirectoryHost>();
        var skipped = new List<Guid>();
        var ids = new HashSet<Guid> { Guid.Empty };
        var pins = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in inventory)
        {
            if (item is null || !CompanionHost.ValidName(item.Name) || !ids.Add(item.HostId) || !ids.Add(item.LinkId)
                || !pins.Add(item.Fingerprint) || item.DeviceId != Guid.Empty || item.DeviceFingerprint is not null)
                throw CompanionHub.Invalid();
            var host = new CompanionHost(item.HostId, item.Fingerprint, item.Route);
            host.Validate();
            var prior = expected.SingleOrDefault(p => p.Profile.Host.Id == host.Id);
            if (expected.Any(e => e != prior && e.Profile.Host.Fingerprint == host.Fingerprint
                || e.DeviceFingerprint == host.Fingerprint)) throw CompanionHub.Invalid();
            if (prior is not null)
            {
                if (prior.Profile.Host != host) throw CompanionHub.Invalid();
                if (prior.Profile.LinkId is null)
                {
                    skipped.Add(item.LinkId);
                    continue;
                }
                if (prior.Profile.LinkId != item.LinkId || prior.Name != item.Name) throw CompanionHub.Invalid();
            }
            selected.Add(item);
        }
        var known = expected.Where(e => e.Profile.LinkId.HasValue)
            .Select(e => new KnownDevice(e.Profile.DeviceId, e.DeviceFingerprint)).ToArray();
        if (selected.Count - known.Length > remaining
            || expected.Any(e => e.Profile.LinkId is { } link && !selected.Any(h => h.LinkId == link && h.HostId == e.Profile.Host.Id)))
            throw CompanionHub.Invalid();
        var seeds = new List<byte[]>();
        try
        {
            var keys = new string[RememberedHost.Capacity];
            for (var i = 0; i < keys.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var seed = RandomNumberGenerator.GetBytes(32);
                seeds.Add(seed);
                keys[i] = new CompanionKey(seed).Fingerprint;
            }
            var request = preview with { Fingerprints = keys, Known = known, Skip = skipped.ToArray() };
            var hosts = await ExchangeAsync(request, token).ConfigureAwait(false);
            if (hosts.Length != selected.Count) throw CompanionHub.Invalid();
            var added = new List<(RememberedHost Host, byte[] Seed)>();
            for (var i = 0; i < hosts.Length; i++)
            {
                var item = hosts[i];
                if (item is null || item with { DeviceId = default, DeviceFingerprint = null } != selected[i]
                    || !ids.Add(item.DeviceId) || item.DeviceFingerprint is not { } fingerprint || !pins.Add(fingerprint))
                    throw CompanionHub.Invalid();
                var host = new CompanionHost(item.HostId, item.Fingerprint, item.Route);
                var saved = new RememberedHost(item.Name, new(host, item.DeviceId) { LinkId = item.LinkId }, fingerprint);
                var prior = expected.SingleOrDefault(p => p.Profile.Host.Id == host.Id);
                if (prior is not null)
                {
                    if (prior != saved) throw CompanionHub.Invalid();
                    continue;
                }
                if (item.DeviceFingerprint != keys[i] || expected.Any(e => e.Profile.DeviceId == item.DeviceId
                    || e.DeviceFingerprint == keys[i]))
                    throw CompanionHub.Invalid();
                added.Add((saved, seeds[i]));
            }
            await profiles.AddSyncedAsync(expected, added, token).ConfigureAwait(false);
            return (hosts.Length, skipped.Count);
        }
        finally
        {
            foreach (var seed in seeds) CryptographicOperations.ZeroMemory(seed);
        }
    }

    private async Task<DirectoryHost[]> ExchangeAsync(ConnectRequest request, CancellationToken token)
    {
        var reply = await hub.PostAsync("connect", request, AccountJson.Strict.ConnectRequest, AccountJson.Strict.ConnectReply,
            token).ConfigureAwait(false);
        return reply.Hosts is { Length: <= RememberedHost.Capacity } hosts ? hosts : throw CompanionHub.Invalid();
    }
}
