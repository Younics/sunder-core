using System.Net;
using System.Net.Http.Json;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Sunder.App.Services;
using Sunder.App.Tests.TestSupport;
using Sunder.App.ViewModels;
using Sunder.App.Views;
using Sunder.Companions;
using Sunder.Host.Contracts;
using Sunder.Runtime.LocalState;
using Xunit;
using static Sunder.Host.Contracts.HostCompanionActions;

namespace Sunder.App.Tests;

[Collection(HeadlessAppCollection.Name)]
public sealed class CompanionAccessViewModelTests
{
    [Fact]
    public Task Pairing_RequiresAComparisonForTheCurrentClaimAndRevokesTheChosenDevice()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var host = new Host();
            await using var model = host.Connect();
            var dialog = new CompanionAccessWindow { DataContext = model };
            dialog.Show();
            try
            {
                await model.RefreshAsync();
                await ManagementWindowAssert.CheckLayoutsAsync(dialog, () =>
                {
                    Assert.True(model.ShowSetup);
                    Assert.True(model.RelayMatches);
                    Assert.False(Button("Open access").IsEffectivelyEnabled);
                    Assert.False(Button("Set up remote access").IsEffectivelyEnabled);
                }, "off");
                await model.ApplyAsync(Provision);
                Assert.Empty(host.Commands);
                model.Confirmed = true;
                await model.ApplyAsync(Provision);
                await model.ApplyAsync(Invite);
                Assert.Equal(Provision, Assert.Single(host.Commands).Action);
                Assert.True(model.WaitingForRelay);
                host.Status = host.Status with { RelayReady = true };
                await model.TickAsync();
                await model.ApplyAsync(Invite);
                await model.CopyAsync(_ => throw new InvalidOperationException("private error"));
                Assert.True(model.HasCode);
                Assert.DoesNotContain("private error", model.Notice);
                string? copied = null;
                await model.CopyAsync(link => { copied = link; return Task.CompletedTask; });
                Assert.Equal(host.Link, copied);
                Assert.DoesNotContain(copied!, model.Notice, StringComparison.Ordinal);
                await ManagementWindowAssert.CheckLayoutsAsync(dialog, () =>
                {
                    var code = Assert.Single(dialog.GetVisualDescendants().OfType<Image>(),
                        i => i.IsEffectivelyVisible && i.Source == model.Code);
                    Assert.NotNull(code.Source);
                    Assert.Equal(code.Bounds.Width, code.Bounds.Height);
                    Assert.True(code.Bounds.Width >= 180);
                }, "qr");

                host.Claim();
                await model.TickAsync();
                Assert.True(model.HasClaim);
                Assert.Null(model.Code);
                Assert.Empty(model.Notice);
                await model.CopyAsync(_ => throw new InvalidOperationException());
                Assert.True(model.HasClaim);
                model.Confirmed = true;
                model.ManagePackages = true;
                host.Claim();
                await model.TickAsync();
                Assert.False(model.Confirmed);
                Assert.False(model.ManagePackages);
                await model.ApplyAsync(Approve);
                Assert.Equal(2, host.Commands.Count);
                var request = host.Status.Pending;
                await ManagementWindowAssert.CheckLayoutsAsync(dialog, () =>
                {
                    Assert.False(Button("Approve device").IsEffectivelyEnabled);
                    Assert.Equal(request!.DeviceFingerprint, model.DeviceKey.Replace(" ", ""));
                    Assert.Equal(request.HostFingerprint, model.HostKey.Replace(" ", ""));
                }, "verify");
                var checks = dialog.GetVisualDescendants().OfType<CheckBox>().Where(c => c.IsEffectivelyVisible).ToArray();
                var check = checks.Single(c => c.Content is string);
                checks.Single(c => c != check).IsChecked = true;
                Assert.True(model.ManagePackages);
                check.IsChecked = true;
                Assert.True(model.Confirmed);
                await model.ApplyAsync(Approve);
                Assert.Equal(request, host.Commands.Last().Approval);
                var paired = Assert.Single(model.Devices);
                Assert.True(paired.Device.ManagePackages);
                await ManagementWindowAssert.CheckLayoutsAsync(dialog, () => Assert.True(Button("Revoke…").IsEffectivelyEnabled), "paired");
                ManagementWindowAssert.Click(dialog, Button("Revoke…"));
                Assert.Equal(paired, model.Removing);
                Assert.Equal(3, host.Commands.Count);
                await model.ApplyAsync(Revoke);
                Assert.Equal(paired.Device.DeviceId, host.Commands.Last().DeviceId);
                Assert.Empty(model.Devices);
                await model.ApplyAsync(Close);
                Assert.True(model.ShowSetup);
                Assert.Empty(model.HostKey);
            }
            finally { dialog.Close(); }
            Button Button(string label) => dialog.GetVisualDescendants().OfType<Button>()
                .Single(b => b.IsEffectivelyVisible && Equals(b.Content, label));
        });

    [Fact]
    public Task InvitationExpiryClearsTheCodeEvenWhileAStatusReadIsStalled()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var host = new Host();
            await using var model = host.Connect();
            await model.RefreshAsync();
            model.Confirmed = true;
            await model.ApplyAsync(Open);
            await model.ApplyAsync(Invite);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.HoldRead = release.Task;
            var read = model.TickAsync();
            Assert.True(model.HasCode);
            host.Clock.Now = host.Clock.Now.AddMinutes(2);
            await model.TickAsync();
            Assert.Null(model.Code);
            Assert.Empty(model.Countdown);
            release.SetResult();
            await read;
            Assert.False(model.HasInvitation);
            Assert.Null(model.Code);
            var copied = false;
            await model.CopyAsync(_ => { copied = true; return Task.CompletedTask; });
            Assert.False(copied);
            host.Status = host.Status with { InvitationExpiresAt = null };
            await model.TickAsync();
            Assert.True(model.CanInvite);
        });

    [Fact]
    public Task Dismissal_OnlyWithdrawsTheInvitationIssuedByThisWindow()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            foreach (var replaced in new[] { false, true })
            {
                var host = new Host();
                await using (var model = host.Connect())
                {
                    await model.RefreshAsync();
                    model.Confirmed = true;
                    await model.ApplyAsync(Open);
                    await model.ApplyAsync(Invite);
                    Assert.True(model.HasCode);
                    if (replaced)
                    {
                        host.Status = host.Status with { OwnerRevision = Guid.NewGuid() };
                        await model.TickAsync();
                        Assert.True(model.InvitationElsewhere);
                        Assert.Null(model.Code);
                    }
                }
                Assert.Equal(replaced ? Invite : Cancel, host.Commands.Last().Action);
            }
        });

    [Fact]
    public async Task ChangingRelayDiscardsConsentAndBlocksOpeningTheWrongHost()
    {
        var host = new Host();
        await using var model = host.Connect();
        await model.RefreshAsync();
        model.Confirmed = true;
        host.Status = host.Status with { RelayOrigin = "https://other.invalid" };
        await model.TickAsync();
        Assert.False(model.RelayMatches);
        Assert.True(model.RelayMismatch);
        Assert.False(model.Confirmed);
        model.Confirmed = true;
        await model.ApplyAsync(Open);
        await model.ApplyAsync(Provision);
        await model.ApplyAsync(PrepareRecovery);
        Assert.Empty(host.Commands);
        host.Status = host.Status with { Identity = new(new string('a', 64), new string('b', 32)), RelayReady = true };
        await model.RefreshAsync();
        Assert.True(model.IsOpen);
        Assert.False(model.CanInvite);
        await model.ApplyAsync(Close);
        Assert.Equal(Close, Assert.Single(host.Commands).Action);
    }

    [Fact]
    public async Task Recovery_RequiresUnexpiredConfirmationAndTheOriginalSession()
    {
        var host = new Host();
        await using var model = host.Connect();
        await model.RefreshAsync();
        await model.ApplyAsync(PrepareRecovery);
        await model.ApplyAsync(Recover);
        Assert.Single(host.Commands);
        model.Confirmed = true;
        host.Clock.Now = host.Clock.Now.AddSeconds(30);
        await model.ApplyAsync(Recover);
        Assert.False(model.ShowRecovery);
        Assert.Single(host.Commands);
        await model.ApplyAsync(PrepareRecovery);
        Assert.False(model.Confirmed);
        model.Confirmed = true;
        await model.ApplyAsync(Recover);
        Assert.Equal(host.ChallengeId, host.Commands.Last().RecoveryChallengeId);
        Assert.True(model.ShowSetup);
        await model.ApplyAsync(PrepareRecovery);
        model.Confirmed = true;
        var url = host.State.RuntimeUrl;
        host.State.RuntimeUrl = new Uri("http://localhost:6000/");
        host.State.RuntimeUrl = url;
        await model.ApplyAsync(Recover);
        Assert.False(model.ShowRecovery);
        Assert.False(model.Confirmed);
        Assert.Equal(4, host.Commands.Count);
        Assert.Equal(PrepareRecovery, host.Commands.Last().Action);
    }

    [Fact]
    public async Task ADelayedReadCannotUndoACommandAndAnUncertainWriteRequiresAnExplicitRead()
    {
        var host = new Host();
        await using var model = host.Connect();
        await model.RefreshAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.HoldRead = release.Task;
        var late = model.TickAsync();
        Assert.False(late.IsCompleted);
        model.Confirmed = true;
        await model.ApplyAsync(Open);
        release.SetResult();
        await late;
        Assert.True(model.CanInvite);
        host.LoseReply = true;
        await model.ApplyAsync(Close);
        Assert.False(model.IsOpen);
        Assert.False(model.ShowSetup);
        Assert.Contains("Refresh", model.Notice);
        Assert.DoesNotContain("credential", model.Notice);
        await model.TickAsync();
        await model.ApplyAsync(Close);
        Assert.Equal(2, host.Commands.Count);
        await model.RefreshAsync();
        Assert.True(model.ShowSetup);
        Assert.Equal(2, host.Commands.Count);
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Host : HttpMessageHandler
    {
        private static readonly HostCompanionIdentity Identity = new(new string('a', 64), new string('b', 32));
        private readonly HostHandshakeResponse _host = new(HostProtocol.Identity, 1, 1, 1,
            Guid.Parse("11111111-1111-1111-1111-111111111111"), Guid.NewGuid(),
            [HostProtocolFeatures.CompanionManagementV1], new("Supervisor", "1", "1"));
        internal readonly Clock Clock = new();
        internal readonly List<HostCompanionCommand> Commands = [];
        internal readonly RuntimeConnectionState State = new(new Uri("http://127.0.0.1:5275/"),
            url => new RuntimeConnectionInfo(url, "test-owner"));
        internal HostCompanionStatus Status;
        internal Task? HoldRead;
        internal bool LoseReply;
        internal Guid ChallengeId;
        internal string Link => $"{CompanionOrigin.Current}/{Identity.Route}#pair-v1.{_host.HostId:N}.{Identity.Fingerprint}.{new string('c', 64)}";

        internal Host() => Status = ClosedStatus();
        private HostCompanionStatus ClosedStatus() => new(_host.HostId, _host.SupervisorInstanceId, Guid.NewGuid(), null, [], null, null)
            { RelayOrigin = CompanionOrigin.Current };
        internal CompanionAccessViewModel Connect() => new(State.BindLocalOperation(State.RuntimeUrl)!, this, Clock);
        internal void Claim() => Status = Status with
        {
            Pending = new(Guid.NewGuid(), _host.HostId, Identity.Fingerprint, "Studio phone", new string('d', 64)),
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/api/host/handshake") return Json(_host);
            if (request.Method == HttpMethod.Get)
            {
                var captured = Status;
                if (HoldRead is { } wait) await wait.WaitAsync(token);
                return Json(captured);
            }
            var command = await request.Content!.ReadFromJsonAsync<HostCompanionCommand>(token)
                ?? throw new InvalidDataException();
            Commands.Add(command);
            if (command.ExpectedOwnerRevision != Status.OwnerRevision) return new(HttpStatusCode.Conflict);
            Status = Status with { OwnerRevision = Guid.NewGuid() };
            string? link = null;
            HostCompanionRecovery? recovery = null;
            switch (command.Action)
            {
                case Open or Provision:
                    Status = Status with { Identity = Identity, RelayReady = command.Action == Open };
                    break;
                case Invite:
                    Status = Status with { InvitationExpiresAt = Clock.Now.AddMinutes(2) };
                    link = Link;
                    break;
                case Cancel:
                    Status = Status with { InvitationExpiresAt = null, Pending = null };
                    break;
                case Approve:
                    var claim = Status.Pending!;
                    var paired = new HostCompanionDevice(Guid.NewGuid(), claim.DeviceName, claim.DeviceFingerprint, Clock.Now, command.ManagePackages);
                    Status = Status with { InvitationExpiresAt = null, Pending = null, Devices = [paired] };
                    break;
                case Revoke:
                    Status = Status with { Devices = [] };
                    break;
                case PrepareRecovery:
                    ChallengeId = Guid.NewGuid();
                    recovery = new(ChallengeId, Clock.Now.AddSeconds(30));
                    break;
                case Close or Recover:
                    Status = ClosedStatus();
                    break;
                default: throw new InvalidOperationException();
            }
            if (LoseReply) throw new HttpRequestException("private credential");
            return Json(new HostCompanionReply(Status, link, recovery));
        }

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
