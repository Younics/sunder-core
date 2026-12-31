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
    public Task SlowPresenceDoesNotBlockOtherRowsOrOpenAWorkspace()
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
                Assert.Empty(calls);
                var opening = model.ShowDevicesAsync();
                var picker = model.Picker!;
                Assert.Equal(store.Saved, calls);
                Assert.Equal(["Checking…", "Runtime stopped", "Offline"], picker.Rows.Select(row => row.Availability));
                first.SetResult(true);
                await opening;
                Assert.Equal(store.Saved, calls);
                Assert.Equal(["Available", "Runtime stopped", "Offline"], picker.Rows.Select(row => row.Availability));
                Assert.True(model.Choosing);
                Assert.Empty(model.Notice);
                Assert.Null(model.Selected);
                Assert.Equal(0, store.Enrollments);
                model.ClosePopup();
                await ManagementWindowAssert.CheckLayoutsAsync(window, () =>
                {
                    Assert.False(model.DevicesOpen || model.DrawerOpen || model.ShowStandard);
                    var welcome = Assert.Single(window.GetVisualDescendants().OfType<CompanionWelcome>(), c => c.IsEffectivelyVisible);
                    Assert.Contains(welcome.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Welcome to Sunder");
                    Assert.DoesNotContain(welcome.GetVisualDescendants().OfType<Button>(), b =>
                        b.IsEffectivelyVisible && b.Command == model.BrowseCommand);
                    var choose = Assert.Single(welcome.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible);
                    Assert.Equal("Choose a device", choose.Content);
                    ManagementWindowAssert.Click(window, choose);
                    Assert.Equal(model.Compact, model.DrawerOpen);
                    Assert.True(model.DevicesOpen);
                    window.UpdateLayout();
                    var visible = window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible)
                        .Select(t => t.Text).ToArray();
                    foreach (var row in model.Picker!.Rows) Assert.Contains(row.Availability, visible);
                    Assert.DoesNotContain("Connected", visible);
                    model.Dismiss();
                }, "saved-hosts");
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task PresenceBoundsConcurrencyPrioritizesDetailsAndDiscardsResultsAfterTheSharedDeadline()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var clock = new Sunder.Core.TestSupport.ManualTimeProvider();
            var store = new Directory();
            var replies = new List<TaskCompletionSource<bool>>();
            var probes = new List<(RememberedHost Host, CancellationToken Token)>();
            for (var i = 0; i < RememberedHost.Capacity; ++i)
                store.Saved.Add(new($"Host {i}", new(new(Guid.NewGuid(), new('a', 64), new('b', 32)), Guid.NewGuid()), new('c', 64)));
            store.Probe = (host, token) =>
            {
                probes.Add((host, token));
                var source = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                replies.Add(source);
                return source.Task;
            };
            var picker = new DevicePickerViewModel(store, null, null, (_, _, _) => throw new InvalidOperationException())
                { Clock = clock };
            var opening = picker.StartAsync(Task.CompletedTask);
            Assert.Equal(store.Saved.Take(3), probes.Select(p => p.Host));
            picker.InspectCommand.Execute(picker.Rows[^1]);
            replies[1].SetResult(true);
            await AsyncAssert.WaitForConditionAsync(() => probes.Count == 4);
            Assert.Equal(store.Saved[^1], probes[^1].Host);
            Assert.Equal(store.Saved.Select(h => h.Name), picker.Rows.Select(d => d.Name));
            clock.Advance(TimeSpan.FromSeconds(8));
            await AsyncAssert.WaitForConditionAsync(() => picker.Rows[^1].Availability == "Not checked");
            Assert.True(probes[0].Token.IsCancellationRequested && probes[2].Token.IsCancellationRequested && probes[3].Token.IsCancellationRequested);
            Assert.False(opening.IsCompleted);
            foreach (var reply in replies) reply.TrySetResult(true);
            await opening;
            Assert.Equal(4, probes.Count);
            Assert.Equal("Available", picker.Rows[1].Availability);
            Assert.All(picker.Rows.Where(d => d != picker.Rows[1]), d => Assert.Equal("Not checked", d.Availability));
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
            var opening = model.ShowDevicesAsync();
            var row = Assert.Single(model.Picker!.Rows);
            var connecting = model.Picker.SelectCommand.ExecuteAsync(row);
            Assert.True(pending.IsCancellationRequested);
            Assert.False(model.DevicesOpen);
            Assert.Equal(0, session.Reads);
            delayed.SetResult(true);
            await Task.WhenAll(opening, connecting);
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
            Assert.False(model.DrawerOpen);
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
            Assert.Equal("Runtime stopped", Assert.Single(model.Picker!.Rows, row => !row.Selected).Availability);
            store.Saved.Remove(lab);
            await model.ProfileRemovedAsync(lab.Profile.DeviceId.ToString("D"));
            Assert.True(Assert.Single(model.Picker!.Rows).Selected);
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
            await model.ShowDevicesAsync();
            Assert.Equal(1, probes);
            await model.Picker!.ActionCommand.ExecuteAsync("add");
            await model.Picker.ActionCommand.ExecuteAsync("qr");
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
            var opening = model.ShowDevicesAsync();
            var profile = Assert.Single(model.Picker!.Rows);
            var stopping = dispose ? model.DisposeAsync().AsTask() : model.SuspendAsync();
            await AsyncAssert.WaitForConditionAsync(() => pending.IsCancellationRequested);
            Assert.False(stopping.IsCompleted);
            response.SetResult(true);
            await Task.WhenAll(opening, stopping);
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
            await model.RefreshAsync();
            using var invitation = new CompanionInvitation(new(Guid.NewGuid(), new('d', 64), new('e', 32)), new byte[32]);
            model.OfferInvitation(invitation.CreateLink());
            Assert.True(model.HasInvitation);
            await model.SuspendAsync();
            await model.RefreshAsync();
            await model.ShowDevicesAsync();
            Assert.Empty(model.Picker!.Rows);
            Assert.Equal(0, probes);
            model.SetChooserActive(true);
            Assert.Equal(1, probes);
            model.SetChooserActive(false);
            Assert.True(first.IsCancellationRequested);
            model.SetChooserActive(true);
            Assert.Equal(1, probes);
            pending.SetResult(true);
            await AsyncAssert.WaitForConditionAsync(() => model.Picker.Rows.SingleOrDefault()?.Availability == "Runtime stopped");
            Assert.Equal(2, probes);
            Assert.Equal(0, store.Enrollments);
            model.Picker.InspectCommand.Execute(Assert.Single(model.Picker.Rows));
            await model.Picker.ActionCommand.ExecuteAsync("forget");
            Assert.True(model.Reviewing);
            await model.ForgetAsync();
            Assert.Empty(model.Profiles);
            Assert.Equal(2, probes);
        });
}
