using Avalonia.Controls;
using Avalonia.VisualTree;
using Sunder.App.Tests.TestSupport;
using Sunder.App.ViewModels;
using Sunder.App.Views;
using Sunder.Companions;
using Xunit;

namespace Sunder.App.Tests;

public sealed partial class RemoteHostsViewModelTests
{
    [Fact]
    public Task SavedHostsCheckPresenceInOrderWithoutOpeningAWorkspace()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var linked = new RememberedHost("Lab",
                new(new(Guid.NewGuid(), new('d', 64), new('e', 32)), Guid.NewGuid()) { LinkId = Guid.NewGuid() }, new('f', 64));
            var offline = new RememberedHost("Office",
                new(new(Guid.NewGuid(), new('1', 64), new('2', 32)), Guid.NewGuid()), new('3', 64));
            store.Saved.AddRange([store.First, linked, offline]);
            var calls = new List<RememberedHost>();
            var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            store.Probe = (host, _) =>
            {
                calls.Add(host);
                if (host == store.First) return first.Task;
                if (host == linked) return Task.FromResult(false);
                throw new IOException("private error");
            };
            await using var model = new RemoteHostsViewModel(store);
            var window = new RemoteHostsWindow { DataContext = model };
            window.Show();
            try
            {
                await model.RefreshAsync();
                Assert.False(model.Busy);
                Assert.Equal([store.First], calls);
                Assert.All(model.Profiles, row => Assert.Equal("Checking…", row.Availability));
                first.SetResult(true);
                await AsyncAssert.WaitForConditionAsync(() => model.Profiles.Last().Availability == "Offline");
                Assert.Equal(store.Saved, calls);
                Assert.Equal(["Available", "Runtime stopped", "Offline"], model.Profiles.Select(row => row.Availability));
                Assert.True(model.Choosing);
                Assert.Empty(model.Notice);
                Assert.Null(model.Selected);
                Assert.Equal(0, store.Enrollments);
                await ManagementWindowAssert.CheckLayoutsAsync(window, () =>
                {
                    var visible = window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible)
                        .Select(t => t.Text).ToArray();
                    foreach (var row in model.Profiles) Assert.Contains(row.Availability, visible);
                }, "saved-hosts");
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task ConnectCancelsAndDrainsPresenceBeforeOpeningTheSelectedProfile()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            var delayed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken pending = default;
            store.Probe = (_, token) => { pending = token; return delayed.Task; };
            var session = store.Next = new Session(store.First);
            await using var model = new RemoteHostsViewModel(store);
            await model.RefreshAsync();
            var row = Assert.Single(model.Profiles);
            var connecting = model.ConnectAsync(row);
            Assert.True(pending.IsCancellationRequested);
            Assert.True(model.Connecting);
            Assert.Equal(0, session.Reads);
            delayed.SetResult(true);
            await connecting;
            Assert.True(model.Connected);
            Assert.Equal("Checking…", row.Availability);
            Assert.Equal(1, session.Reads);
        });

    [Fact]
    public Task ACompactListThatReturnsAfterRotationCannotRaceTheWidePicker()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            store.Next = new Session(store.First);
            await using var model = new RemoteHostsViewModel(store) { Compact = true };
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            var listing = new TaskCompletionSource<RememberedHost[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reads = 0;
            store.ReadProfiles = () => ++reads == 1 ? listing.Task : Task.FromResult(store.Saved.ToArray());
            var compact = model.ShowDevicesAsync();
            Assert.Equal(1, reads);
            model.Compact = false;
            model.TogglePopup("devices");
            Assert.Equal(1, reads);
            listing.SetResult([store.First]);
            await compact;
            await AsyncAssert.WaitForConditionAsync(() => reads == 2);
            Assert.Empty(model.OtherDevices);
            Assert.True(Assert.Single(model.Picker!.Rows).Selected);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ConnectedDeviceListsPauseWhenHiddenAndDropForgottenPeers(bool compact)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var lab = new RememberedHost("Lab",
                new(new(Guid.NewGuid(), new('d', 64), new('e', 32)), Guid.NewGuid()) { LinkId = Guid.NewGuid() }, new('f', 64));
            store.Saved.AddRange([store.First, lab]);
            var active = store.Next = new Session(store.First);
            await using var model = new RemoteHostsViewModel(store) { Compact = compact };
            await model.RefreshAsync();
            await model.ConnectAsync(model.Profiles[0]);
            Assert.True(model.HasSyncedHosts);
            var reply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken pending = default;
            var calls = new List<RememberedHost>();
            store.Probe = (host, token) =>
            {
                calls.Add(host);
                pending = token;
                return calls.Count == 1 ? reply.Task : Task.FromResult(false);
            };
            if (compact) _ = model.ShowDevicesAsync();
            else model.TogglePopup("devices");
            Assert.Equal([lab], calls);
            model.SetChooserActive(false);
            Assert.True(pending.IsCancellationRequested);
            model.SetChooserActive(true);
            Assert.Equal([lab], calls);
            reply.SetResult(true);
            await AsyncAssert.WaitForConditionAsync(() => calls.Count == 2);
            Assert.Equal([lab, lab], calls);
            Assert.Equal("Runtime stopped", compact ? Assert.Single(model.OtherDevices).Availability
                : Assert.Single(model.Picker!.Rows, row => !row.Selected).Availability);
            store.Saved.Remove(lab);
            await model.ProfileRemovedAsync(lab.Profile.DeviceId.ToString("D"));
            if (compact) Assert.Empty(model.OtherDevices);
            else Assert.True(Assert.Single(model.Picker!.Rows).Selected);
            Assert.False(model.HasSyncedHosts);
            Assert.Equal(store.First, Assert.Single(model.Profiles).Host);
            Assert.Equal(2, calls.Count);
            Assert.True(model.Connected);
            Assert.False(active.Disposed);
            Assert.Equal(1, active.Reads);
        });

    [Fact]
    public Task DuplicateQrScanDoesNotRedialTheSavedHost()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            var probes = 0;
            store.Probe = (_, _) => { ++probes; return Task.FromResult(true); };
            using var invitation = new CompanionInvitation(store.First.Profile.Host, new byte[32]);
            await using var model = new RemoteHostsViewModel(store)
            {
                ScanInvitation = _ => Task.FromResult<(CompanionInvitation?, bool)>((invitation, false)),
            };
            await model.RefreshAsync();
            Assert.Equal(1, probes);
            await model.ScanAsync();
            Assert.True(model.Choosing);
            Assert.Contains("already saved", model.Notice);
            Assert.Equal(1, probes);
            Assert.Equal(0, store.Enrollments);
            Assert.Throws<ObjectDisposedException>(() => invitation.CreateLink());
        });

    [Fact]
    public Task ForgetInAnotherTabDuringRefreshInvalidatesThePendingListBeforeAnyProbe()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var listing = new TaskCompletionSource<RememberedHost[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var probes = 0;
            store.Probe = (_, _) => { ++probes; return Task.FromResult(true); };
            store.ReadProfiles = () => listing.Task;
            await using var model = new RemoteHostsViewModel(store);
            var refresh = model.RefreshAsync();
            Assert.True(model.Busy);
            store.ReadProfiles = null;
            await model.ProfileRemovedAsync(store.First.Profile.DeviceId.ToString("D"));
            listing.SetResult([store.First]);
            await refresh;
            Assert.Empty(model.Profiles);
            Assert.Equal(0, probes);
            Assert.False(model.StorageUnavailable);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LeavingTheChooserDrainsPendingProbesAndDropsLateReplies(bool dispose)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            var response = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken pending = default;
            store.Probe = (_, token) => { pending = token; return response.Task; };
            await using var model = new RemoteHostsViewModel(store);
            await model.RefreshAsync();
            var profile = Assert.Single(model.Profiles);
            var stopping = dispose ? model.DisposeAsync().AsTask() : model.SuspendAsync();
            await AsyncAssert.WaitForConditionAsync(() => pending.IsCancellationRequested);
            Assert.False(stopping.IsCompleted);
            response.SetResult(true);
            await stopping;
            Assert.NotEqual("Available", profile.Availability);
            Assert.True(model.Choosing);
        });

    [Fact]
    public Task HiddenOrInvitedChoosersSkipPresenceAndIgnoreLateRepliesAfterResume()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            var probes = 0;
            var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken first = default;
            store.Probe = (_, token) =>
            {
                if (++probes != 1) return Task.FromResult(false);
                first = token;
                return pending.Task;
            };
            await using var model = new RemoteHostsViewModel(store);
            await model.LoadProfilesAsync(checkAvailability: false);
            using var invitation = new CompanionInvitation(new(Guid.NewGuid(), new('d', 64), new('e', 32)), new byte[32]);
            model.OfferInvitation(invitation.CreateLink());
            Assert.True(model.HasInvitation);
            await model.SuspendAsync();
            await model.RefreshAsync();
            var saved = Assert.Single(model.Profiles);
            Assert.Equal("Not checked", saved.Availability);
            Assert.Equal(0, probes);
            model.SetChooserActive(true);
            Assert.Equal(1, probes);
            model.SetChooserActive(false);
            Assert.True(first.IsCancellationRequested);
            model.SetChooserActive(true);
            Assert.Equal(1, probes);
            pending.SetResult(true);
            await AsyncAssert.WaitForConditionAsync(() => saved.Availability == "Runtime stopped");
            Assert.Equal(2, probes);
            Assert.Equal(0, store.Enrollments);
            model.ReviewForget(saved);
            await model.ForgetAsync();
            Assert.Empty(model.Profiles);
            Assert.Equal(2, probes);
        });
}
