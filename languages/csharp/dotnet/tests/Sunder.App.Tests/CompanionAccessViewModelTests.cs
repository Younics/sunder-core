using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Sunder.App.Services;
using Sunder.App.Tests.TestSupport;
using Sunder.App.ViewModels;
using Sunder.App.Views;
using Sunder.Companions;
using Sunder.Host.Client;
using Sunder.Host.Contracts;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.LocalState;
using Xunit;
using static Sunder.Host.Contracts.HostCompanionActions;

namespace Sunder.App.Tests;

[Collection(HeadlessAppCollection.Name)]
public sealed class CompanionAccessViewModelTests
{
    [Fact]
    public Task SettingsPermissionsReviewUsesInstalledFieldIdentitiesAndCanRevokeWhileRuntimeIsOffline()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var host = new Host();
            var runtime = new SettingsHandler();
            await using var model = new CompanionAccessViewModel(host.State.BindLocalOperation(host.State.RuntimeUrl)!, host, host.Clock)
            {
                CreateRuntimeClient = () => new RuntimeManagementClient(
                    () => new RuntimeConnectionInfo(host.State.RuntimeUrl, "test-owner"), new SettingsHandler(runtime)),
            };
            await model.RefreshAsync();
            model.Confirmed = true;
            await model.ApplyAsync(Open);
            await model.ApplyAsync(Invite);
            host.Claim();
            await model.RefreshAsync();
            await model.ApproveDeviceAsync(model.PendingClaim);
            var dialog = new CompanionAccessWindow { DataContext = model };
            dialog.Show();
            try
            {
                await model.ReviewFieldsAsync(Assert.Single(model.Devices));
                Assert.Empty(model.FieldNotice);
                Assert.False(model.ShowDevices || model.CanSaveFields);
                var group = Assert.Single(model.FieldGroups);
                var secret = Assert.Single(group.Choices);
                Assert.Equal("Token", secret.Label);
                Assert.False(secret.Selected);
                await ManagementWindowAssert.CheckLayoutsAsync(dialog, () =>
                {
                    var checkbox = Assert.Single(dialog.GetVisualDescendants().OfType<CheckBox>(), box => box.IsEffectivelyVisible);
                    Assert.False(checkbox.IsChecked);
                }, "fields");
                secret.Selected = true;
                Assert.True(model.CanSaveFields);
                await model.ApplyAsync(SetWorkerSettings);
                var command = host.Commands.Last();
                Assert.Equal(SetWorkerSettings, command.Action);
                Assert.Equal(CompanionSettingRules.Identity(SettingsHandler.Package, SettingsHandler.Secret), command.WorkerSettings);
                Assert.False(command.ManagePackages || command.ManageStacks);
                Assert.True(model.ShowDevices);
                await model.ReviewFieldsAsync(model.Devices.Single());
                Assert.True(Assert.Single(Assert.Single(model.FieldGroups).Choices).Selected);
                Assert.False(model.CanSaveFields);
                host.Status = host.Status with { OwnerRevision = Guid.NewGuid() };
                await model.TickAsync();
                Assert.Null(model.EditingFields);
                Assert.Empty(model.FieldGroups);
                runtime.Changed = true;
                await model.ReviewFieldsAsync(model.Devices.Single());
                Assert.Empty(model.FieldGroups);
                Assert.True(model.CanSaveFields);
                Assert.Contains("removes all", model.FieldNotice);
                await model.ApplyAsync(SetWorkerSettings);
                Assert.Equal("", host.Commands.Last().WorkerSettings);
                Assert.Null(model.Devices.Single().Device.WorkerSettings);
                Assert.True(runtime.ReadSchemas);

                runtime.Changed = false;
                runtime.WorkerAcquiredOnly = true;
                await model.ReviewFieldsAsync(model.Devices.Single());
                Assert.Equal("Token", Assert.Single(Assert.Single(model.FieldGroups).Choices).Label);
                host.Status = host.Status with { OwnerRevision = Guid.NewGuid() };
                await model.TickAsync();
                runtime.WorkerDeclaredOnly = true;
                await model.ReviewFieldsAsync(model.Devices.Single());
                Assert.Equal(["Token", "Address"], Assert.Single(model.FieldGroups).Choices.Select(c => c.Label));
            }
            finally { dialog.Close(); }
        });

    private sealed class SettingsHandler(SettingsHandler? state = null) : HttpMessageHandler
    {
        private readonly Guid _instance = Guid.NewGuid();
        internal bool Changed;
        internal bool ReadSchemas;
        internal bool WorkerAcquiredOnly;
        internal bool WorkerDeclaredOnly;
        internal static readonly RuntimeCompanionPackage Package = new(
            "studio", "Studio", "1.0.0", new string('b', 64), PackageReadinessState.Ready, true, true);
        internal static readonly PackageSettingsFieldDescriptor Secret =
            new("token", "Token", PackageSettingsFieldKind.Secret, null, false, null, null, []);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            if (request.RequestUri!.AbsolutePath == "/api/v1/packages/settings/schemas") state!.ReadSchemas = true;
            object response = request.RequestUri.AbsolutePath switch
            {
                "/api/handshake" => new RuntimeHandshakeResponse(RuntimeProtocol.Identity, 1, 1, 1, _instance,
                    [RuntimeProtocolFeatures.VersionedApiV1, RuntimeProtocolFeatures.OfficialRuntimeDownloadsV1,
                     RuntimeProtocolFeatures.CompanionPackagesV1, RuntimeProtocolFeatures.CompanionWorkerSettingsV1,
                     RuntimeProtocolFeatures.AtomicPackageSnapshotV1], new("Runtime", "1", "1")),
                "/api/v1/packages/companion/0" => new RuntimeCompanionPackagePage(_instance, 4, 1,
                    RuntimeBootstrapState.Ready, false, 0, 1, [state!.WorkerAcquiredOnly
                        ? Package with { HasApp = false, HasBrowserPresentation = false } : Package]),
                "/api/v1/packages/studio/information" when state!.WorkerAcquiredOnly =>
                    new PackageInformationDescriptor("studio", Package.Version, Package.SourceContentIdentity,
                        PackageSourceKind.Installed, [], [], [], [])
                    {
                        DeclaredTargets = state.WorkerDeclaredOnly ? [new("runtime", "osx-arm64")]
                            : [new("runtime", "osx-arm64"), new("app", "win-x64")],
                    },
                "/api/v1/packages/settings/schemas" => new PackageSettingsSchemaDescriptor[]
                {
                    new("studio", "Studio", null, [new("account", "Account", null,
                        [Secret, new("url", "Address", PackageSettingsFieldKind.Text, null, false, null, null, [])])]),
                    new("overlay", "Development", null, [new("account", "Account", null, [Secret])]),
                },
                "/api/v1/packages/snapshot" => new RuntimePackageSnapshot(_instance, state!.Changed ? 5 : 4, 1,
                    RuntimeBootstrapState.Ready, [], [new("studio", "Studio", "1.0.0",
                        state.WorkerAcquiredOnly ? PackageHostRoles.Runtime : PackageHostRoles.App | PackageHostRoles.Runtime,
                        null, true, PackageReadinessState.Ready, [], null, null, null, 0) { SourceContentIdentity = Package.SourceContentIdentity }], [], []),
                _ => throw new InvalidOperationException("Unexpected value read."),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) });
        }
    }

    [Fact]
    public Task LinkAndUnlinkRequireLocalConfirmationAndDiscardStaleApprovals()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var host = new Host();
            await using var model = host.Connect();
            var dialog = new CompanionAccessWindow { DataContext = model };
            dialog.Show();
            try
            {
                await model.RefreshAsync();
                model.Confirmed = true;
                await model.ApplyAsync(Open);
                Assert.True(model.CanLink);
                Uri? launched = null;
                var response = new HubReturn(new('c', 64), "1234abcd5678");
                model.Authenticate = (challenge, _) => { launched = challenge.Address; return Task.FromResult(response); };
                await model.ReviewHubAsync();
                Assert.False(model.CanInvite);
                Assert.False(model.Confirmed);
                Assert.True(model.LinkReady);
                Assert.NotEmpty(model.HubName);
                model.Confirmed = true;
                host.Clock.Now += HubChallenge.Lifetime;
                await model.TickAsync();
                Assert.False(model.Linking);
                Assert.Empty(model.LinkAccount);
                var stale = new TaskCompletionSource<HubReturn>(TaskCreationOptions.RunContinuationsAsynchronously);
                var original = model.Authenticate;
                model.Authenticate = (_, _) => stale.Task;
                var pending = model.ReviewHubAsync();
                Assert.False(model.LinkReady);
                model.Confirmed = true;
                await model.ApplyAsync(LinkHub);
                Assert.Single(host.Commands);
                host.Status = host.Status with { OwnerRevision = Guid.NewGuid() };
                await model.RefreshAsync();
                stale.SetResult(response);
                await pending;
                Assert.Empty(model.LinkAccount);
                Assert.False(model.Linking);
                model.Authenticate = original;
                await model.ReviewHubAsync();
                Assert.NotNull(launched);
                Assert.StartsWith(CompanionHub.Origin + "/remote?purpose=host&challenge=", launched.AbsoluteUri);
                model.HubName = "Studio";
                await ManagementWindowAssert.CheckLayoutsAsync(dialog, () =>
                {
                    var name = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>(), t => t.IsEffectivelyVisible);
                    Assert.Equal("Studio", name.Text);
                }, "hub");
                await model.ApplyAsync(LinkHub);
                Assert.Single(host.Commands);
                model.Confirmed = true;
                await model.ApplyAsync(LinkHub);
                Assert.True(model.Linked);
                Assert.False(model.LinkReady);
                Assert.Empty(model.LinkAccount);
                Assert.Contains("1234abcd5678", model.HubSummary);
                var link = host.Commands.Last().HubLink!;
                Assert.Equal(response.Approval, link.Approval);
                Assert.Equal(response.Account, link.Account);
                Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Convert.FromHexString(link.Verifier))), launched.Query.Split('=').Last());
                Assert.DoesNotContain(link.Approval, model.Notice);
                Assert.DoesNotContain(link.Verifier, model.Notice);
                await model.ReviewHubAsync();
                await model.ApplyAsync(UnlinkHub);
                Assert.Equal(2, host.Commands.Count);
                Assert.True(model.Unlinking);
                model.Confirmed = true;
                await model.ApplyAsync(UnlinkHub);
                Assert.True(model.CanLink);
                Assert.Equal(UnlinkHub, host.Commands.Last().Action);
            }
            finally { dialog.Close(); }
        });

    [Fact]
    public Task PackagePermissionReviewRequiresTheCurrentSyncedDeviceAndSeparateConsent()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var host = new Host();
            await using var model = host.Connect();
            var dialog = new CompanionAccessWindow { DataContext = model };
            dialog.Show();
            try
            {
                await model.RefreshAsync();
                model.Confirmed = true;
                await model.ApplyAsync(Open);
                var device = new HostCompanionDevice(Guid.NewGuid(), "Browser", new('d', 64), host.Clock.Now) { Synced = true };
                host.Status = host.Status with { HubName = "Studio", HubAccount = "1234abcd5678", Devices = [device] };
                await model.TickAsync();
                await model.ApplyAsync(SetPackageManagement);
                var saved = Assert.Single(model.Devices);
                model.ReviewAccess(saved);
                Assert.False(model.ShowDevices);
                Assert.False(model.CanInvite);
                await ManagementWindowAssert.CheckLayoutsAsync(dialog, () =>
                {
                    Assert.Equal("Allow", model.EditingAccess?.PermissionAction);
                    Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<Button>(),
                        b => b.IsEffectivelyVisible && Equals(b.Content, "Pair a device"));
                }, "permissions");
                host.Status = host.Status with { OwnerRevision = Guid.NewGuid() };
                await model.TickAsync();
                Assert.Null(model.EditingAccess);
                await model.ApplyAsync(SetPackageManagement);
                Assert.Single(host.Commands);
                model.ReviewAccess(saved);
                await model.ApplyAsync(SetPackageManagement);
                Assert.True(Assert.Single(model.Devices).Device.ManagePackages);
                Assert.Equal(device.DeviceId, host.Commands.Last().DeviceId);
                model.ReviewAccess(Assert.Single(model.Devices));
                Assert.Equal("Turn off", model.EditingAccess?.PermissionAction);
                await model.ApplyAsync(SetPackageManagement);
                Assert.Equal(device, Assert.Single(model.Devices).Device);
                Assert.Equal(3, host.Commands.Count);
                model.ReviewStackAccess(Assert.Single(model.Devices));
                await model.ApplyAsync(SetPackageManagement);
                Assert.Equal(3, host.Commands.Count);
                await ManagementWindowAssert.CheckLayoutsAsync(dialog, () =>
                {
                    Assert.True(model.EditingStacks);
                    Assert.Equal("Allow", model.EditingAccess?.StackAction);
                }, "stack-permissions");
                await model.ApplyAsync(SetStackManagement);
                Assert.Equal(device with { ManageStacks = true }, Assert.Single(model.Devices).Device);
                model.ReviewAccess(Assert.Single(model.Devices));
                await model.ApplyAsync(SetStackManagement);
                Assert.Equal(4, host.Commands.Count);
                await model.ApplyAsync(SetPackageManagement);
                Assert.True(Assert.Single(model.Devices).Device.ManageStacks);
            }
            finally { dialog.Close(); }
        });

    [Fact]
    public Task Pairing_ApprovesOnlyTheDisplayedRequestAndRevokesTheChosenDevice()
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
                var replaced = model.PendingClaim;
                model.ManageStacks = model.ManagePackages = true;
                host.Claim();
                await model.TickAsync();
                Assert.False(model.ManagePackages);
                Assert.False(model.ManageStacks);
                Assert.NotNull(replaced);
                await model.ApproveDeviceAsync(replaced);
                await model.ApplyAsync(Approve);
                Assert.Equal(2, host.Commands.Count);
                var request = host.Status.Pending;
                await ManagementWindowAssert.CheckLayoutsAsync(dialog, () =>
                {
                    Assert.True(Button("Approve device").IsEffectivelyEnabled);
                    Assert.Equal(request, Button("Approve device").CommandParameter);
                    Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<SelectableTextBlock>(), b => b.IsEffectivelyVisible);
                    Assert.Equal(request!.DeviceFingerprint, model.DeviceKey.Replace(" ", ""));
                    Assert.Equal(request.HostFingerprint, model.HostKey.Replace(" ", ""));
                }, "verify");
                var permissions = dialog.GetVisualDescendants().OfType<CheckBox>().Where(c => c.IsEffectivelyVisible).ToArray();
                Assert.Equal(2, permissions.Length);
                permissions[0].IsChecked = true;
                Assert.True(model.ManagePackages);
                Assert.False(model.ManageStacks);
                permissions[1].IsChecked = true;
                await model.ApproveDeviceAsync(request);
                Assert.Equal(request, host.Commands.Last().Approval);
                var paired = Assert.Single(model.Devices);
                Assert.True(paired.Device.ManagePackages);
                Assert.True(paired.Device.ManageStacks);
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

    [Fact]
    public Task LocalBrowserCanRequestPairingWhileRelayIsOfflineOnlyWithHostSupport()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var host = new Host(loopback: true);
            await using var model = host.Connect();
            await model.RefreshAsync();
            Assert.False(model.CanInvite);
            model.Confirmed = true;
            await model.ApplyAsync(Provision);
            Assert.True(model.WaitingForRelay);
            Assert.True(model.CanInvite);
            Assert.Contains("Update this Host", model.RelayWaitMessage);
            await model.ApplyAsync(Invite);
            Assert.True(model.HasCode);
            Assert.False(model.CanInvite);
            Assert.False(host.Status.RelayReady);
        });

    [Fact]
    public Task LocalLaunchNeedsNoRemoteSetupAndOnlyApprovedAddressesEnableDirectInvitations()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var host = new Host(current: true);
            await using var model = host.Connect();
            await model.RefreshAsync();
            Assert.True(model.CanOpenBrowser);
            Uri? opened = null;
            Assert.False(await model.OpenBrowserAsync(_ => throw new InvalidOperationException(), new(canceled: true)));
            Assert.Empty(host.Commands);
            Assert.True(await model.OpenBrowserAsync(uri => { opened = uri; return Task.FromResult(true); }));
            Assert.Equal(host.Status.HostId, CompanionHost.ParseWorkspace(opened!.AbsoluteUri, out _).Id);
            Assert.DoesNotContain("#local", model.Notice);
            Assert.Equal(LaunchBrowser, Assert.Single(host.Commands).Action);
            Assert.Null(host.Status.Identity);
            Assert.Empty(host.Status.Devices);
            model.Confirmed = true;
            await model.ApplyAsync(Provision);
            Assert.False(model.CanInvite || model.WaitingForRelay);
            Assert.True(model.CanEnableDirect);
            model.Addresses = "127.0.0.1";
            await model.ApplyAsync(EnableDirect);
            Assert.Equal(2, host.Commands.Count);
            model.Addresses = "192.168.10.5, 100.64.1.2";
            await model.ApplyAsync(EnableDirect);
            Assert.Equal("192.168.10.5,100.64.1.2", host.Commands.Last().Direct);
            Assert.True(model.CanInvite);
            Assert.False(model.CanEnableDirect || model.WaitingForRelay);
            await model.ApplyAsync(Invite);
            Assert.True(model.HasCode);
            Assert.False(host.Status.RelayReady);
            Assert.Null(host.Status.HubName);
            Assert.DoesNotContain(host.Commands, command => command.Action == LinkHub);
        });

    [Fact]
    public Task DesktopLaunchUsesOnlyTheInstalledShellAndAPrivateHandoff()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var host = new Host(current: true, desktop: true);
            await using var model = host.Connect();
            await model.RefreshAsync();
            Assert.True(model.CanOpenBrowser);
            Task<bool> Hosted(Uri _) => throw new InvalidOperationException();
            Assert.False(await model.OpenBrowserAsync(Hosted, findBrowser: () => null));
            Assert.Empty(host.Commands);
            Assert.Contains("Install", model.Notice);
            var root = Directory.CreateTempSubdirectory("sunder-local-launch-");
            try
            {
                var inspected = false;
                async Task Inspect(string executable, string launch, Func<CancellationToken, Task> confirm, CancellationToken token)
                {
                    Assert.Equal(host.Status.HostId, CompanionHost.ParseDesktop(launch, out var port, out var ticket).Id);
                    Assert.Equal(49152, port);
                    using var browser = new DesktopBrowser(root.FullName, executable, launch);
                    var start = browser.StartInfo;
                    Assert.False(start.UseShellExecute);
                    Assert.DoesNotContain(start.Environment.Keys, k => k.StartsWith("SUNDER_", StringComparison.OrdinalIgnoreCase));
                    Assert.DoesNotContain(start.ArgumentList, a => a.Contains(ticket) || a.Contains("#desktop"));
                    var file = new Uri(Assert.Single(start.ArgumentList, a => a.StartsWith("--app="))[6..]);
                    Assert.True(file.IsFile);
                    Assert.Contains(launch, File.ReadAllText(file.LocalPath));
                    var privatePath = Path.GetDirectoryName(file.LocalPath)!;
                    Assert.Contains("--user-data-dir=" + Path.Combine(privatePath, "profile"), start.ArgumentList);
                    if (OperatingSystem.IsWindows())
                    {
                        foreach (var name in new[] { "USERPROFILE", "HOME", "LOCALAPPDATA", "APPDATA", "TEMP", "TMP" })
                            Assert.Equal(Path.Combine(privatePath, "home"), start.Environment[name]);
                    }
                    else
                        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                            File.GetUnixFileMode(privatePath));
                    await confirm(token);
                    inspected = true;
                }
                Assert.True(await model.OpenBrowserAsync(Hosted, findBrowser: () => Environment.ProcessPath!, openDesktop: Inspect));
                Assert.True(inspected);
                Assert.Empty(root.EnumerateFileSystemInfos());
                Assert.Equal(LaunchDesktop, Assert.Single(host.Commands).Action);
                Assert.Equal([HttpMethod.Get], host.Handoffs);
                Assert.False(await model.OpenBrowserAsync(Hosted, findBrowser: () => Environment.ProcessPath!,
                    openDesktop: (_, _, _, _) => throw new IOException("private path")));
                Assert.DoesNotContain("private path", model.Notice);
                Assert.Equal([HttpMethod.Get, HttpMethod.Delete], host.Handoffs);
                Assert.Null(host.Status.Identity);
                Assert.Empty(host.Status.Devices);
            }
            finally { root.Delete(true); }
        });

    [Fact]
    public async Task AutomaticLaunchRequiresTheCommittedDeploymentAndManagedInstanceEvenWithHostedSupport()
    {
        var deployment = HostDeploymentIdentity.FromSha256(new string('e', 64));
        using var host = new Host(current: true, desktop: true, deployment: deployment);
        var instance = host.Instance;
        var address = new Uri("http://127.0.0.1:6100/");
        var connection = new RuntimeConnectionInfo(address, "test") { AppManagedSupervisorInstanceId = instance };
        var state = new RuntimeConnectionState(address, _ => connection);
        Task Open(string executable, string launch, Func<CancellationToken, Task> confirm, CancellationToken token)
        {
            Assert.Equal(host.Status.HostId, CompanionHost.ParseDesktop(launch, out _, out _).Id);
            return confirm(token);
        }
        async Task<bool> Launch(Host server, string? expected)
        {
            var owner = state.BindLocalOperation(address)!;
            using var client = new HostManagementClient(owner.GetConnection, server, disposeHandler: false);
            return await DesktopStartup.TryLaunchAsync("browser", owner, client, expected, CancellationToken.None, Open);
        }
        Assert.False(await Launch(host, null));
        Assert.False(await Launch(host, HostDeploymentIdentity.FromSha256(new string('f', 64))));
        connection = connection with { AppManagedSupervisorInstanceId = null };
        Assert.False(await Launch(host, deployment));
        using var hosted = new Host(current: true, deployment: deployment);
        connection = connection with { AppManagedSupervisorInstanceId = hosted.Instance };
        Assert.False(await Launch(hosted, deployment));
        Assert.False(await Launch(host, deployment));
        Assert.Empty(hosted.Commands);
        Assert.Empty(host.Commands);
        connection = connection with { AppManagedSupervisorInstanceId = instance };
        Assert.True(await Launch(host, deployment));
        Assert.Equal(LaunchDesktop, Assert.Single(host.Commands).Action);
        Assert.Equal([HttpMethod.Get], host.Handoffs);
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Host : HttpMessageHandler
    {
        private Guid _desktop;
        internal List<HttpMethod> Handoffs { get; } = [];
        private static readonly HostCompanionIdentity Identity = new(new string('a', 64), new string('b', 32));
        private readonly HostHandshakeResponse _host = new(HostProtocol.Identity, 1, 1, 1,
            Guid.Parse("11111111-1111-1111-1111-111111111111"), Guid.NewGuid(),
            [HostProtocolFeatures.CompanionManagementV1, HostProtocolFeatures.CompanionSyncV1,
                HostProtocolFeatures.CompanionStacksV1, HostProtocolFeatures.CompanionWorkerSettingsV1], new("Supervisor", "1", "1"));
        internal readonly Clock Clock = new();
        internal readonly List<HostCompanionCommand> Commands = [];
        internal readonly RuntimeConnectionState State = new(new Uri("http://127.0.0.1:5275/"),
            url => new RuntimeConnectionInfo(url, "test-owner"));
        internal HostCompanionStatus Status;
        internal Task? HoldRead;
        internal bool LoseReply;
        internal Guid ChallengeId;
        internal string Link => Status.Direct is null
            ? $"{CompanionOrigin.Current}/{Identity.Route}#pair-v1.{_host.HostId:N}.{Identity.Fingerprint}.{new string('c', 64)}"
            : $"{CompanionOrigin.Current}/#pair-v2.{_host.HostId:N}.{Identity.Fingerprint}.{Identity.Route}.{new string('c', 64)}.{Status.Direct}";

        internal Guid Instance => _host.SupervisorInstanceId;
        internal Host(bool loopback = false, bool current = false, bool desktop = false, string? deployment = null)
        {
            if (deployment is not null)
                _host = _host with { DeploymentIdentity = deployment, SupportedFeatures = [.. _host.SupportedFeatures,
                    HostProtocolFeatures.RuntimeGatewayV1, HostProtocolFeatures.RuntimeLifecycleV1,
                    HostProtocolFeatures.DurableOperationsV1, HostProtocolFeatures.RuntimeStartupDiagnosticsV1] };
            if (current)
                _host = _host with { SupportedFeatures = [.. _host.SupportedFeatures, HostProtocolFeatures.CompanionDirectV1,
                    HostProtocolFeatures.BrowserWorkspaceV1] };
            if (loopback)
                _host = _host with { SupportedFeatures = [.. _host.SupportedFeatures, HostProtocolFeatures.CompanionLoopbackV1] };
            if (desktop)
                _host = _host with { SupportedFeatures = [.. _host.SupportedFeatures, HostProtocolFeatures.DesktopWorkspaceV1] };
            Status = ClosedStatus();
        }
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
            if (_desktop != Guid.Empty && request.RequestUri.AbsolutePath.EndsWith($"/desktop/{_desktop:D}", StringComparison.Ordinal))
            {
                Handoffs.Add(request.Method);
                return Json(_desktop);
            }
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
            if (command.Action is LaunchBrowser or LaunchDesktop)
                return Json(new HostCompanionReply(Status, null)
                {
                    DesktopLaunchId = command.Action == LaunchDesktop ? _desktop = Guid.NewGuid() : null,
                    BrowserLink = (command.Action == LaunchBrowser ? CompanionHost.WorkspacePrefix
                        : CompanionHost.DesktopOrigin(49152) + CompanionHost.DesktopMarker) +
                        $"{_host.HostId:N}.{_host.SupervisorInstanceId:N}.{Identity.Fingerprint}.{new string('c', 64)}",
                });
            Status = Status with { OwnerRevision = Guid.NewGuid() };
            string? link = null;
            HostCompanionRecovery? recovery = null;
            switch (command.Action)
            {
                case Open or Provision:
                    Status = Status with { Identity = Identity, RelayReady = command.Action == Open };
                    break;
                case EnableDirect:
                    Status = Status with { Direct = command.Direct };
                    break;
                case LinkHub or UnlinkHub:
                    Status = Status with { HubName = command.HubLink?.Name, HubAccount = command.HubLink?.Account };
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
                    var paired = new HostCompanionDevice(Guid.NewGuid(), claim.DeviceName, claim.DeviceFingerprint, Clock.Now, command.ManagePackages)
                        { ManageStacks = command.ManageStacks };
                    Status = Status with { InvitationExpiresAt = null, Pending = null, Devices = [paired] };
                    break;
                case Revoke:
                    Status = Status with { Devices = [] };
                    break;
                case SetPackageManagement:
                    Status = Status with { Devices = Status.Devices.Select(d => d.DeviceId == command.DeviceId
                        ? d with { ManagePackages = command.ManagePackages } : d).ToArray() };
                    break;
                case SetStackManagement:
                    Status = Status with { Devices = Status.Devices.Select(d => d.DeviceId == command.DeviceId
                        ? d with { ManageStacks = command.ManageStacks } : d).ToArray() };
                    break;
                case SetWorkerSettings:
                    Status = Status with { Devices = Status.Devices.Select(d => d.DeviceId == command.DeviceId
                        ? d with { WorkerSettings = command.WorkerSettings == "" ? null : command.WorkerSettings } : d).ToArray() };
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
