using System.Security.Cryptography;
using System.Text.Json;
using Sunder.Companions;
using Sunder.Host.Contracts;
using Sunder.Host.Supervisor;
using Xunit;

namespace Sunder.Host.Supervisor.Tests;

public sealed partial class CompanionAccessTests
{
    internal static HostCompanionLink Approval() => new("Studio", CompanionOrigin.Current, new('c', 64), new('b', 64), "abcd12340000");
    private static byte[] SyncRequest(CompanionProfile profile) =>
        [CompanionPairing.Synced, .. profile.DeviceId.ToByteArray(true), .. profile.LinkId!.Value.ToByteArray(true)];

    [Fact]
    public async Task HubLink_OnlyTheExactLocalOwnerCanSubmitTheSingleUseApproval()
    {
        var link = Approval();
        var command = new HostCompanionCommand(_hostId, Guid.NewGuid(), HostCompanionActions.LinkHub) { HubLink = link };
        Assert.True(CompanionOwner.Valid(command));
        Assert.False(CompanionOwner.Valid(command with { ManagePackages = true }));
        Assert.False(CompanionOwner.Valid(command with { DeviceId = Guid.NewGuid() }));
        Assert.False(CompanionOwner.Valid(command with { Action = HostCompanionActions.Invite }));
        Assert.False(CompanionOwner.Valid(command with { HubLink = null }));
        Assert.False(CompanionOwner.Valid(command with { HubLink = link with { Origin = "https://other.invalid" } }));
        Assert.DoesNotContain(link.Approval, command.ToString());
        Assert.DoesNotContain(link.Verifier, link.ToString());
        var hub = new DirectoryStub();
        await using var owner = OpenSynced(hub);
        await owner.LinkAsync(link, Token);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => owner.LinkAsync(link, Token));
        var status = owner.Describe(Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal("Studio", status.HubName);
        Assert.DoesNotContain(hub.Credential, JsonSerializer.Serialize(status));
        Assert.DoesNotContain(hub.Credential, File.ReadAllText(DeviceFile));
        Assert.Equal(Convert.FromHexString(hub.Credential), Assert.Single(hub.Vault.Values).Value);
    }

    [Fact]
    public async Task SyncedAdmission_IsPinnedAndNeverFallsBackToGuestAfterRevocationOrRestart()
    {
        var hub = new DirectoryStub();
        CompanionProfile profile;
        var guest = Key();
        CompanionProfile local;
        await using (var owner = OpenSynced(hub))
        {
            local = await EnrollAsync(owner, guest, "Phone", manage: true);
            profile = new(owner.Listener.Host, Guid.NewGuid()) { LinkId = hub.Link };
            hub.Devices.Add(profile.DeviceId, _phone.Fingerprint);
            await DeniedAsync(owner, _phone, SyncRequest(profile));
            await owner.LinkAsync(Approval(), Token);
            await DeniedAsync(owner, _phone, SyncRequest(profile with { LinkId = Guid.NewGuid() }));
            await DeniedAsync(owner, guest, SyncRequest(local with { LinkId = hub.Link }));
            Assert.Equal(0, hub.Checks);
            await DeniedAsync(owner, Key(), SyncRequest(profile));
            using var first = await CompanionTestLink.OpenAsync(Token);
            await using var sync = await ResumeAsync(owner, _phone, profile, first);
            Assert.True(sync.Session.Device.Synced);
            Assert.False(sync.Session.Device.ManagePackages);
            await DeniedAsync(owner, _phone, Resume(profile));
        }
        await using (var owner = OpenSynced(hub))
        {
            using var first = await CompanionTestLink.OpenAsync(Token);
            using var second = await CompanionTestLink.OpenAsync(Token);
            await using var sync = await ResumeAsync(owner, _phone, profile, first);
            await using var paired = await ResumeAsync(owner, guest, local, second);
            hub.Devices.Clear();
            await DeniedAsync(owner, _phone, SyncRequest(profile));
            Assert.True(await owner.RevokeAsync(profile.DeviceId));
            Assert.True(sync.Session.Lifetime.IsCancellationRequested);
            paired.Session.EnsureActive();
        }
        hub.Devices.Add(profile.DeviceId, _phone.Fingerprint);
        var checks = hub.Checks;
        await using var reopened = OpenSynced(hub);
        await DeniedAsync(reopened, _phone, SyncRequest(profile));
        Assert.Equal(checks, hub.Checks);
        Assert.Equal(local.DeviceId, Assert.Single(reopened.Devices).Id);
    }

    [Fact]
    public async Task WorkerSettingPermissionsAreCanonicalPersistedAndRetireOnlyTheEditedDevice()
    {
        var grants = string.Join(' ', Enumerable.Range(1, 32).Select(n => n.ToString("x64")));
        var command = new HostCompanionCommand(_hostId, Guid.NewGuid(), HostCompanionActions.SetWorkerSettings,
            DeviceId: Guid.NewGuid()) { WorkerSettings = grants };
        Assert.True(CompanionOwner.Valid(command));
        Assert.True(CompanionOwner.Valid(command with { WorkerSettings = "" }));
        Assert.False(CompanionOwner.Valid(command with { DeviceId = null }));
        Assert.False(CompanionOwner.Valid(command with { ManageStacks = true }));
        Assert.False(CompanionOwner.Valid(command with { ManagePackages = true }));
        Assert.False(CompanionOwner.Valid(command with { Action = HostCompanionActions.Revoke }));
        foreach (var bad in new[] { null, "*", grants.ToUpperInvariant(), grants + " ", grants + " " + new string('f', 64),
                     string.Join(' ', grants.Split(' ').Reverse()), grants[..64] + " " + grants[..64] })
            Assert.False(CompanionOwner.Valid(command with { WorkerSettings = bad }));

        CompanionProfile guest;
        await using (var owner = Open())
        {
            guest = await EnrollAsync(owner, _phone, "Phone");
            var key = Key();
            var second = await EnrollAsync(owner, key, "Tablet");
            using var wire = await CompanionTestLink.OpenAsync(Token);
            using var other = await CompanionTestLink.OpenAsync(Token);
            await using var session = await ResumeAsync(owner, _phone, guest, wire);
            await using var tablet = await ResumeAsync(owner, key, second, other);
            Assert.Null(session.Session.Device.WorkerSettings);
            Assert.True(await owner.SetWorkerSettingsAsync(guest.DeviceId, grants));
            Assert.False(await owner.SetWorkerSettingsAsync(guest.DeviceId, grants));
            Assert.Throws<UnauthorizedAccessException>(session.Session.EnsureActive);
            tablet.Session.EnsureActive();
            Assert.Null(tablet.Session.Device.WorkerSettings);
        }
        await using var reopened = Open();
        using var retry = await CompanionTestLink.OpenAsync(Token);
        await using var granted = await ResumeAsync(reopened, _phone, guest, retry);
        Assert.Equal(grants, granted.Session.Device.WorkerSettings);
        Assert.False(granted.Session.Device.ManagePackages || granted.Session.Device.ManageStacks);
        Assert.True(await reopened.SetWorkerSettingsAsync(guest.DeviceId, ""));
        Assert.Throws<UnauthorizedAccessException>(granted.Session.EnsureActive);
        Assert.All(reopened.Devices, device => Assert.Null(device.WorkerSettings));
    }

    [Fact]
    public async Task SyncedPackagePermissionsRequireALocalDecisionAndReauthentication()
    {
        var hub = new DirectoryStub();
        var guestKey = Key();
        CompanionProfile profile;
        await using (var owner = OpenSynced(hub))
        {
            await owner.LinkAsync(Approval(), Token);
            var guest = await EnrollAsync(owner, guestKey, "Phone");
            profile = new(owner.Listener.Host, Guid.NewGuid()) { LinkId = hub.Link };
            var update = new HostCompanionCommand(_hostId, Guid.NewGuid(), HostCompanionActions.SetPackageManagement,
                DeviceId: profile.DeviceId, ManagePackages: true);
            Assert.True(CompanionOwner.Valid(update));
            Assert.True(CompanionOwner.Valid(update with { ManagePackages = false }));
            Assert.False(CompanionOwner.Valid(update with { DeviceId = null }));
            Assert.False(CompanionOwner.Valid(update with { HubLink = Approval() }));
            Assert.False(CompanionOwner.Valid(update with { ManageStacks = true }));
            Assert.False(CompanionOwner.Valid(update with { Action = HostCompanionActions.SetStackManagement }));
            Assert.True(CompanionOwner.Valid(update with
                { Action = HostCompanionActions.SetStackManagement, ManagePackages = false, ManageStacks = true }));
            Assert.False(await owner.SetPackageManagementAsync(profile.DeviceId, true));
            hub.Devices.Add(profile.DeviceId, _phone.Fingerprint);
            using var first = await CompanionTestLink.OpenAsync(Token);
            using var second = await CompanionTestLink.OpenAsync(Token);
            await using var sync = await ResumeAsync(owner, _phone, profile, first);
            await using var other = await ResumeAsync(owner, guestKey, guest, second);
            Assert.False(sync.Session.Device.ManagePackages);
            Assert.True(await owner.SetPackageManagementAsync(profile.DeviceId, true));
            Assert.True(sync.Session.Lifetime.IsCancellationRequested);
            Assert.False(await owner.SetPackageManagementAsync(profile.DeviceId, true));
            other.Session.EnsureActive();
            Assert.False(other.Session.Device.ManagePackages);
            Assert.False(owner.Devices.Single(d => d.Id == profile.DeviceId).ManageStacks);
            Assert.True(await owner.SetStackManagementAsync(profile.DeviceId, true));
            Assert.False(await owner.SetStackManagementAsync(profile.DeviceId, true));
            other.Session.EnsureActive();
            Assert.False(other.Session.Device.ManageStacks);
        }
        await using var reopened = OpenSynced(hub);
        using var wire = await CompanionTestLink.OpenAsync(Token);
        await using var granted = await ResumeAsync(reopened, _phone, profile, wire);
        Assert.True(granted.Session.Device.ManagePackages);
        Assert.True(granted.Session.Device.ManageStacks);
        Assert.True(await reopened.SetPackageManagementAsync(profile.DeviceId, false));
        Assert.Throws<UnauthorizedAccessException>(granted.Session.EnsureActive);
        using var retry = await CompanionTestLink.OpenAsync(Token);
        await using var limited = await ResumeAsync(reopened, _phone, profile, retry);
        Assert.False(limited.Session.Device.ManagePackages);
        Assert.True(limited.Session.Device.Synced);
        Assert.True(limited.Session.Device.ManageStacks);
        Assert.True(await reopened.SetStackManagementAsync(profile.DeviceId, false));
        Assert.Throws<UnauthorizedAccessException>(limited.Session.EnsureActive);
    }

    [Fact]
    public async Task HubLease_RenewsBeforeExpiryAndDisconnectsWhenHubRevokesTheDevice()
    {
        var clock = new Sunder.Core.TestSupport.ManualTimeProvider(DateTimeOffset.UtcNow);
        var hub = new DirectoryStub { Clock = clock };
        await using var owner = OpenSynced(hub, clock);
        await owner.LinkAsync(Approval(), Token);
        var profile = new CompanionProfile(owner.Listener.Host, Guid.NewGuid()) { LinkId = hub.Link };
        hub.Devices.Add(profile.DeviceId, _phone.Fingerprint);
        using var wire = await CompanionTestLink.OpenAsync(Token);
        await using var sync = await ResumeAsync(owner, _phone, profile, wire);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watch = sync.Session.Lifetime.Register(() => ended.TrySetResult());
        clock.Advance(TimeSpan.FromSeconds(46));
        await hub.Renewed.Task.WaitAsync(Token);
        while (clock.PendingTimerCount == 0) await Task.Delay(1, Token);
        clock.Advance(TimeSpan.FromSeconds(20));
        sync.Session.EnsureActive();
        Assert.Equal(2, hub.Checks);
        hub.Devices.Clear();
        clock.Advance(TimeSpan.FromSeconds(26));
        await ended.Task.WaitAsync(Token);
        Assert.Equal(3, hub.Checks);
        Assert.Throws<UnauthorizedAccessException>(sync.Session.EnsureActive);
        Assert.Equal(0, clock.PendingTimerCount);
    }

    [Fact]
    public async Task HubLease_ExpiryAndUnlinkRetireOnlySyncedSessionsAndFenceLateAdmissions()
    {
        var clock = new TestClock();
        var hub = new DirectoryStub();
        await using var owner = OpenSynced(hub, clock);
        await owner.LinkAsync(Approval(), Token);
        var profile = new CompanionProfile(owner.Listener.Host, Guid.NewGuid()) { LinkId = hub.Link };
        hub.Devices.Add(profile.DeviceId, _phone.Fingerprint);
        var key = Key();
        var local = await EnrollAsync(owner, key, "Laptop");
        using var first = await CompanionTestLink.OpenAsync(Token);
        using var second = await CompanionTestLink.OpenAsync(Token);
        await using var sync = await ResumeAsync(owner, _phone, profile, first);
        await using var guest = await ResumeAsync(owner, key, local, second);
        clock.AdvanceMonotonicTime();
        Assert.Throws<UnauthorizedAccessException>(sync.Session.EnsureActive);
        guest.Session.EnsureActive();
        hub.Hold = true;
        var pending = DeniedAsync(owner, _phone, SyncRequest(profile));
        await hub.Checking.Task.WaitAsync(Token);
        await owner.UnlinkAsync();
        hub.Release.SetResult();
        await pending;
        Assert.True(sync.Session.Lifetime.IsCancellationRequested);
        guest.Session.EnsureActive();
        Assert.Single(owner.Devices);
        Assert.Empty(hub.Vault.Values);
    }

    private CompanionAccess OpenSynced(DirectoryStub hub, TimeProvider? clock = null)
        => new(_root, _hostId, _host, new('a', 32), clock, vault: hub.Vault, hub: new CompanionHub(hub.SendAsync));

    internal sealed class DirectoryStub
    {
        internal readonly CompanionIdentityTests.Vault Vault = new();
        internal readonly Guid Link = Guid.NewGuid();
        internal readonly string Credential = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        internal readonly Dictionary<Guid, string> Devices = [];
        internal readonly TaskCompletionSource Checking = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Renewed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TimeProvider Clock = TimeProvider.System;
        internal int Checks;
        internal bool Hold;

        internal async Task<byte[]> SendAsync(Uri url, byte[] bytes, CancellationToken token)
        {
            Assert.Equal(CompanionHub.Origin, url.GetLeftPart(UriPartial.Authority));
            Assert.Empty(url.Query);
            using var document = JsonDocument.Parse(bytes);
            var input = document.RootElement;
            Assert.Equal(CompanionOrigin.Current, input.GetProperty("origin").GetString());
            var hostId = input.GetProperty("hostId").GetGuid();
            if (url.AbsolutePath == "/api/v1/remote/link")
            {
                Assert.Equal(Approval().Verifier, input.GetProperty("verifier").GetString());
                Assert.Equal(Approval().Account, input.GetProperty("account").GetString());
                return JsonSerializer.SerializeToUtf8Bytes(new { hostId, linkId = Link, credential = Credential });
            }
            Assert.Equal("/api/v1/remote/check", url.AbsolutePath);
            Assert.Equal(Credential, input.GetProperty("credential").GetString());
            Assert.False(input.TryGetProperty("approval", out _));
            Checks++;
            var deviceId = input.GetProperty("deviceId").GetGuid();
            if (!Devices.TryGetValue(deviceId, out var deviceFingerprint)
                || input.GetProperty("deviceFingerprint").GetString() != deviceFingerprint) throw new UnauthorizedAccessException();
            if (Hold)
            {
                Checking.TrySetResult();
                await Release.Task.WaitAsync(token);
            }
            if (Checks == 2) Renewed.TrySetResult();
            return JsonSerializer.SerializeToUtf8Bytes(new { hostId, deviceId, deviceFingerprint, name = "Phone",
                expires = Clock.GetUtcNow().AddSeconds(60).ToUnixTimeSeconds() });
        }
    }
}
