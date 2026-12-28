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
    public Task ScannerKeepsTheWorkspaceOnCancelAndRequiresExplicitPairing(bool compact)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = store.Next = new Session(store.First);
            store.Saved.Add(store.First);
            using var invitation = new CompanionInvitation(new(Guid.NewGuid(), new('e', 64), new('f', 32)), new byte[32]);
            var scans = 0;
            await using var model = new RemoteHostsViewModel(store)
            {
                Compact = compact,
                ScanInvitation = _ => Task.FromResult<(CompanionInvitation?, bool)>((++scans == 1 ? null : invitation, false)),
            };
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            await model.ScanAsync();
            Assert.Equal(0, scans);
            if (compact)
            {
                await model.ShowDevicesAsync();
                await model.DeviceActionAsync("add");
            }
            else
            {
                model.TogglePopup("devices");
                await model.Picker!.ActionCommand.ExecuteAsync("add");
            }
            Task Scan() => compact ? model.DeviceActionAsync("qr") : model.Picker!.ActionCommand.ExecuteAsync("qr");
            await Scan();
            Assert.True(model.Connected);
            Assert.False(session.Disposed);
            Assert.True(compact ? model.AddingDevice : model.Picker!.Adding);
            await Scan();
            Assert.Equal(2, scans);
            Assert.True(session.Disposed);
            Assert.True(model.Pairing && model.HasInvitation);
            Assert.Empty(model.Link);
            Assert.Equal(invitation.Host.Fingerprint, model.InvitationKey.Replace(" ", ""));
            Assert.Equal(0, store.Enrollments);
            await model.BackAsync();
            Assert.Throws<ObjectDisposedException>(() => invitation.CreateLink());
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ScannerDropsReviewIfInterruptedWhileDisconnecting(bool otherTab)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            store.Next = new Session(store.First) { OnDispose = () => { started.SetResult(); return release.Task; } };
            using var invitation = new CompanionInvitation(new(Guid.NewGuid(), new('e', 64), new('f', 32)), new byte[32]);
            await using var model = new RemoteHostsViewModel(store)
            {
                Compact = true,
                ScanInvitation = _ => Task.FromResult<(CompanionInvitation?, bool)>((invitation, false)),
            };
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            await model.ShowDevicesAsync();
            await model.DeviceActionAsync("add");
            var scan = model.DeviceActionAsync("qr");
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(model.Busy);
                if (otherTab) await model.ProfileRemovedAsync(store.First.Profile.DeviceId.ToString("D"));
                else await model.SuspendAsync();
            }
            finally { release.SetResult(); }
            await scan;
            Assert.True(model.Choosing);
            Assert.False(model.HasInvitation);
            Assert.Throws<ObjectDisposedException>(() => invitation.CreateLink());
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ScannerIgnoresLatePermissionAndDecodedResults(bool otherTab)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            using var invitation = new CompanionInvitation(store.First.Profile.Host, new byte[32]);
            var pending = new TaskCompletionSource<(CompanionInvitation?, bool)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            CancellationToken scanner = default;
            await using var model = new RemoteHostsViewModel(store)
            {
                ScanInvitation = token => { scanner = token; calls++; return pending.Task; },
            };
            await model.RefreshAsync();
            var scan = model.ScanAsync();
            await model.ScanAsync();
            Assert.Equal(1, calls);
            if (otherTab) await model.ProfileRemovedAsync(Guid.NewGuid().ToString("D"));
            else await model.SuspendAsync();
            Assert.True(scanner.IsCancellationRequested);
            pending.SetResult((invitation, false));
            await scan;
            Assert.True(model.Choosing);
            Assert.False(model.HasInvitation);
            Assert.Equal(0, store.Enrollments);
            Assert.Throws<ObjectDisposedException>(() => invitation.CreateLink());
        });

    [Fact]
    public Task ScannerOffersPasteOnlyWhenSelectedAndRespectsPrivateStorage()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory { DenyStorage = true };
            var calls = 0;
            await using var model = new RemoteHostsViewModel(store)
            {
                ScanInvitation = _ => Task.FromResult<(CompanionInvitation?, bool)>((null, ++calls > 1)),
            };
            await model.RefreshAsync();
            await model.ScanAsync();
            Assert.Equal(0, calls);
            store.DenyStorage = false;
            await model.RefreshAsync();
            await model.ScanAsync();
            Assert.True(model.Choosing);
            await model.ScanAsync();
            Assert.True(model.Pairing);
            Assert.False(model.HasInvitation);
            Assert.Empty(model.Link);
            Assert.Equal(0, store.Enrollments);
        });
}
