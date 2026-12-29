using System.Security.Cryptography;
using System.Text.Json;
using Sunder.Companions;
using Sunder.Host.Contracts;
using Xunit;
using static Sunder.Host.Contracts.HostCompanionActions;

namespace Sunder.Host.Supervisor.Tests;

public sealed partial class CompanionOwnerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sunder-owner-").FullName;
    private readonly CompanionIdentityTests.Vault _vault = new();
    private readonly Guid _id = Guid.NewGuid();
    private readonly Guid _instance = Guid.NewGuid();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(20));
    private CancellationToken Token => _timeout.Token;
    private CompanionOwner Create() => new(_id, _instance, () => new(_root, _id, _vault));

    [Fact]
    public async Task Recovery_RequiresClosedAccessAndOneFreshConfirmationForBothFiles()
    {
        var clock = new CompanionAccessTests.TestClock();
        await using var owner = new CompanionOwner(_id, _instance, () => new(_root, _id, _vault), clock);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ChangeAsync(owner, PrepareRecovery));
        var original = (await ChangeAsync(owner, Provision)).Status;
        var host = owner.CaptureListener()!.Host;
        await Assert.ThrowsAsync<CompanionControlConflictException>(() => ChangeAsync(owner, PrepareRecovery));
        await ChangeAsync(owner, Close);
        var enrolled = new PairedDevice(Guid.NewGuid(), "Phone", new string('a', 64), DateTimeOffset.UtcNow);
        using (var devices = new PairedDeviceStore(_root, host)) devices.Save([enrolled]);
        _vault.Values.Clear();
        await Assert.ThrowsAsync<InvalidDataException>(() => ChangeAsync(owner, Open));
        Assert.Null(owner.CaptureListener());
        await Assert.ThrowsAsync<InvalidOperationException>(() => ChangeAsync(owner, Provision));
        var first = await PrepareAsync();
        Assert.DoesNotContain(first.RecoveryChallengeId.ToString()!, first.ToString());
        clock.AdvanceMonotonicTime();
        await Assert.ThrowsAsync<CompanionControlConflictException>(() => owner.ApplyAsync(first, Token));
        var wrong = await PrepareAsync();
        await Assert.ThrowsAsync<CompanionControlConflictException>(() =>
            owner.ApplyAsync(wrong with { RecoveryChallengeId = Guid.NewGuid() }, Token));
        await Assert.ThrowsAsync<CompanionControlConflictException>(() => owner.ApplyAsync(wrong, Token));
        var stale = await PrepareAsync();
        using (var devices = new PairedDeviceStore(_root, host)) devices.Save([enrolled with { Name = "Renamed" }]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => owner.ApplyAsync(stale, Token));
        Assert.Equal(1, _vault.Writes);
        var ready = await PrepareAsync();
        using (var canceled = new CancellationTokenSource())
        {
            _vault.AfterStore = canceled.Cancel;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => owner.ApplyAsync(ready, canceled.Token));
            _vault.AfterStore = null;
        }
        Assert.Empty(_vault.Values);
        using (var devices = new PairedDeviceStore(_root, host)) Assert.Equal("Renamed", Assert.Single(devices.Load()).Name);
        var reset = await PrepareAsync();
        var result = await owner.ApplyAsync(reset, Token);
        Assert.Null(result.Recovery);
        Assert.Null(result.Status.Identity);
        Assert.Null(owner.CaptureListener());
        await Assert.ThrowsAsync<CompanionControlConflictException>(() => owner.ApplyAsync(reset, Token));
        var reopened = (await ChangeAsync(owner, Open)).Status;
        Assert.Equal(original.HostId, reopened.HostId);
        Assert.NotEqual(host.Fingerprint, reopened.Identity!.Fingerprint);
        Assert.NotEqual(host.Route, reopened.Identity.Route);
        Assert.Empty(reopened.Devices);
        Assert.Single(_vault.Values);
        await ChangeAsync(owner, Close);
        using var old = new PairedDeviceStore(_root, host);
        Assert.Throws<InvalidDataException>(old.Load);

        async Task<HostCompanionCommand> PrepareAsync()
        {
            var reply = await ChangeAsync(owner, PrepareRecovery);
            Assert.NotNull(reply.Recovery);
            Assert.DoesNotContain(reply.Recovery.ChallengeId.ToString(), JsonSerializer.Serialize(owner.Status()));
            return new(_id, reply.Status.OwnerRevision, Recover, RecoveryChallengeId: reply.Recovery.ChallengeId);
        }
    }

    [Fact]
    public async Task Recovery_InterruptedBetweenDocumentsRejectsOldAccessAndCanBeRepeated()
    {
        var store = new CompanionIdentityStore(_root, _id, _vault);
        var before = store.Provision(Token);
        var expected = store.PrepareRecovery();
        using (var devices = new CompanionStateFile(_root, "devices"))
            PairedDeviceStore.Reset(devices, before with { Fingerprint = new string('d', 64) });
        Assert.Throws<InvalidDataException>(store.Open);
        Assert.Throws<InvalidOperationException>(() => store.Recover(expected, Token));
        Assert.Single(_vault.Values);
        store.Recover(store.PrepareRecovery(), Token);
        await using var reopened = store.Open();
        Assert.Single(_vault.Values);
        Assert.NotEqual(before.Fingerprint, reopened.Listener.Host.Fingerprint);
        Assert.Empty(reopened.Devices);
    }

    [Fact]
    public async Task OwnerActions_RequireTheCurrentDecisionAndRetireTheOldListener()
    {
        await using var owner = Create();
        var start = owner.Status();
        Assert.Equal(_id, start.HostId);
        Assert.Equal(_instance, start.SupervisorInstanceId);
        Assert.Null(start.Identity);
        Assert.Null(owner.CaptureListener());
        Assert.Empty(Directory.GetFileSystemEntries(_root));
        var provision = new HostCompanionCommand(_id, start.OwnerRevision, Provision);
        _vault.AfterStore = () => Assert.Throws<CompanionControlConflictException>(owner.Status);
        await Assert.ThrowsAsync<CompanionControlConflictException>(() =>
            owner.ApplyAsync(provision with { HostId = Guid.NewGuid() }, Token));
        Assert.Empty(_vault.Values);
        var configured = await owner.ApplyAsync(provision, Token);
        Assert.NotNull(configured.Status.Identity);
        Assert.Null(configured.InvitationLink);
        await Assert.ThrowsAsync<CompanionControlConflictException>(() => owner.ApplyAsync(provision, Token));
        Assert.Equal(1, _vault.Writes);
        var listener = Assert.IsType<CompanionListener>(owner.CaptureListener());
        var first = await ChangeAsync(owner, Invite);
        var second = await ChangeAsync(owner, Invite);
        Assert.NotEqual(first.InvitationLink, second.InvitationLink);
        Assert.DoesNotContain(second.InvitationLink!, second.ToString());
        Assert.DoesNotContain(second.InvitationLink!.Split('.')[^1], JsonSerializer.Serialize(owner.Status()));
        await Assert.ThrowsAsync<CompanionControlConflictException>(() =>
            owner.ApplyAsync(new(_id, first.Status.OwnerRevision, Cancel), Token));
        Assert.NotNull(owner.Status().InvitationExpiresAt);
        Assert.Null((await ChangeAsync(owner, Cancel)).Status.InvitationExpiresAt);
        var closed = await ChangeAsync(owner, Close);
        Assert.Null(closed.Status.Identity);
        Assert.True(listener.Lifetime.IsCancellationRequested);
        Assert.Null(owner.CaptureListener());
        var reopened = await ChangeAsync(owner, Open);
        Assert.Equal(configured.Status.Identity, reopened.Status.Identity);
        Assert.NotSame(listener, owner.CaptureListener());
        using var late = await CompanionTestLink.OpenAsync(Token);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => listener.AcceptAsync(late.Relay, Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Approval_BindsBothFingerprintsAndRevocationRetiresAnAdmittedSession(bool loseStorage)
    {
        await using var owner = Create();
        await ChangeAsync(owner, Provision);
        var listener = Assert.IsType<CompanionListener>(owner.CaptureListener());
        var invitation = await ChangeAsync(owner, Invite);
        using var link = CompanionInvitation.ParseLink(invitation.InvitationLink!);
        Assert.Equal(listener.Host, link.Host);
        var device = new CompanionKey(RandomNumberGenerator.GetBytes(32));
        using var wire = await CompanionTestLink.OpenAsync(Token);
        var accepting = listener.AcceptAsync(wire.Relay, Token);
        var pairing = CompanionPairing.PairAsync(wire.End, device, link, "Phone", (_, _) => Task.CompletedTask, Token);
        HostCompanionStatus status;
        while ((status = owner.Status()).Pending is null)
        {
            if (pairing.IsCompleted) await pairing;
            if (accepting.IsCompleted) await accepting;
            await Task.Delay(10, Token);
        }
        Assert.Equal(invitation.Status.OwnerRevision, status.OwnerRevision);
        Assert.Equal(device.Fingerprint, status.Pending.DeviceFingerprint);
        Assert.Equal(listener.Host.Fingerprint, status.Pending.HostFingerprint);
        Assert.Empty(status.Devices);
        var approve = new HostCompanionCommand(_id, status.OwnerRevision, Approve, status.Pending);
        await Assert.ThrowsAsync<CompanionControlConflictException>(() => owner.ApplyAsync(
            approve with { Approval = status.Pending with { RequestId = Guid.NewGuid() } }, Token));
        Assert.False(pairing.IsCompleted);
        var result = await owner.ApplyAsync(approve, Token);
        Assert.Null(result.Status.Pending);
        Assert.Null(result.Status.InvitationExpiresAt);
        var granted = Assert.Single(result.Status.Devices);
        await using var session = await accepting;
        var (profile, channel) = await pairing;
        using var client = channel;
        Assert.Equal(profile.DeviceId, granted.DeviceId);
        Assert.Equal(device.Fingerprint, granted.Fingerprint);
        await Assert.ThrowsAsync<CompanionControlConflictException>(() => owner.ApplyAsync(approve, Token));
        var revoke = new HostCompanionCommand(_id, result.Status.OwnerRevision, Revoke, DeviceId: granted.DeviceId);
        if (loseStorage)
        {
            File.WriteAllText(Path.Combine(_root, "companions", "devices.v1"), "{}");
            await Assert.ThrowsAsync<IOException>(() => owner.ApplyAsync(revoke, Token));
            Assert.Null(owner.CaptureListener());
            Assert.Null(owner.Status().Identity);
            Assert.True(listener.Lifetime.IsCancellationRequested);
            await Assert.ThrowsAsync<InvalidDataException>(() => ChangeAsync(owner, Open));
        }
        else
        {
            var removed = await owner.ApplyAsync(revoke, Token);
            Assert.Empty(removed.Status.Devices);
            Assert.False(listener.Lifetime.IsCancellationRequested);
            await ChangeAsync(owner, Close);
            Assert.Empty((await ChangeAsync(owner, Open)).Status.Devices);
        }
        Assert.True(session.Lifetime.IsCancellationRequested);
        Assert.Throws<UnauthorizedAccessException>(session.EnsureActive);
    }

    private Task<HostCompanionReply> ChangeAsync(CompanionOwner owner, string action)
        => owner.ApplyAsync(new(_id, owner.Status().OwnerRevision, action), Token);

    public void Dispose()
    {
        _timeout.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}
