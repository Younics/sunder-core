using System.Security.Cryptography;
using System.Net.WebSockets;
using Sunder.Companions;
using Sunder.Host.Supervisor;
using Xunit;

namespace Sunder.Host.Supervisor.Tests;

public sealed partial class CompanionAccessTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sunder-pairing-").FullName;
    private readonly Guid _hostId = Guid.NewGuid();
    private readonly CompanionKey _host = Key();
    private readonly CompanionKey _phone = Key();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(20));
    private CancellationToken Token => _timeout.Token;
    private string DeviceFile => Path.Combine(_root, "companions", "devices.v1");

    [Fact]
    public async Task Invitation_StrictLinkKeepsIdentityAndSecretInFragment()
    {
        await using var owner = Open();
        var (invite, pending) = owner.Invite();
        var link = invite.CreateLink();
        Assert.Equal(invite.Host.Address, link.Split('#')[0]);
        Assert.Equal($"{CompanionOrigin.Current}/{invite.Host.Route}", invite.Host.Address);
        Assert.DoesNotContain(_hostId.ToString("N"), invite.Host.Address, StringComparison.Ordinal);
        Assert.DoesNotContain(_host.Fingerprint, invite.Host.Address, StringComparison.Ordinal);
        Assert.DoesNotContain(link.Split('.')[^1], invite.ToString()!, StringComparison.Ordinal);
        Assert.Equal(link, CompanionInvitation.ParseLink(link).CreateLink());
        foreach (var changed in new[]
        {
            invite.Host.Address, link.Replace("https:", "http:"), link.Insert(CompanionHost.Origin.Length - 1, ".evil"),
            link.Replace("#", "?secret="), link.Replace("#", "/#"), link.Replace("#", "?tracking=1#"),
            link.Replace("pair-v1", "pair-v2"), link.Replace("pair-v1", "pair%2Dv1"), link + "#", link + "\n",
        })
        {
            Assert.NotEqual(link, changed);
            Assert.Throws<InvalidDataException>(() => CompanionInvitation.ParseLink(changed));
        }
        Assert.Throws<ArgumentException>(() => invite.CreateRequest("Phone\u202Etest"));
        owner.CancelInvitation();
        invite.Dispose();
        Assert.Throws<ObjectDisposedException>(invite.CreateLink);
        Assert.True(pending.IsCanceled);
        Assert.False(File.Exists(DeviceFile));
    }

    [Fact]
    public async Task Pairing_SingleClaimRequiresTheExactLocalApprovalAndCannotBeReplayed()
    {
        await using var owner = Open();
        var (invite, pending) = owner.Invite();
        using var wire = await CompanionTestLink.OpenAsync(Token);
        var accepting = owner.AcceptAsync(wire.Relay, Token);
        CompanionProfile? staged = null;
        using var received = CompanionInvitation.ParseLink(invite.CreateLink());
        var pairing = CompanionPairing.PairAsync(wire.End, _phone, received, "Phone", (profile, _) =>
        {
            Assert.False(pending.IsCompleted);
            Assert.Null(owner.Describe(Guid.NewGuid(), Guid.NewGuid()).Pending);
            staged = profile;
            return Task.CompletedTask;
        }, Token);
        var request = await pending.WaitAsync(Token);
        Assert.Equal(_hostId, request.HostId);
        Assert.Equal(_host.Fingerprint, request.HostFingerprint);
        Assert.Equal(_phone.Fingerprint, request.DeviceFingerprint);
        Assert.Equal("Phone", request.DeviceName);
        Assert.False(accepting.IsCompleted);
        Assert.False(pairing.IsCompleted);
        Assert.Empty(owner.Devices);
        Assert.False(File.Exists(DeviceFile));
        Assert.NotNull(staged);
        await DeniedAsync(owner, _phone, Resume(staged));
        await DeniedAsync(owner, Key(), invite.CreateRequest("Copied link"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            owner.ApproveAsync(request with { DeviceFingerprint = Key().Fingerprint }));

        var approved = await owner.ApproveAsync(request);
        await using var session = await accepting;
        var (profile, channel) = await pairing;
        using var client = channel;
        Assert.Equal(approved, session.Device);
        Assert.Equal(approved, Assert.Single(owner.Devices));
        Assert.Equal(approved.Id, profile.DeviceId);
        Assert.Equal(staged, profile);
        Assert.Equal(invite.Host, profile.Host);
        var secret = invite.CreateLink().Split('.')[^1];
        var contents = File.ReadAllBytes(DeviceFile);
        Assert.Equal(-1, contents.AsSpan().IndexOf(Convert.FromHexString(secret)));
        Assert.Equal(-1, contents.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(secret)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => owner.ApproveAsync(request));
        await DeniedAsync(owner, Key(), invite.CreateRequest("Replay"));
        await DeniedAsync(owner, Key(), Resume(profile));
        Assert.Single(owner.Devices);
    }

    [Fact]
    public async Task LostApprovalReply_RecoversOnlyWithStagedProfileAndEnrolledKey()
    {
        CompanionProfile profile;
        await using (var owner = Open())
        {
            var (invite, pending) = owner.Invite();
            using var wire = await CompanionTestLink.OpenAsync(Token);
            var accepting = owner.AcceptAsync(wire.Relay, Token);
            using var client = await RequestAsync(wire, _phone, invite.CreateRequest("Phone"));
            var proposal = await client.ReadAsync(Token, 16);
            Assert.False(pending.IsCompleted);
            profile = new CompanionProfile(invite.Host, new Guid(proposal, bigEndian: true));
            await client.WriteAsync(proposal, Token);
            var device = await owner.ApproveAsync(await pending.WaitAsync(Token));
            await using var session = await accepting;
            Assert.Equal(profile.DeviceId, device.Id);
            // Discard the final response and lose the transport before the
            // companion can promote this staged profile.
            client.Dispose();
            await Assert.ThrowsAsync<WebSocketException>(() => session.ReadAsync(Token));
            Assert.True(session.Lifetime.IsCancellationRequested);
            Assert.Throws<UnauthorizedAccessException>(session.EnsureActive);
        }

        await using var restarted = Open();
        await DeniedAsync(restarted, Key(), Resume(profile));
        using var retry = await CompanionTestLink.OpenAsync(Token);
        await using var resumed = await ResumeAsync(restarted, _phone, profile, retry);
        Assert.Equal(profile.DeviceId, Assert.Single(restarted.Devices).Id);
        Assert.Equal(profile.DeviceId, resumed.Session.Device.Id);
    }

    [Fact]
    public async Task DeviceStorageFailure_CannotExposeAnApprovableRequestOrLeaveAReusableInvitation()
    {
        await using var owner = Open();
        var (invite, pending) = owner.Invite();
        using var wire = await CompanionTestLink.OpenAsync(Token);
        var accepting = owner.AcceptAsync(wire.Relay, Token);
        await Assert.ThrowsAsync<IOException>(() => CompanionPairing.PairAsync(wire.End, _phone, invite, "Phone",
            (_, _) => Task.FromException(new IOException("Device vault unavailable.")), Token));
        await Assert.ThrowsAsync<WebSocketException>(() => accepting);
        Assert.True(pending.IsCanceled);
        Assert.Empty(owner.Devices);
        await DeniedAsync(owner, _phone, invite.CreateRequest("Phone"));
    }

    [Fact]
    public async Task Revocation_RetiresEverySessionForOnlyThatEnrollmentAndSurvivesRestart()
    {
        var laptop = Key();
        CompanionProfile phoneProfile;
        CompanionProfile laptopProfile;
        await using (var owner = Open())
        {
            phoneProfile = await EnrollAsync(owner, _phone, "Phone");
            laptopProfile = await EnrollAsync(owner, laptop, "Laptop");
        }
        await using (var owner = Open())
        {
            Assert.Equal(2, owner.Devices.Length);
            using var first = await CompanionTestLink.OpenAsync(Token);
            using var second = await CompanionTestLink.OpenAsync(Token);
            using var third = await CompanionTestLink.OpenAsync(Token);
            await using var phone = await ResumeAsync(owner, _phone, phoneProfile, first);
            await using var tab = await ResumeAsync(owner, _phone, phoneProfile, second);
            await using var other = await ResumeAsync(owner, laptop, laptopProfile, third);
            var cancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = phone.Session.Lifetime.Register(() => cancellation.TrySetResult());
            Assert.True(await owner.RevokeAsync(phoneProfile.DeviceId));
            Assert.True(cancellation.Task.IsCompletedSuccessfully);
            Assert.True(tab.Session.Lifetime.IsCancellationRequested);
            Assert.Throws<UnauthorizedAccessException>(phone.Session.EnsureActive);
            Assert.Throws<UnauthorizedAccessException>(tab.Session.EnsureActive);
            Assert.False(await owner.RevokeAsync(phoneProfile.DeviceId));
            Assert.False(other.Session.Lifetime.IsCancellationRequested);
            await other.Client.WriteAsync("still here"u8.ToArray(), Token);
            Assert.Equal("still here"u8.ToArray(), await other.Session.ReadAsync(Token));
        }
        await using var restarted = Open();
        Assert.Equal(laptopProfile.DeviceId, Assert.Single(restarted.Devices).Id);
        await DeniedAsync(restarted, _phone, Resume(phoneProfile));
        var replacement = await EnrollAsync(restarted, _phone, "Phone");
        Assert.NotEqual(phoneProfile.DeviceId, replacement.DeviceId);
        await DeniedAsync(restarted, _phone, Resume(phoneProfile));
    }

    [Fact]
    public async Task Invitations_ExpireMonotonicallyBoundAttemptsAndRejectSupersededApprovals()
    {
        var clock = new TestClock();
        await using var owner = Open(clock);
        var (invite, pending) = owner.Invite();
        var forged = new CompanionInvitation(invite.Host, RandomNumberGenerator.GetBytes(32));
        for (var i = 0; i < 5; i++) await DeniedAsync(owner, _phone, forged.CreateRequest("Phone"));
        Assert.True(pending.IsCanceled);
        await DeniedAsync(owner, _phone, invite.CreateRequest("Phone"));

        foreach (var replace in new[] { false, true })
        {
            (invite, pending) = owner.Invite();
            using var wire = await CompanionTestLink.OpenAsync(Token);
            var accepting = owner.AcceptAsync(wire.Relay, Token);
            using var client = await RequestAsync(wire, _phone, invite.CreateRequest("Phone"));
            await client.WriteAsync(await client.ReadAsync(Token, 16), Token);
            var claimed = await pending.WaitAsync(Token);
            if (replace) owner.Invite();
            else clock.AdvanceMonotonicTime();
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => owner.ApproveAsync(claimed));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => accepting);
            Assert.Empty(owner.Devices);
        }
        var next = await EnrollAsync(owner, _phone, "Phone");
        Assert.Equal(next.DeviceId, Assert.Single(owner.Devices).Id);
    }

    [Fact]
    public async Task Enrollment_BindsTheExpectedHostIdBeforeSendingAnInvitation()
    {
        await using var owner = Open();
        var (invite, pending) = owner.Invite();
        var wrong = invite.CreateLink().Replace(_hostId.ToString("N"), Guid.NewGuid().ToString("N"));
        using var wire = await CompanionTestLink.OpenAsync(Token);
        var accepting = owner.AcceptAsync(wire.Relay, Token);
        await Assert.ThrowsAsync<WebSocketException>(() =>
            CompanionPairing.PairAsync(wire.End, _phone, CompanionInvitation.ParseLink(wrong), "Phone", StageAsync, Token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => accepting);
        Assert.False(pending.IsCompleted);
        Assert.Empty(owner.Devices);
    }

    [Fact]
    public async Task DeviceStore_BindsHostAndKeyRejectsCorruptionAndIgnoresInterruptedWrites()
    {
        CompanionProfile profile;
        await using (var owner = Open())
        {
            Assert.ThrowsAny<IOException>(() => Open());
            profile = await EnrollAsync(owner, _phone, "Phone");
        }
        Assert.Throws<InvalidDataException>(() => new CompanionAccess(_root, _hostId, Key(), profile.Host.Route));
        Assert.Throws<InvalidDataException>(() => new CompanionAccess(_root, Guid.NewGuid(), _host, profile.Host.Route));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(DeviceFile));
            File.SetUnixFileMode(DeviceFile, File.GetUnixFileMode(DeviceFile) | UnixFileMode.OtherRead);
            Assert.Throws<InvalidDataException>(() => Open());
            File.SetUnixFileMode(DeviceFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        File.Copy(DeviceFile, Path.Combine(_root, "companions", ".devices.orphan.tmp"));
        await using (var reopened = Open())
        {
            Assert.True(await reopened.RevokeAsync(profile.DeviceId));
        }
        await using (var reopened = Open()) Assert.Empty(reopened.Devices);
        File.WriteAllText(DeviceFile, "{}");
        Assert.Throws<InvalidDataException>(() => Open());
        Assert.Equal("{}", File.ReadAllText(DeviceFile));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedRevocation_DisablesRemoteAccessInsteadOfContinuingWithStaleState(bool replaceFile)
    {
        await using var owner = Open();
        var profile = await EnrollAsync(owner, _phone, "Phone");
        using var wire = await CompanionTestLink.OpenAsync(Token);
        await using var current = await ResumeAsync(owner, _phone, profile, wire);
        if (replaceFile) File.WriteAllText(DeviceFile, "{}");
        else
        {
            File.Delete(DeviceFile);
            Directory.CreateDirectory(DeviceFile);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => owner.RevokeAsync(profile.DeviceId));
        Assert.True(current.Session.Lifetime.IsCancellationRequested);
        Assert.Throws<UnauthorizedAccessException>(current.Session.EnsureActive);
        Assert.Throws<ObjectDisposedException>(() => owner.Invite());
    }

    private static CompanionKey Key() => new(RandomNumberGenerator.GetBytes(32));
    private static Task StageAsync(CompanionProfile profile, CancellationToken token) => Task.CompletedTask;
    private CompanionAccess Open(TimeProvider? clock = null)
        => new(_root, _hostId, _host, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), clock);
    private static byte[] Resume(CompanionProfile profile)
        => [CompanionPairing.Resume, .. profile.DeviceId.ToByteArray(bigEndian: true)];

    private async Task<CompanionProfile> EnrollAsync(CompanionAccess owner, CompanionKey key, string name, bool manage = false)
    {
        using var wire = await CompanionTestLink.OpenAsync(Token);
        var (invite, pending) = owner.Invite();
        var accepting = owner.AcceptAsync(wire.Relay, Token);
        var pairing = CompanionPairing.PairAsync(wire.End, key, invite, name, StageAsync, Token);
        var approved = await owner.ApproveAsync(await pending.WaitAsync(Token), manage);
        await using var session = await accepting;
        var (profile, channel) = await pairing;
        channel.Dispose();
        Assert.Equal(approved.Id, profile.DeviceId);
        return profile;
    }

    private async Task<Connection> ResumeAsync(CompanionAccess owner, CompanionKey key, CompanionProfile profile, CompanionTestLink wire)
    {
        var accepting = owner.AcceptAsync(wire.Relay, Token);
        var channel = await CompanionPairing.ReconnectAsync(wire.End, key, profile, Token);
        return new Connection(channel, await accepting);
    }

    private async Task<CompanionChannel> RequestAsync(CompanionTestLink wire, CompanionKey key, byte[] request)
    {
        var client = await CompanionChannel.ConnectAsync(wire.End, key, _host.Fingerprint, Token);
        await client.WriteAsync(_hostId.ToByteArray(bigEndian: true), Token);
        Assert.Equal(_hostId.ToByteArray(bigEndian: true), await client.ReadAsync(Token));
        await client.WriteAsync(request, Token);
        return client;
    }

    private async Task DeniedAsync(CompanionAccess owner, CompanionKey key, byte[] request)
    {
        using var wire = await CompanionTestLink.OpenAsync(Token);
        var accepting = owner.AcceptAsync(wire.Relay, Token);
        using var client = await RequestAsync(wire, key, request);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => accepting);
    }

    private sealed record Connection(CompanionChannel Client, CompanionSession Session) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            Client.Dispose();
            return Session.DisposeAsync();
        }
    }

    internal sealed class TestClock : TimeProvider
    {
        private long _ticks;
        public override long GetTimestamp() => _ticks;
        public void AdvanceMonotonicTime() => _ticks += TimestampFrequency * 120;
    }

    public void Dispose()
    {
        _timeout.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}
