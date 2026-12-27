using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sunder.App.Tests.TestSupport;
using Sunder.App.ViewModels;
using Sunder.App.Views;
using Sunder.Companions;
using Sunder.Runtime.Contracts;
using Xunit;

namespace Sunder.App.Tests;

[Collection(HeadlessAppCollection.Name)]
public sealed class RemoteHostsViewModelTests
{
    [Fact]
    public Task PairingMasksAndClearsTheLinkThenChecksBothFingerprintsBeforeAdmission()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            await using var model = new RemoteHostsViewModel(store);
            var dialog = new RemoteHostsWindow(model);
            dialog.Show();
            try
            {
                model.Add();
                model.HostName = store.First.Name;
                model.DeviceName = "Studio laptop";
                model.Link = "https://wrong.example/#pair-v1.sensitive-marker";
                await model.PairAsync();
                Assert.Empty(model.Link);
                Assert.True(model.Pairing);
                Assert.Equal(0, store.Enrollments);
                Assert.DoesNotContain("sensitive-marker", model.Notice);

                using var invite = new CompanionInvitation(store.First.Profile.Host, new byte[32]);
                model.Link = invite.CreateLink();
                await ManagementWindowAssert.CheckLayoutsAsync(dialog, () =>
                {
                    var field = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>(), t => t.Text == model.Link);
                    Assert.NotEqual('\0', field.PasswordChar);
                    Assert.False(field.IsUndoEnabled);
                }, "enter");
                var pairing = model.PairAsync();
                await WaitForUiAsync();
                Assert.True(model.Verifying);
                Assert.Empty(model.Link);
                Assert.False(model.Connected);
                Assert.Equal(store.First.DeviceFingerprint, model.Selected!.DeviceKey.Replace(" ", ""));
                Assert.Equal(store.First.Profile.Host.Fingerprint, model.Selected.HostKey.Replace(" ", ""));
                await ManagementWindowAssert.CheckLayoutsAsync(dialog, state: "compare");
                var session = new Session(store.First);
                store.Admission.SetResult(session);
                await pairing;
                Assert.True(model.Connected);
                Assert.Equal("Conversation", model.Views.Single(v => v.Primary).Name);
                await ManagementWindowAssert.CheckLayoutsAsync(dialog, state: "selection");
                await model.BackAsync();
                Assert.True(session.Disposed);
                Assert.True(model.Choosing);
                Assert.Empty(model.Views);
                await ManagementWindowAssert.CheckLayoutsAsync(dialog, state: "saved");
                model.Add();
                model.HostName = "Duplicate";
                model.DeviceName = "Other";
                model.Link = invite.CreateLink();
                await model.PairAsync();
                Assert.Equal(1, store.Enrollments);
                Assert.Empty(model.Link);
                await model.BackAsync();
                var saved = Assert.Single(model.Profiles);
                model.ReviewForget(saved);
                Assert.True(model.Reviewing);
                Assert.Single(store.Saved);
                await model.ForgetAsync();
                Assert.Empty(store.Saved);
                Assert.Empty(model.Profiles);
            }
            finally { dialog.Close(); }
        });

    [Fact]
    public Task InvitationLaunchDoesNotDialOrBindTheSecretAndForgettingOnlyRetiresTheMatchingSession()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            await using var model = new RemoteHostsViewModel(store);
            using var invitation = new CompanionInvitation(store.First.Profile.Host, new byte[32]);
            store.DenyStorage = true;
            await model.RefreshAsync();
            model.Add();
            model.OfferInvitation(invitation.CreateLink());
            Assert.True(model.Choosing);
            Assert.True(model.StorageUnavailable);
            Assert.False(model.HasInvitation);
            Assert.DoesNotContain("sensitive-marker", model.Notice);
            store.DenyStorage = false;
            await model.RefreshAsync();
            Assert.False(model.StorageUnavailable);
            Assert.Empty(model.Notice);
            Assert.False(model.HasInvitation);
            model.OfferInvitation(invitation.CreateLink() + "extra");
            Assert.True(model.Choosing);
            Assert.DoesNotContain("pair-v1", model.Notice);
            model.OfferInvitation(invitation.CreateLink());
            Assert.True(model.HasInvitation);
            Assert.Empty(model.Link);
            Assert.Equal(store.First.Profile.Host.Fingerprint, model.InvitationKey.Replace(" ", ""));
            await model.SuspendAsync();
            Assert.True(model.Choosing);
            Assert.False(model.HasInvitation);
            Assert.Empty(model.InvitationKey);
            Assert.Equal(0, store.Enrollments);

            model.OfferInvitation(invitation.CreateLink());
            model.DeviceName = "Phone";
            model.HostName = store.First.Name;
            var session = new Session(store.First);
            store.Admission.SetResult(session);
            await model.PairAsync();
            Assert.Equal(1, store.Enrollments);
            Assert.False(model.HasInvitation);
            Assert.True(model.Connected);
            await model.ProfileRemovedAsync(Guid.NewGuid().ToString("D"));
            Assert.False(session.Disposed);
            store.Saved.Clear();
            await model.ProfileRemovedAsync(store.First.Profile.DeviceId.ToString("D"));
            Assert.True(session.Disposed);
            Assert.Contains("Pair again", model.Notice);
            Assert.True(model.Choosing);
            Assert.Empty(model.Profiles);
            Assert.Empty(model.Views);
        });

    [Fact]
    public Task InterruptedEnrollmentOnlyResumesTheSavedProfileAndNeverAcceptsALateAdmission()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            await using var model = new RemoteHostsViewModel(store);
            model.Add();
            using var invitation = new CompanionInvitation(store.First.Profile.Host, new byte[32]);
            model.Link = invitation.CreateLink();
            model.HostName = store.First.Name;
            model.DeviceName = "Laptop";
            var pairing = model.PairAsync();
            await model.BackAsync();
            var admitted = new Session(store.First);
            store.Next = admitted;
            await model.ConnectAsync(Assert.Single(model.Profiles));
            var old = new Session(store.First);
            store.Admission.SetResult(old);
            await pairing;
            Assert.True(old.Disposed);
            Assert.False(admitted.Disposed);
            Assert.Equal(1, store.Enrollments);
            Assert.True(model.Connected);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            model.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(model.Busy) && !model.Busy && model.Choosing && admitted.Disposed)
                    closed.TrySetResult();
            };
            admitted.Change.SetException(new IOException("sensitive host data"));
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(model.Choosing);
            Assert.True(admitted.Disposed);
            Assert.DoesNotContain("sensitive", model.Notice);
            Assert.Empty(model.Views);
            Assert.Null(model.Selected);
        });

    [Fact]
    public Task ReturningToTheSameHostDropsOldClicksObservationsAndCompletions()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var second = new RememberedHost("Lab", new(new(Guid.NewGuid(), new('d', 64), new('e', 32)), Guid.NewGuid()), new('f', 64));
            store.Saved.AddRange([store.First, second]);
            await using var model = new RemoteHostsViewModel(store);
            await model.RefreshAsync();
            var first = store.Next = new Session(store.First) { IgnoreCancellation = true };
            await model.ConnectAsync(model.Profiles[0]);
            var staleView = model.Views.Single(v => !v.Primary);
            var edit = model.FocusAsync(staleView);
            var request = Assert.Single(first.Updates);
            await model.BackAsync();
            var middle = store.Next = new Session(second);
            await model.ConnectAsync(model.Profiles[1]);
            Assert.True(first.Disposed);
            Assert.Equal(second, model.Selected!.Host);
            await model.BackAsync();
            var current = store.Next = new Session(store.First);
            await model.ConnectAsync(model.Profiles[0]);
            Assert.True(middle.Disposed);
            first.Change.SetResult(first.Snapshot with { Revision = 8, Navigation = new() });
            first.Receipt.SetResult(new(request.MutationId, 2, first.Snapshot with
                { Revision = 2, Navigation = request.Navigation, LastMutationId = request.MutationId }));
            await edit;
            await WaitForUiAsync();
            await model.FocusAsync(staleView);
            Assert.Empty(current.Updates);
            Assert.Equal("Conversation", model.Views.Single(v => v.Primary).Name);
            Assert.Equal(store.First, model.Selected!.Host);
            Assert.False(model.Editing);
            Assert.True(model.Connected);
        });

    [Fact]
    public Task ConcurrentSelectionWinsAgainstAnOlderReceiptAndAnUncertainEditIsReadOnce()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            await using var model = new RemoteHostsViewModel(store);
            await model.RefreshAsync();
            var session = store.Next = new Session(store.First);
            await model.ConnectAsync(Assert.Single(model.Profiles));
            var edit = model.FocusAsync(model.Views.Single(v => !v.Primary));
            var sent = Assert.Single(session.Updates);
            Assert.Equal(session.Snapshot.Navigation with { PrimaryViewId = "Workspace" }, sent.Navigation);
            var newer = session.Snapshot with { Revision = 3, SequenceId = 7, LastMutationId = Guid.NewGuid() };
            session.Change.SetResult(newer);
            await session.ObservedAgain.Task.WaitAsync(TimeSpan.FromSeconds(5));
            session.Receipt.SetResult(new(sent.MutationId, 2, session.Snapshot with
                { Revision = 2, Navigation = sent.Navigation, LastMutationId = sent.MutationId }));
            await edit;
            Assert.Equal("Conversation", model.Views.Single(v => v.Primary).Name);
            session.Snapshot = newer with { Revision = 4, LastMutationId = Guid.NewGuid(), Navigation = sent.Navigation };
            session.Receipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Receipt.SetException(new IOException("private"));
            await model.FocusAsync(model.Views.Single(v => !v.Primary));
            Assert.Equal(2, session.Reads);
            Assert.Equal(2, session.Updates.Count);
            Assert.Equal(3, session.Updates.Last().ExpectedRevision);
            Assert.Equal("Workspace", model.Views.Single(v => v.Primary).Name);
            Assert.DoesNotContain("private", model.Notice);
        });

    private static async Task WaitForUiAsync()
        => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

    private sealed class Directory : ICompanionConnections
    {
        internal readonly RememberedHost First = new("Office", new(new(Guid.NewGuid(), new('a', 64), new('b', 32)), Guid.NewGuid()), new('c', 64));
        internal List<RememberedHost> Saved { get; } = [];
        internal TaskCompletionSource<IRemoteSession> Admission { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Session? Next;
        internal int Enrollments;
        internal bool DenyStorage;

        public Task<RememberedHost[]> ListAsync(CancellationToken token) => DenyStorage
            ? throw new UnauthorizedAccessException("sensitive-marker") : Task.FromResult(Saved.ToArray());
        public Task ForgetAsync(RememberedHost host, CancellationToken token)
        {
            Saved.Remove(host);
            return Task.CompletedTask;
        }
        public Task<IRemoteSession> PairAsync(CompanionInvitation invitation, string hostName, string deviceName,
            Action<RememberedHost> staged, CancellationToken token)
        {
            Enrollments++;
            Saved.Add(First);
            staged(First);
            return Admission.Task;
        }
        public Task<IRemoteSession> ConnectAsync(RememberedHost host, CancellationToken token)
            => Task.FromResult<IRemoteSession>(Next!.Host == host ? Next : throw new InvalidDataException());
    }

    private sealed class Session(RememberedHost host) : IRemoteSession
    {
        public RememberedHost Host => host;
        internal bool IgnoreCancellation;
        internal bool Disposed;
        internal int Reads;
        private int _waits;
        internal readonly List<RuntimeShellNavigationUpdate> Updates = [];
        internal readonly TaskCompletionSource<RuntimeShellNavigationSnapshot> Change = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ObservedAgain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<RuntimeShellNavigationCommit> Receipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal RuntimeShellNavigationSnapshot Snapshot = new(host.Profile.Host.Id, 1, 1, Guid.NewGuid(),
            new(new("agent", "Workspace"), new("agent", "Conversation"), PrimaryViewId: "Conversation"));
        public Task<RuntimeShellNavigationSnapshot> ReadAsync(CancellationToken token)
        {
            Reads++;
            return Task.FromResult(Snapshot);
        }
        public Task<RuntimeShellNavigationSnapshot> WaitAsync(RuntimeShellNavigationSnapshot after, CancellationToken token)
        {
            if (++_waits == 1) return IgnoreCancellation ? Change.Task : Change.Task.WaitAsync(token);
            ObservedAgain.SetResult();
            return new TaskCompletionSource<RuntimeShellNavigationSnapshot>().Task.WaitAsync(token);
        }
        public Task<RuntimeShellNavigationCommit> UpdateAsync(RuntimeShellNavigationUpdate update, CancellationToken token)
        {
            Updates.Add(update);
            return Receipt.Task;
        }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
