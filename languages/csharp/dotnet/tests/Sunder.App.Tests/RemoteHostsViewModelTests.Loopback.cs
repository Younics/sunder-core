using Sunder.App.Tests.TestSupport;
using Sunder.App.ViewModels;
using Sunder.Companions;
using Xunit;

namespace Sunder.App.Tests;

public sealed partial class RemoteHostsViewModelTests
{
    [Fact]
    public Task InstalledWorkspaceRequestsOnlyNativeWindowsWhileConnected()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var local = new RememberedHost("This device", new(store.First.Profile.Host, Guid.Empty), new('d', 64));
            var panels = new List<DesktopPanel>();
            await using var model = new RemoteHostsViewModel(store)
            {
                InstalledDesktop = true,
                Workspace = (_, _, _) => Task.FromResult<IRemoteSession?>(new Session(local)),
                ShowDesktopPanel = (panel, _) =>
                {
                    panels.Add(panel);
                    return panel == DesktopPanel.Packages ? throw new IOException("private marker") : Task.CompletedTask;
                },
            };
            await model.RefreshAsync();
            await model.OpenDesktopPanelAsync("devices");
            await model.OpenWorkspaceAsync("launch");
            await model.OpenDesktopPanelAsync("install");
            Assert.Empty(panels);
            await model.ShowDevicesAsync();
            Assert.False(model.Picker!.CanAdd);
            await model.Picker.ActionCommand.ExecuteAsync("devices");
            Assert.False(model.DevicesOpen);
            await model.OpenDesktopPanelAsync("access");
            await model.OpenDesktopPanelAsync("packages");
            Assert.Contains("Switch to Sunder Desktop", model.Notice);
            Assert.DoesNotContain("private marker", model.Notice);
            Assert.Equal([DesktopPanel.Devices, DesktopPanel.RemoteAccess, DesktopPanel.Packages], panels);
            Assert.Equal(0, store.Enrollments);
            Assert.True(model.Connected);
        });

    [Fact]
    public Task DesktopStartUsesOnlyTheDisplayedGenerationAndDoesNotReplayOnReconnect()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var starts = new List<long>();
            var checks = 0;
            await using var model = new RemoteHostsViewModel(store)
            {
                InstalledDesktop = true,
                Workspace = (_, _, _) => throw new RemoteRuntimeOfflineException(++checks == 1 ? 17 : null),
                StartRuntime = (generation, _) =>
                {
                    starts.Add(generation);
                    throw new RemoteRuntimeOfflineException(18);
                },
            };
            await model.RefreshAsync();
            await model.StartRuntimeHereAsync();
            await model.OpenWorkspaceAsync("launch");
            Assert.True(model.CanStartRuntime);
            Assert.Empty(starts);
            await model.StartRuntimeHereAsync();
            Assert.True(model.CanStartRuntime);
            var retry = model.ReconnectAsync();
            Assert.False(model.CanStartRuntime);
            await model.StartRuntimeHereAsync();
            Assert.Equal(2, checks);
            Assert.Equal([17L], starts);
            Assert.False(model.Connected || model.Pairing);
            await model.BackAsync();
            await retry;
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task LocalWorkspaceNeverEnrollsAndOnlyAnExplicitFirstVisitCanAskDesktop(bool compact)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var direct = store.First with { Profile = store.First.Profile with { Direct = "100.64.1.2" } };
            var synced = new RememberedHost("Studio", new(direct.Profile.Host, Guid.NewGuid())
                { LinkId = Guid.NewGuid() }, new('e', 64));
            store.Saved.AddRange([direct, synced]);
            var probes = new List<RememberedHost>();
            store.Probe = (host, _) => { probes.Add(host); return Task.FromResult(true); };
            var local = new RememberedHost("This device", new(direct.Profile.Host, Guid.Empty), new('d', 64));
            var requests = 0;
            Session? workspace = null;
            await using var model = new RemoteHostsViewModel(store)
            {
                Loopback = store, Compact = compact, RequestWorkspace = () => ++requests,
                Workspace = (launch, _, _) => Task.FromResult<IRemoteSession?>(launch is null ? workspace : workspace = new(local)),
            };
            await model.RefreshAsync();
            await model.OpenWorkspaceAsync(null);
            Assert.True(model.Choosing);
            Assert.False(model.ShowStandard || model.DevicesOpen);
            Assert.Equal(0, requests);
            Assert.Empty(probes);
            if (compact) model.ToggleDrawer();
            else model.TogglePopup("devices");
            Assert.Equal(compact, model.DrawerOpen);
            Assert.Equal(synced, Assert.Single(probes));
            Assert.Equal(synced, Assert.Single(model.Profiles).Host);
            await model.Picker!.SelectCommand.ExecuteAsync(Assert.Single(model.Picker.Rows, row => row.Local));
            Assert.False(model.DevicesOpen || model.DrawerOpen);
            Assert.Equal(1, requests);
            Assert.False(model.Pairing);
            await model.OpenWorkspaceAsync("launch");
            Assert.True(model.Selected!.Host.Workspace);
            Assert.Equal("Local workspace", model.Selected.Access);
            await model.NetworkChangedAsync(false);
            Assert.True(model.Connected);
            await model.ShowDevicesAsync();
            var picker = model.Picker!;
            Assert.Equal(2, picker.Rows.Count);
            var here = Assert.Single(picker.Rows, d => d.ThisDevice);
            Assert.Same(local, here.Host);
            Assert.True(here.Local);
            var other = Assert.Single(picker.Rows, row => !row.Selected);
            Assert.Equal(synced, other.Host);
            Assert.Equal("Offline", other.Availability);
            picker.InspectCommand.Execute(here);
            Assert.True(picker.Details);
            Assert.False(picker.LocalDetails || picker.CanSwitch);
            Assert.False(picker.CanForget);
            await model.BackAsync();
            Assert.True(workspace!.Disposed);
            await model.ProfileRemovedAsync(synced.Profile.DeviceId.ToString("D"));
            store.Saved.Remove(synced);
            await model.RefreshAsync();
            await model.ShowDevicesAsync();
            var restored = Assert.Single(model.Picker!.Rows, d => !d.Local);
            Assert.Equal(direct, restored.Host);
            Assert.Equal("Available", restored.Availability);
            store.Next = new(direct);
            await model.Picker.SelectCommand.ExecuteAsync(restored);
            await model.NetworkChangedAsync(true);
            await model.NetworkChangedAsync(false);
            Assert.True(model.Connected);
            Assert.Equal(0, store.Enrollments);
            Assert.Empty(store.Local);
            Assert.Equal(1, requests);
        });

    [Fact]
    public Task LosingInternetWhileAwaitingDirectApprovalDoesNotCancelPairing()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            await using var model = new RemoteHostsViewModel(store);
            using var invite = new CompanionInvitation(store.First.Profile.Host, new byte[32], "100.64.1.2");
            model.OfferInvitation(invite.CreateLink());
            var opening = model.PairAsync();
            await WaitForUiAsync();
            Assert.True(model.Verifying);
            await model.NetworkChangedAsync(false);
            Assert.True(model.Verifying);
            store.Admission.SetResult(new Session(store.First with
                { Profile = store.First.Profile with { Direct = invite.Direct } }));
            await opening;
            Assert.True(model.Connected);
            Assert.Equal(1, store.Enrollments);
            Assert.Empty(store.Connections);
        });

    [Fact]
    public Task CancelledWorkspaceCannotTakeOverTheNextSelectionOrPromptDesktop()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var pending = new TaskCompletionSource<IRemoteSession?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var requests = 0;
            await using var model = new RemoteHostsViewModel(store)
            {
                Loopback = store, Workspace = (_, _, _) => pending.Task, RequestWorkspace = () => ++requests,
            };
            var opening = model.ThisDeviceAsync();
            Assert.True(model.Connecting);
            Assert.True(model.WideShell);
            await model.ShowDevicesAsync();
            await model.Picker!.ActionCommand.ExecuteAsync("add");
            await model.Picker.ActionCommand.ExecuteAsync("link");
            var late = new Session(new("This device", new(store.First.Profile.Host, Guid.Empty), new('d', 64)));
            pending.SetResult(late);
            await opening;
            Assert.True(late.Disposed);
            Assert.Equal(0, late.Reads);
            Assert.True(model.Pairing);
            Assert.Equal(0, requests);
            Assert.Empty(store.Saved);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ThisDeviceUsesTheMatchedEnrollmentAcrossSwitchesAndNetworkChanges(bool compact)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var relay = new Directory();
            var direct = new Directory();
            var local = direct.First;
            var remote = relay.First with { Profile = relay.First.Profile with
                { Host = relay.First.Profile.Host with { Fingerprint = new('e', 64) } } };
            relay.Saved.AddRange([remote, local]); // Same display name.
            var layout = new Layout();
            layout.Write(remote.Profile.DeviceId, (CompanionLayout.Empty with { ThisDevice = true }).Serialize());
            var discoveries = 0;
            direct.Find = (saved, _) =>
            {
                ++discoveries;
                Assert.Equal(relay.Saved, saved);
                return Task.FromResult<RememberedHost?>(local);
            };
            var probes = new List<RememberedHost>();
            direct.Probe = (host, _) => { probes.Add(host); return Task.FromResult(true); };
            await using var model = new RemoteHostsViewModel(relay, layout: layout) { Loopback = direct, Compact = compact };
            await model.RefreshAsync();
            Assert.Equal(0, discoveries);
            Assert.Empty(probes);
            Assert.All(model.Profiles, p => Assert.False(p.Local));
            relay.Next = new Session(remote);
            await model.ConnectAsync(model.Profiles[0]);
            Assert.False(model.Selected!.Local);
            direct.Next = new Session(local);
            await model.ShowDevicesAsync();
            var picker = model.Picker!;
            Assert.False(picker.Rows.Single(d => d.Selected).ThisDevice);
            await picker.SelectCommand.ExecuteAsync(Assert.Single(picker.Rows, d => d.Local));
            Assert.True(relay.Next.Disposed);
            Assert.True(model.Selected!.Local);
            Assert.Equal(local, model.Selected.Host);
            Assert.Equal(local, Assert.Single(direct.Local));
            Assert.Equal(1, discoveries);
            await model.NetworkChangedAsync(false);
            Assert.True(model.Connected);
            Assert.False(direct.Next.Disposed);
            await model.BackAsync();
            await model.ShowDevicesAsync();
            Assert.Equal("Available", model.Picker!.Rows.Single(p => p.ThisDevice).Availability);
            Assert.Equal("Offline", model.Picker.Rows.Single(p => !p.ThisDevice).Availability);
            Assert.Equal(local, Assert.Single(probes));
            model.Dismiss();
            await model.NetworkChangedAsync(true);
            relay.Next = new Session(remote);
            await model.ConnectAsync(model.Profiles[0]);
            direct.Next = new Session(local);
            await model.ShowDevicesAsync();
            picker = model.Picker!;
            Assert.Equal(2, picker.Rows.Count);
            var row = Assert.Single(picker.Rows, d => d.ThisDevice);
            Assert.Equal(local, row.Host);
            await picker.SelectCommand.ExecuteAsync(row);
            Assert.True(model.Selected!.Local);
            Assert.Equal(1, discoveries);
            Assert.Equal([local, local], direct.Connections);
            Assert.Equal([remote, remote], relay.Connections);
            Assert.All(probes, host => Assert.Equal(local, host));
            await model.BackAsync();
            relay.Next = new Session(local);
            await model.RelayCommand.ExecuteAsync(model.Profiles.Single(p => p.Local));
            Assert.False(model.Selected!.Local);
            Assert.Empty(direct.Local);
            await model.NetworkChangedAsync(false);
            Assert.False(model.Connected || model.Choosing || model.ShowStandard);
            Assert.Equal("Reconnect", model.ConnectionStatus);
            await model.ShowDevicesAsync();
            Assert.Equal("Offline", Assert.Single(model.Picker!.Rows, row => row.Selected).Availability);
            Assert.True(model.HasWorkspace);
            Assert.True(relay.Next.Disposed);
            Assert.Equal([remote, remote, local], relay.Connections);
            relay.Next = new Session(local);
            await model.NetworkChangedAsync(true);
            Assert.True(model.Connected);
            Assert.False(model.Selected!.Local);
            Assert.Equal([remote, remote, local, local], relay.Connections);
            Assert.Equal([local, local], direct.Connections);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task LocalDiscoveryRequiresExplicitPairingAndNeverSendsTheInvitationToTheRelay(bool saved)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var relay = new Directory();
            if (saved) relay.Saved.Add(relay.First);
            var direct = new Directory();
            var discoveries = 0;
            direct.Find = (_, _) => { ++discoveries; return Task.FromResult<RememberedHost?>(null); };
            await using var model = new RemoteHostsViewModel(relay) { Loopback = direct };
            await model.NetworkChangedAsync(false);
            await model.RefreshAsync();
            await model.ThisDeviceAsync();
            Assert.Equal(saved ? 1 : 0, discoveries);
            Assert.True(model.Pairing && model.PairingHere);
            Assert.Equal(0, direct.Enrollments);
            using var invitation = new CompanionInvitation(direct.First.Profile.Host, new byte[32]);
            model.Link = invitation.CreateLink();
            var pairing = model.PairAsync();
            await WaitForUiAsync();
            Assert.True(model.Verifying);
            Assert.True(model.Selected!.Local);
            Assert.Equal("", model.Link);
            Assert.Equal(1, direct.Enrollments);
            Assert.Equal(0, relay.Enrollments);
            direct.Admission.SetResult(new Session(direct.First));
            await pairing;
            Assert.True(model.Connected);
            Assert.Empty(relay.Connections);
            await model.BackAsync();
            model.OfferInvitation(invitation.CreateLink());
            Assert.True(model.HasInvitation);
            Assert.False(model.PairingHere);
            Assert.Equal(saved ? 1 : 0, discoveries);
        });

    [Theory]
    [InlineData("removed")]
    [InlineData("cancelled")]
    [InlineData("denied")]
    public Task AFailedLocalConnectionCannotRetargetOrFallBackToTheRelay(string reason)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var relay = new Directory();
            var direct = new Directory();
            var pending = new TaskCompletionSource<RememberedHost?>(TaskCreationOptions.RunContinuationsAsynchronously);
            relay.Saved.Add(direct.First);
            direct.Find = (_, _) => pending.Task;
            await using var model = new RemoteHostsViewModel(relay) { Loopback = direct };
            await model.RefreshAsync();
            var matching = model.ThisDeviceAsync();
            Assert.True(model.Connecting);
            var probes = 0;
            relay.Probe = (_, _) => { ++probes; return Task.FromResult(true); };
            if (reason == "removed")
            {
                relay.Saved.Clear();
                relay.Saved.Add(relay.First);
                await model.ProfileRemovedAsync(direct.First.Profile.DeviceId.ToString("D"));
            }
            if (reason == "cancelled") await model.BackAsync();
            pending.SetResult(direct.First);
            await matching;
            Assert.Equal(reason == "denied" ? 1 : 0, direct.Connections.Count);
            Assert.Empty(direct.Local);
            Assert.Empty(relay.Connections);
            Assert.Equal(0, probes);
            Assert.Equal(0, relay.Enrollments);
            Assert.True(model.Choosing);
            if (reason != "cancelled") Assert.Contains("on this device", model.Notice);
        });

    [Fact]
    public Task LocalPairingForgottenBeforeTheStagedNotificationCannotOpenTheWorkspace()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            await using var model = new RemoteHostsViewModel(store) { Loopback = store };
            await model.RefreshAsync();
            await model.ThisDeviceAsync();
            using var invitation = new CompanionInvitation(store.First.Profile.Host, new byte[32]);
            model.Link = invitation.CreateLink();
            var pairing = model.PairAsync();
            Assert.True(model.Connecting);
            Assert.Null(model.Selected);
            store.Saved.Clear();
            await model.ProfileRemovedAsync(store.First.Profile.DeviceId.ToString("D"));
            var late = new Session(store.First);
            store.Admission.SetResult(late);
            await pairing;
            Assert.True(late.Disposed);
            Assert.Equal(0, late.Reads);
            Assert.True(model.Choosing);
            Assert.Empty(model.Profiles);
            Assert.Empty(store.Local);
        });
}
