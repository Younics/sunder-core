using System.Security.Cryptography;
using System.Text.Json;
using Sunder.Companions;
using Xunit;

namespace Sunder.Host.Supervisor.Tests;

public sealed partial class CompanionIdentityTests
{
    private static DirectoryHost Linked(string name)
        => new(Guid.NewGuid(), name, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
            Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)), Guid.NewGuid());

    private sealed class DirectoryExchange(params DirectoryHost[] entries)
    {
        internal DirectoryHost[] Inventory = entries;
        internal DirectoryHost[] Grants = [];
        internal Func<DirectoryHost[], DirectoryHost[]> Reply = rows => rows;
        internal int Reads, Writes;
        internal Guid[] Skipped = [];
        internal KnownDevice[] Known = [];
        internal byte[]? Body;

        internal Task<byte[]> SendAsync(Uri url, byte[] bytes, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(CompanionHub.Origin + "/api/v1/remote/connect", url.AbsoluteUri);
            Body = bytes;
            var input = JsonSerializer.Deserialize(bytes, AccountJson.Strict.ConnectRequest)!;
            Assert.Equal(CompanionOrigin.Current, input.Origin);
            Assert.DoesNotContain(input.Approval, input.ToString());
            Assert.DoesNotContain(input.Verifier, input.ToString());
            if (input.Skip is null)
            {
                Assert.Empty(input.Known);
                Assert.Empty(input.Fingerprints);
                Reads++;
                // The preview omits both device fields.
                return Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    hosts = Inventory.Select(h => new { h.HostId, h.Name, h.Route, h.Fingerprint, h.LinkId }),
                }, CompanionHub.StrictJson()));
            }
            Writes++;
            Skipped = input.Skip;
            Known = input.Known;
            Assert.Equal(RememberedHost.Capacity, input.Fingerprints.Distinct().Count());
            Assert.All(input.Fingerprints, key => Assert.True(CompanionHost.IsHex(key, 64)));
            Grants = Inventory.Where(h => !Skipped.Contains(h.LinkId)).Select((h, i) =>
                Grants.SingleOrDefault(g => g.LinkId == h.LinkId && Known.Contains(new(g.DeviceId, g.DeviceFingerprint!)))
                ?? h with { DeviceId = Guid.NewGuid(), DeviceFingerprint = input.Fingerprints[i] }).ToArray();
            return Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(new ConnectReply(Reply(Grants)), AccountJson.Strict.ConnectReply));
        }
    }

    private async Task<(int Synced, int Guests)> SignInAsync(NativeCompanionProfiles profiles, DirectoryExchange directory,
        RememberedHost[]? expected = null)
    {
        using var challenge = new HubChallenge("device");
        var client = new CompanionAccount(profiles, new(directory.SendAsync));
        return await client.SyncAsync("Tablet", new('a', 64), challenge, expected ?? profiles.List(), Token);
    }

    [Fact]
    public async Task ConcurrentMenuAndPresentationSavesPublishEveryAssetForTheEnrollment()
    {
        var profiles = new NativeCompanionProfiles(AppRoot, _vault);
        Assert.Equal((1, 0), await SignInAsync(profiles, new DirectoryExchange(Linked("Studio"))));
        var host = Assert.Single(profiles.List());
        var files = Enumerable.Range(0, 24).Select(i => BitConverter.GetBytes(i))
            .ToDictionary(bytes => Convert.ToHexStringLower(SHA256.HashData(bytes)));

        await Task.WhenAll(files.Concat(files.Take(3)).Select(async pair =>
        {
            var commit = profiles.SaveAsync(host, pair.Key, pair.Value, Token);
            var presence = profiles.ListAsync(Token);
            await Task.WhenAll(commit, presence);
            Assert.Equal(host, Assert.Single(await presence));
        }));

        var reopened = new NativeCompanionProfiles(AppRoot, _vault);
        foreach (var (digest, bytes) in files)
            Assert.Equal(bytes, await reopened.ReadAsync(host, digest, bytes.Length, Token));
        Assert.Empty(Directory.GetFiles(AppRoot, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ProfileChangesBehindAVaultPromptRecheckTheEnrollmentAndHonorCancellation()
    {
        var profiles = new NativeCompanionProfiles(AppRoot, _vault);
        var directory = new DirectoryExchange(Linked("Studio"));
        await SignInAsync(profiles, directory);
        var expected = profiles.List();
        var original = Assert.Single(expected);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        _vault.AfterStore = () => { entered.TrySetResult(); release.Wait(Token); };
        directory.Inventory = [.. directory.Inventory, Linked("Office")];
        var sync = SignInAsync(profiles, directory, expected);
        await entered.Task.WaitAsync(Token);
        Task<int> stale;
        Task forget;
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var canceled = profiles.ForgetAsync(original, stop.Token);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.WaitAsync(Token));
            stale = profiles.VerifySyncedAsync(expected, Token);
            forget = profiles.ForgetAsync(original, Token);
            Assert.False(stale.IsCompleted);
            Assert.False(forget.IsCompleted);
        }
        finally { release.Set(); }
        Assert.Equal((2, 0), await sync);
        await Assert.ThrowsAsync<InvalidDataException>(() => stale);
        await forget;
        Assert.Equal("Office", Assert.Single(await profiles.ListAsync(Token)).Name);
        Assert.Single(_vault.Values);
    }

    [Fact]
    public async Task CompanionAssetsSurviveRestartAndForgetRejectsLatePublicationToThatEnrollment()
    {
        var profiles = new NativeCompanionProfiles(AppRoot, _vault);
        var directory = new DirectoryExchange(Linked("Work"), Linked("Studio"));
        Assert.Equal((2, 0), await SignInAsync(profiles, directory));
        var saved = profiles.List();
        var bytes = "verified presentation"u8.ToArray();
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        await profiles.SaveAsync(saved[0], digest, bytes, Token);
        var reopened = new NativeCompanionProfiles(AppRoot, _vault);
        Assert.Equal(bytes, await reopened.ReadAsync(saved[0], digest, bytes.Length, Token));
        Assert.Null(await reopened.ReadAsync(saved[0], digest, bytes.Length + 1, Token));
        Assert.Null(await reopened.ReadAsync(saved[0], "../profiles.v1", bytes.Length, Token));
        Assert.Null(await reopened.ReadAsync(saved[1], digest, bytes.Length, Token));
        await reopened.SaveAsync(saved[1], digest, bytes, Token);
        profiles.Forget(saved[0]);
        Assert.Null(await reopened.ReadAsync(saved[0], digest, bytes.Length, Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => reopened.SaveAsync(saved[0], digest, bytes, Token));
        Assert.Null(await reopened.ReadAsync(saved[0], digest, bytes.Length, Token));
        Assert.Equal(bytes, await reopened.ReadAsync(saved[1], digest, bytes.Length, Token));
        Assert.Single(Directory.GetFiles(AppRoot, digest, SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(AppRoot, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task DirectPairing_SyncUsesIndependentTunnelKeyAndKeepsDirectGrantPrivate()
    {
        var store = new CompanionIdentityStore(_root, _id, _vault);
        var host = store.Provision(Token);
        await using var owner = store.Open();
        var profiles = new NativeCompanionProfiles(AppRoot, _vault);
        var (invitation, pending) = owner.Invite("192.168.10.2,100.64.10.2");
        using var invite = invitation;
        using var wire = await CompanionTestLink.OpenAsync(Token);
        var accepting = owner.Listener.AcceptAsync(wire.Relay, Token);
        var pairing = profiles.PairAsync(wire.End, invite, "LAN", "Tablet", Token);
        await owner.ApproveAsync(await RequestAsync(pending, pairing, accepting), true);
        await using var session = await accepting;
        using var channel = (await pairing).Channel;
        var direct = Assert.Single(profiles.List());
        Assert.Equal(invite.Direct, direct.Profile.Direct);
        var overlay = new DirectoryHost(host.Id, "Studio", host.Route, host.Fingerprint, Guid.NewGuid());
        var directory = new DirectoryExchange(overlay);
        Assert.Equal((1, 0), await SignInAsync(profiles, directory));
        Assert.Empty(directory.Known);
        var saved = profiles.List();
        Assert.Equal(2, saved.Length);
        var synced = Assert.Single(RememberedHost.Preferred(saved));
        Assert.Equal(overlay.LinkId, synced.Profile.LinkId);
        Assert.Null(synced.Profile.Direct);
        Assert.NotEqual(direct.DeviceFingerprint, synced.DeviceFingerprint);
        Assert.Equal((1, 0), await SignInAsync(profiles, directory));
        Assert.Equal(synced.DeviceFingerprint, Assert.Single(directory.Known).Fingerprint);
        Assert.True(session.Device.ManagePackages);
        profiles.Forget(synced);
        Assert.Equal(direct, Assert.Single(RememberedHost.Preferred(profiles.List())));
        session.EnsureActive();
    }

    [Fact]
    public async Task HubSignIn_PreservesApprovedGuestsAndRefreshesOnlyKeysHeldByThisClient()
    {
        var store = new CompanionIdentityStore(_root, _id, _vault);
        var host = store.Provision(Token);
        await using var owner = store.Open();
        var profiles = new NativeCompanionProfiles(AppRoot, _vault);
        var (invitation, pending) = owner.Invite();
        using var invite = invitation;
        using var wire = await CompanionTestLink.OpenAsync(Token);
        var accepting = owner.AcceptAsync(wire.Relay, Token);
        var pairing = profiles.PairAsync(wire.End, invite, "Local label", "Tablet", Token);
        await owner.ApproveAsync(await RequestAsync(pending, pairing, accepting), true);
        await using var session = await accepting;
        using var channel = (await pairing).Channel;
        var guest = Assert.Single(profiles.List());
        var overlap = new DirectoryHost(host.Id, "Hub label", host.Route, host.Fingerprint, Guid.NewGuid());
        var directory = new DirectoryExchange(Linked("Studio"), overlap, Linked("Home"));
        Assert.Equal((2, 1), await SignInAsync(profiles, directory));
        Assert.Equal([overlap.LinkId], directory.Skipped);
        Assert.Empty(directory.Known);
        var saved = new NativeCompanionProfiles(AppRoot, _vault).List();
        Assert.Equal(guest, saved[0]);
        Assert.True(session.Device.ManagePackages);
        Assert.Equal(3, saved.Select(h => h.DeviceFingerprint).Distinct().Count());
        Assert.Equal(3, saved.Select(h => h.Profile.DeviceId).Distinct().Count());
        foreach (var item in saved.Skip(1))
        {
            Assert.NotNull(item.Profile.LinkId);
            var account = CompanionKeyVault.Account(item.Profile.Host, item.Profile.DeviceId, item.DeviceFingerprint,
                link: item.Profile.LinkId);
            Assert.Equal(item.DeviceFingerprint, new CompanionKey(_vault.Values[account]).Fingerprint);
            Assert.False(_vault.Values.ContainsKey(CompanionKeyVault.Account(item.Profile.Host, item.Profile.DeviceId,
                item.DeviceFingerprint)));
        }
        var writes = _vault.Writes;
        Assert.Equal((2, 1), await SignInAsync(profiles, directory));
        Assert.Equal(writes, _vault.Writes);
        Assert.Equal(saved, profiles.List());
        Assert.Equal(saved.Skip(1).Select(h => new KnownDevice(h.Profile.DeviceId, h.DeviceFingerprint)), directory.Known);
        profiles.Forget(saved[1]);
        Assert.Equal((2, 1), await SignInAsync(profiles, directory));
        Assert.Equal(saved[2].Profile.DeviceId, Assert.Single(directory.Known).DeviceId);
        Assert.NotEqual(saved[1].DeviceFingerprint, profiles.List().Last().DeviceFingerprint);
        session.EnsureActive();
        Assert.All(directory.Body!, value => Assert.Equal(0, value));
    }

    [Fact]
    public async Task HubSignIn_CountsProfilesForOtherRelaysBeforeRequestingAnyGrants()
    {
        var profiles = new NativeCompanionProfiles(AppRoot, _vault);
        var directory = new DirectoryExchange(Linked("Studio"));
        await SignInAsync(profiles, directory);
        var file = Path.Combine(AppRoot, "companions", "profiles.v1");
        var other = File.ReadAllText(file).Replace(CompanionOrigin.Current, "https://elsewhere.invalid");
        File.WriteAllText(file, other);
        Assert.Empty(profiles.List());
        directory.Inventory = Enumerable.Range(0, RememberedHost.Capacity).Select(_ => Linked("Office")).ToArray();
        await Assert.ThrowsAsync<InvalidDataException>(() => SignInAsync(profiles, directory));
        Assert.Equal(2, directory.Reads);
        Assert.Equal(1, directory.Writes);
        Assert.Equal(other, File.ReadAllText(file));
        Assert.Single(_vault.Values);
    }

    [Fact]
    public async Task HubSignIn_RefusesChangedPinsAccountsMissingKeysAndOverCapacityBeforeGranting()
    {
        var profiles = new NativeCompanionProfiles(AppRoot, _vault);
        var home = Linked("Home");
        var directory = new DirectoryExchange(home);
        await SignInAsync(profiles, directory);
        var original = profiles.List();
        foreach (var changed in new DirectoryHost[][]
        {
            [Linked("Another account")], [home with { LinkId = Guid.NewGuid() }],
            [home with { Fingerprint = new('b', 64) }], [home with { Route = new('g', 32) }],
            [home, home], [home, Linked("Other") with { Fingerprint = home.Fingerprint }],
            [home, Linked("Other") with { Fingerprint = original[0].DeviceFingerprint }],
            [home, .. Enumerable.Range(0, RememberedHost.Capacity).Select(_ => Linked("Another"))],
        })
        {
            directory.Inventory = changed;
            await Assert.ThrowsAsync<InvalidDataException>(() => SignInAsync(profiles, directory));
        }
        Assert.Equal(1, directory.Writes);
        var reads = directory.Reads;
        directory.Inventory = [home];
        await Assert.ThrowsAsync<InvalidDataException>(() => SignInAsync(profiles, directory, []));
        _vault.Values.Clear();
        await Assert.ThrowsAsync<InvalidDataException>(() => SignInAsync(profiles, directory));
        Assert.Equal(reads, directory.Reads);
        Assert.Equal(original, profiles.List());
    }

    [Theory]
    [InlineData("substitute")]
    [InlineData("reorder")]
    [InlineData("duplicate")]
    [InlineData("storage")]
    [InlineData("forgotten")]
    public async Task HubSignIn_RejectsChangedDirectoryOrLocalStorageWithoutPublishingPartialKeys(string fault)
    {
        var profiles = new NativeCompanionProfiles(AppRoot, _vault);
        var home = Linked("Home");
        var directory = new DirectoryExchange(home);
        await SignInAsync(profiles, directory);
        var original = Assert.Single(profiles.List());
        directory.Inventory = [home, Linked("Office"), Linked("Studio")];
        directory.Reply = rows =>
        {
            switch (fault)
            {
                case "substitute": return [rows[0] with { DeviceId = Guid.NewGuid() }, .. rows.Skip(1)];
                case "reorder": return rows.Reverse().ToArray();
                case "duplicate": return [rows[0], rows[1], rows[2] with { DeviceId = rows[1].DeviceId }];
                case "storage":
                    _vault.AfterStore = () =>
                    {
                        if (_vault.Writes == 3) _vault.Values.Last().Value[0] ^= 1;
                    };
                    break;
                case "forgotten": profiles.Forget(original); break;
            }
            return rows;
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => SignInAsync(profiles, directory));
        if (fault == "forgotten")
        {
            Assert.Empty(profiles.List());
            Assert.Empty(_vault.Values);
            return;
        }
        Assert.Equal(original, Assert.Single(profiles.List()));
        Assert.Single(_vault.Values);
        await profiles.VerifySyncedAsync([original], Token);
    }

    [Fact]
    public async Task HubSignIn_ExpiredOrUncertainExchangeCannotBeRetried()
    {
        var clock = new Sunder.Core.TestSupport.ManualTimeProvider();
        var profiles = new NativeCompanionProfiles(AppRoot, _vault);
        var directory = new DirectoryExchange(Linked("Office")) { Reply = _ => throw new HttpRequestException("private-marker") };
        var client = new CompanionAccount(profiles, new(directory.SendAsync));
        Task Sync(HubChallenge challenge) => client.SyncAsync("Tablet", new('a', 64), challenge, [], Token);
        using var expired = new HubChallenge("device", clock);
        clock.Advance(HubChallenge.Lifetime);
        await Assert.ThrowsAsync<InvalidDataException>(() => Sync(expired));
        Assert.Equal(0, directory.Reads);
        using var fresh = new HubChallenge("device", clock);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Sync(fresh));
        Assert.DoesNotContain("private-marker", error.ToString());
        await Assert.ThrowsAsync<InvalidDataException>(() => Sync(fresh));
        Assert.Equal(1, directory.Reads);
        Assert.Equal(1, directory.Writes);
        Assert.Empty(profiles.List());
        Assert.Empty(_vault.Values);
    }
}
