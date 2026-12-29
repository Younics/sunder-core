using Sunder.App.Tests.TestSupport;
using Sunder.App.ViewModels;
using Sunder.Companions;
using Xunit;

namespace Sunder.App.Tests;

public sealed partial class RemoteHostsViewModelTests
{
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
            if (compact)
            {
                await model.ShowDevicesAsync();
                Assert.True(model.HasLocalDevice);
                await model.DeviceActionAsync("local");
            }
            else
            {
                model.TogglePopup("devices");
                var picker = model.Picker!;
                Assert.False(picker.Rows.Single(d => d.Selected).ThisDevice);
                await picker.SelectCommand.ExecuteAsync(Assert.Single(picker.Rows, d => d.Local));
            }
            Assert.True(relay.Next.Disposed);
            Assert.True(model.Selected!.Local);
            Assert.Equal(local, model.Selected.Host);
            Assert.Equal(local, Assert.Single(direct.Local));
            Assert.Equal(1, discoveries);
            await model.NetworkChangedAsync(false);
            Assert.True(model.Connected);
            Assert.False(direct.Next.Disposed);
            await model.BackAsync();
            Assert.Equal("Available", model.Profiles.Single(p => p.Local).Availability);
            Assert.Equal("Offline", model.Profiles.Single(p => !p.Local).Availability);
            Assert.Equal(local, Assert.Single(probes));
            await model.NetworkChangedAsync(true);
            relay.Next = new Session(remote);
            await model.ConnectAsync(model.Profiles[0]);
            direct.Next = new Session(local);
            if (compact)
            {
                await model.ShowDevicesAsync();
                Assert.False(model.HasLocalDevice);
                var row = Assert.Single(model.OtherDevices);
                Assert.True(row.Local);
                await model.SwitchDeviceAsync(row);
            }
            else
            {
                model.TogglePopup("devices");
                var picker = model.Picker!;
                Assert.Equal(2, picker.Rows.Count);
                var row = Assert.Single(picker.Rows, d => d.ThisDevice);
                Assert.Equal(local, row.Host);
                await picker.SelectCommand.ExecuteAsync(row);
            }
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
            Assert.True(model.Choosing);
            Assert.True(relay.Next.Disposed);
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
