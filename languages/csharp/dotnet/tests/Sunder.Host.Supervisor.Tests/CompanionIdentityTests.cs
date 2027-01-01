using System.Net.WebSockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Sunder.Companions;
using Sunder.Host.Contracts;
using Sunder.Runtime.LocalState;
using Xunit;

namespace Sunder.Host.Supervisor.Tests;

public sealed partial class CompanionIdentityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sunder-identity-").FullName;
    private readonly Guid _id = Guid.NewGuid();
    private readonly Vault _vault = new();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(20));
    private CancellationToken Token => _timeout.Token;
    private string AppRoot => Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;
    private string Identity => Path.Combine(_root, "companions", "identity.v1");

    [Fact]
    public async Task Restart_ReusesThePinnedHostAndStagedDeviceWithoutPersistingSecrets()
    {
        var store = new CompanionIdentityStore(_root, _id, _vault);
        var host = store.Provision(Token);
        var profiles = new NativeCompanionProfiles(AppRoot, _vault);
        RememberedHost saved;
        await using (var access = store.Open())
        {
            var (invite, pending) = access.Invite();
            using var wire = await CompanionTestLink.OpenAsync(Token);
            var accepting = access.AcceptAsync(wire.Relay, Token);
            var pairing = profiles.PairAsync(wire.End, invite, "Office", "Laptop", Token);
            var request = await RequestAsync(pending, pairing, accepting);
            saved = Assert.Single(profiles.List());
            Assert.Equal(host, saved.Profile.Host);
            Assert.Equal("Office", saved.Name);
            Assert.Equal(request.DeviceFingerprint, saved.DeviceFingerprint);
            Assert.NotEqual(host.Fingerprint, saved.DeviceFingerprint);
            Assert.Empty(access.Devices);
            var device = await access.ApproveAsync(request, true);
            Assert.Equal(saved.Profile.DeviceId, device.Id);
            await using var session = await accepting;
            var (profile, channel) = await pairing;
            channel.Dispose();
            Assert.Equal(saved.Profile, profile);
            var documents = File.ReadAllText(Identity) + File.ReadAllText(Path.Combine(AppRoot, "companions", "profiles.v1"));
            Assert.DoesNotContain(invite.CreateLink().Split('.')[^1], documents);
            Assert.Equal(2, _vault.Values.Count);
            foreach (var seed in _vault.Values.Values)
            {
                Assert.DoesNotContain(Convert.ToBase64String(seed), documents);
                Assert.DoesNotContain(Convert.ToHexStringLower(seed), documents);
                foreach (var part in seed.Chunk(32))
                {
                    Assert.DoesNotContain(Convert.ToBase64String(part), documents);
                    Assert.DoesNotContain(Convert.ToHexStringLower(part), documents);
                    Assert.DoesNotContain(Convert.ToHexStringLower(part), invite.CreateLink());
                }
            }
            invite.Dispose();
        }

        // A process configured for a different relay cannot publish an old
        // registration, expose remembered routes or forget another enrollment.
        const string other = "https://other.invalid";
        var original = File.ReadAllText(Identity);
        var entries = Path.Combine(AppRoot, "companions", "profiles.v1");
        var remembered = File.ReadAllText(entries);
        Assert.Contains(CompanionOrigin.Current, original);
        Assert.Contains(CompanionOrigin.Current, remembered);
        File.WriteAllText(Identity, original.Replace(CompanionOrigin.Current, other));
        File.WriteAllText(entries, remembered.Replace(CompanionOrigin.Current, other));
        Assert.Throws<InvalidDataException>(() => store.Open());
        Assert.Empty(profiles.List());
        Assert.Throws<InvalidDataException>(() => profiles.Forget(saved));
        Assert.NotEqual(CompanionKeyVault.Account(host, null, host.Fingerprint),
            CompanionKeyVault.Account(host, null, host.Fingerprint, other));
        File.WriteAllText(Identity, original);
        File.WriteAllText(entries, remembered);
        await using var reopened = new CompanionIdentityStore(_root, _id, _vault).Open();
        profiles = new NativeCompanionProfiles(AppRoot, _vault);
        Assert.Equal(saved, Assert.Single(profiles.List()));
        var updated = await profiles.ChangeRouteAsync(saved, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), Token);
        Assert.Equal(saved.Profile.Host.Fingerprint, updated.Profile.Host.Fingerprint);
        Assert.Throws<InvalidDataException>(() => profiles.Forget(saved));
        using var second = await CompanionTestLink.OpenAsync(Token);
        var reconnect = reopened.AcceptAsync(second.Relay, Token);
        using var client = await profiles.ReconnectAsync(second.End, updated, Token);
        await using var resumed = await reconnect;
        Assert.Equal(saved.Profile.DeviceId, resumed.Device.Id);
        Assert.True(resumed.Device.ManagePackages);
        Assert.Equal(host.Fingerprint, client.PeerFingerprint);
        profiles.Forget(updated);
        Assert.Empty(profiles.List());
        Assert.Single(reopened.Devices);
        Assert.Single(_vault.Values);
        Assert.True(await reopened.RevokeAsync(resumed.Device.Id));
        Assert.True(resumed.Lifetime.IsCancellationRequested);
    }

    [Fact]
    public async Task MissingOrSubstitutedHostKey_NeverTriggersReplacement()
    {
        var store = new CompanionIdentityStore(_root, _id, _vault);
        Assert.Throws<InvalidDataException>(() => store.Open());
        Assert.Empty(_vault.Values);
        var host = store.Provision(Token);
        var original = File.ReadAllBytes(Identity);
        Assert.Throws<InvalidOperationException>(() => store.Provision(Token));
        Assert.Throws<InvalidDataException>(() => new CompanionIdentityStore(_root, Guid.NewGuid(), _vault).Open());
        var (account, seed) = Assert.Single(_vault.Values);
        _vault.Values.Clear();
        Assert.Throws<InvalidDataException>(() => store.Open());
        _vault.Values[account] = RandomNumberGenerator.GetBytes(32);
        Assert.Throws<InvalidDataException>(() => store.Open());
        Assert.Equal(64, seed.Length);
        Assert.Equal(host.Route, CompanionRelayProtocol.Route(seed.AsSpan(32)));
        _vault.Values[account] = seed.ToArray();
        _vault.Values[account][^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => store.Open());
        _vault.Values[account] = seed.ToArray();
        _vault.Values[account][0] ^= 1;
        Assert.Throws<InvalidDataException>(() => store.Open());
        Assert.Equal(original, File.ReadAllBytes(Identity));
        _vault.Values[account] = seed;
        await using (var restored = store.Open())
        {
            var (invite, _) = restored.Invite();
            using (invite) Assert.Equal(host, invite.Host);
        }
        File.WriteAllText(Identity, "{}");
        Assert.Throws<InvalidDataException>(() => store.Open());
        Assert.Throws<InvalidOperationException>(() => store.Provision(Token));
        Assert.Equal("{}", File.ReadAllText(Identity));
        Assert.Equal(1, _vault.Writes);
    }

    [Fact]
    public async Task MultipleHosts_HaveIndependentDeviceKeysAndRequireExplicitSelection()
    {
        var profiles = new NativeCompanionProfiles(AppRoot, _vault);
        var secondRoot = Directory.CreateDirectory(Path.Combine(_root, "second")).FullName;
        var second = new CompanionIdentityStore(secondRoot, Guid.NewGuid(), _vault);
        var first = new CompanionIdentityStore(_root, _id, _vault);
        foreach (var store in new[] { first, second })
        {
            store.Provision(Token);
            await using var host = store.Open();
            using var wire = await CompanionTestLink.OpenAsync(Token);
            var (invite, request) = host.Invite();
            var accepting = host.AcceptAsync(wire.Relay, Token);
            var pairing = profiles.PairAsync(wire.End, invite, "Home", "Laptop", Token);
            await host.ApproveAsync(await RequestAsync(request, pairing, accepting));
            await using var session = await accepting;
            (await pairing).Channel.Dispose();
            invite.Dispose();
        }
        var saved = profiles.List();
        Assert.Equal(2, saved.Length);
        Assert.NotEqual(saved[0].DeviceFingerprint, saved[1].DeviceFingerprint);
        var entry = saved[0];
        _vault.Values.Remove(CompanionKeyVault.Account(entry.Profile.Host, entry.Profile.DeviceId, entry.DeviceFingerprint));
        using var failed = await CompanionTestLink.OpenAsync(Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => profiles.ReconnectAsync(failed.End, entry, Token));
        Assert.Equal(saved, profiles.List());
        await using var other = second.Open();
        using var next = await CompanionTestLink.OpenAsync(Token);
        var acceptingOther = other.AcceptAsync(next.Relay, Token);
        using var client = await profiles.ReconnectAsync(next.End, saved[1], Token);
        await using var connected = await acceptingOther;
        Assert.Equal(saved[1].Profile.DeviceId, connected.Device.Id);
        var (duplicate, _) = other.Invite();
        using var attempt = await CompanionTestLink.OpenAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => profiles.PairAsync(attempt.End, duplicate, "Home", "Desktop", Token));
        duplicate.Dispose();
        Assert.Equal(4, _vault.Writes);
        File.Delete(Identity);
        Assert.Throws<InvalidOperationException>(() => first.Provision(Token));
        Assert.False(File.Exists(Identity));
    }

    [Fact]
    public async Task FailedDeviceKeyReadback_NeverExposesApprovalAndCleansUpTheNewKey()
    {
        var store = new CompanionIdentityStore(_root, _id, _vault);
        store.Provision(Token);
        await using var owner = store.Open();
        var deviceVault = new Vault { Corrupt = true };
        var profiles = new NativeCompanionProfiles(AppRoot, deviceVault);
        using var wire = await CompanionTestLink.OpenAsync(Token);
        var (invite, pending) = owner.Invite();
        var accepting = owner.AcceptAsync(wire.Relay, Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => profiles.PairAsync(wire.End, invite, "Home", "Phone", Token));
        await Assert.ThrowsAsync<WebSocketException>(() => accepting);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Token));
        Assert.True(pending.IsCanceled);
        Assert.Empty(deviceVault.Values);
        Assert.Empty(profiles.List());
        Assert.Empty(owner.Devices);
        invite.Dispose();
    }

    [Fact]
    public async Task CancelledPairingClosesTheWireButDrainsAnOutstandingVaultPromptBeforeReturning()
    {
        var store = new CompanionIdentityStore(_root, _id, _vault);
        store.Provision(Token);
        await using var host = store.Open();
        using var wire = await CompanionTestLink.OpenAsync(Token);
        var (invite, pending) = host.Invite();
        using var lifetime = invite;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var vault = new Vault { AfterStore = () => { entered.TrySetResult(); release.Wait(Token); } };
        var profiles = new NativeCompanionProfiles(AppRoot, vault);
        var accepting = host.AcceptAsync(wire.Relay, Token);
        var staged = false;
        var pairing = profiles.PairAsync(wire.End, invite, "Office", "Tablet", _ => staged = true, stop.Token);
        Task<RememberedHost[]> reading;
        try
        {
            await entered.Task.WaitAsync(Token);
            await stop.CancelAsync();
            await Assert.ThrowsAsync<WebSocketException>(() => accepting.WaitAsync(Token));
            Assert.False(pairing.IsCompleted);
            reading = profiles.ListAsync(Token);
            Assert.False(reading.IsCompleted);
        }
        finally { release.Set(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pairing.WaitAsync(Token));
        Assert.Empty(await reading);
        Assert.Empty(vault.Values);
        Assert.False(staged);
        Assert.True(pending.IsCanceled);
        Assert.Empty(host.Devices);
    }

    [Fact]
    public void Provision_SerializesWritersAndDiscardsUncommittedKeys()
    {
        var store = new CompanionIdentityStore(_root, _id, _vault);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        _vault.AfterStore = () =>
        {
            Assert.ThrowsAny<IOException>(() => store.Provision(Token));
            cancel.Cancel();
        };
        Assert.Throws<OperationCanceledException>(() => store.Provision(cancel.Token));
        Assert.Empty(_vault.Values);
        Assert.False(File.Exists(Identity));

        _vault.AfterStore = () => Directory.CreateDirectory(Identity);
        Assert.Throws<InvalidDataException>(() => store.Provision(Token));
        Assert.Empty(_vault.Values);
        Assert.True(Directory.Exists(Identity));
        Directory.Delete(Identity);

        _vault.AfterStore = null;
        store.Provision(Token);
        Assert.Single(_vault.Values);
        Assert.Equal(3, _vault.Writes);
    }

    [Fact]
    public async Task ForgetDuringApproval_RejectsLateAdmissionAndLeavesRevocationToTheOwner()
    {
        var store = new CompanionIdentityStore(_root, _id, _vault);
        store.Provision(Token);
        await using var host = store.Open();
        var profiles = new NativeCompanionProfiles(AppRoot, _vault);
        using var wire = await CompanionTestLink.OpenAsync(Token);
        var (invite, pending) = host.Invite();
        using var lifetime = invite;
        var accepting = host.AcceptAsync(wire.Relay, Token);
        var pairing = profiles.PairAsync(wire.End, invite, "Office", "Tablet", Token);
        var request = await RequestAsync(pending, pairing, accepting);
        var selected = Assert.Single(profiles.List());
        profiles.Forget(selected);
        var approval = await host.ApproveAsync(request);
        await using var session = await accepting;
        await Assert.ThrowsAsync<InvalidDataException>(() => pairing);
        Assert.Empty(profiles.List());
        Assert.Single(_vault.Values);
        Assert.Equal(selected.Profile.DeviceId, approval.Id);
        Assert.True(await host.RevokeAsync(approval.Id));
        Assert.True(session.Lifetime.IsCancellationRequested);
    }

    [WindowsFact]
    public async Task WindowsVault_BindsTheEnrollmentAndRejectsSharedIdentityFiles()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var vault = CompanionKeyVault.Native();
        var store = new CompanionIdentityStore(_root, _id, vault);
        var host = store.Provision(Token);
        await using (var reopened = store.Open()) Assert.Equal(host, reopened.Listener.Host);
        var seed = RandomNumberGenerator.GetBytes(32);
        var pin = new CompanionKey(seed).Fingerprint;
        var id = Guid.NewGuid();
        var account = CompanionKeyVault.Account(host, id, pin);
        var wrong = CompanionKeyVault.Account(host, Guid.NewGuid(), pin);
        Assert.NotEqual(wrong, account);
        var envelope = vault.Store(account, seed);
        Assert.Equal(pin, CompanionKeyVault.Open(vault, account, envelope, pin).Fingerprint);
        Assert.NotEmpty(envelope);
        Assert.Equal(-1, envelope.AsSpan().IndexOf(seed));
        Assert.ThrowsAny<CryptographicException>(() => vault.Load(wrong, envelope));
        envelope[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => vault.Load(account, envelope));

        var file = new FileInfo(Identity);
        var acl = file.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.Read, AccessControlType.Allow));
        file.SetAccessControl(acl);
        Assert.Throws<InvalidDataException>(store.Open);
        Assert.Throws<InvalidDataException>(store.PrepareRecovery);
    }

    [Fact]
    public void Vault_BindsAnEnvelopeToItsExactEnrollment()
    {
        var host = new CompanionIdentityStore(_root, _id, _vault).Provision(Token);
        var seed = RandomNumberGenerator.GetBytes(32);
        var pin = new CompanionKey(seed).Fingerprint;
        var account = CompanionKeyVault.Account(host, Guid.NewGuid(), pin);
        var wrong = CompanionKeyVault.Account(host, Guid.NewGuid(), pin);
        var envelope = _vault.Store(account, seed);
        Assert.Empty(envelope);
        Assert.Equal(pin, CompanionKeyVault.Open(_vault, account, envelope, pin).Fingerprint);
        Assert.Throws<InvalidDataException>(() => _vault.Load(wrong, envelope));
    }

    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    public void SecretService_ReceivesTheKeyOnlyOnStdinAndRedactsErrors(int size)
    {
        var seed = RandomNumberGenerator.GetBytes(size);
        const string canary = "credential-diagnostic-canary";
        string? value = null;
        var vault = new LinuxCompanionVault((tool, arguments, input, deadline) =>
        {
            Assert.Equal("/usr/bin/secret-tool", tool);
            Assert.DoesNotContain(Convert.ToBase64String(seed), string.Join(' ', arguments));
            Assert.Equal(TimeSpan.FromSeconds(5), deadline);
            if (arguments[0] == "store") value = input;
            else Assert.Null(input);
            if (arguments[0] == "clear") value = null;
            return arguments[0] == "lookup" && value is null
                ? new CapturedProcessResult(1, canary, canary, false, false)
                : new CapturedProcessResult(0, value ?? "", "", false, false);
        });
        var account = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var envelope = vault.Store(account, seed);
        Assert.Empty(envelope);
        Assert.Equal(seed, vault.Load(account, envelope));
        vault.Delete(account);
        var error = Assert.Throws<IOException>(() => vault.Load(account, envelope));
        Assert.DoesNotContain(canary, error.ToString());
    }

    private async Task<HostCompanionClaim> RequestAsync(Task<HostCompanionClaim> pending, Task pairing, Task accepting)
    {
        await Task.WhenAny(pending, pairing, accepting).WaitAsync(Token);
        if (!pending.IsCompletedSuccessfully)
        {
            await pairing.WaitAsync(Token);
            await accepting.WaitAsync(Token);
        }
        return await pending.WaitAsync(Token);
    }

    internal sealed class Vault : ICompanionKeyVault
    {
        internal Dictionary<string, byte[]> Values { get; } = new();
        internal int Writes { get; private set; }
        internal bool Corrupt { get; init; }
        internal Action? AfterStore { get; set; }

        public byte[] Store(string account, byte[] seed)
        {
            Values.Add(account, seed.ToArray());
            Writes++;
            AfterStore?.Invoke();
            return [];
        }

        public byte[] Load(string account, byte[] envelope)
        {
            Assert.Empty(envelope);
            if (!Values.TryGetValue(account, out var seed)) throw CompanionKeyVault.Invalid();
            return Corrupt ? new byte[32] : seed.ToArray();
        }

        public void Delete(string account) => Values.Remove(account);
    }

    public void Dispose()
    {
        _timeout.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}

internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Requires Windows DPAPI and ACLs.";
    }
}
