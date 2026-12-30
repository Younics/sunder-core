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
public sealed partial class RemoteHostsViewModelTests
{
    [Fact]
    public Task SyncDevicesOnlySavesLocalGuestLabelsAfterExplicitConsentToAnUnchangedList()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            using var temp = Sunder.Core.TestSupport.TemporaryDirectoryScope.Create("sunder-account");
            var profiles = new NativeCompanionProfiles(temp.RootPath);
            var store = new Directory();
            var linked = new RememberedHost("Linked", new(new(Guid.NewGuid(), new('d', 64), new('e', 32)), Guid.NewGuid())
                { LinkId = Guid.NewGuid() }, new('f', 64));
            store.Saved.Add(linked);
            var requests = new List<(Uri Url, byte[] Body)>();
            var hub = new CompanionHub((url, bytes, _) =>
            {
                requests.Add((url, bytes.ToArray()));
                return Task.FromResult("{\"saved\":1}"u8.ToArray());
            });
            await using var model = new RemoteHostsViewModel(store, account: new(profiles, hub));
            var response = new HubReturn(new('1', 64), null);
            var approvals = 0;
            model.Authenticate = (challenge, _) =>
            {
                approvals++;
                Assert.Equal("pairings", challenge.Purpose);
                return Task.FromResult(response);
            };
            await model.RefreshAsync();
            Assert.False(model.HasGuestPairings);
            await model.SyncDevicesAsync();
            store.Saved.Add(store.First);
            await model.RefreshAsync();
            Assert.True(model.HasGuestPairings);
            Assert.True(model.HasSyncedHosts);
            Assert.Equal(0, approvals);
            var authenticate = model.Authenticate;
            var waiting = new TaskCompletionSource<HubReturn>(TaskCreationOptions.RunContinuationsAsynchronously);
            model.Authenticate = (_, _) => waiting.Task;
            var pending = model.SyncDevicesAsync();
            Assert.Equal("Sync devices", model.Title);
            await model.BackAsync();
            waiting.SetResult(response);
            await pending;
            model.Authenticate = authenticate;
            store.Saved[1] = store.First with { Name = "Renamed" };
            await model.SyncDevicesAsync();
            Assert.Empty(requests);
            store.Unconfirmed.Add(store.Saved[1]);
            await model.SyncDevicesAsync();
            Assert.Empty(requests);
            Assert.Contains("No confirmed pairings", model.Notice);
            store.Unconfirmed.Clear();
            await model.SyncDevicesAsync();
            var request = Assert.Single(requests);
            Assert.Equal(CompanionHub.Origin + "/api/v1/remote/pairings", request.Url.AbsoluteUri);
            var json = System.Text.Json.JsonSerializer.Deserialize(request.Body, AccountJson.Strict.PairingsRequest)!;
            Assert.Equal(new PairingLabel("Renamed", store.First.Profile.Host.Fingerprint), Assert.Single(json.Pairings));
            Assert.Equal(3, approvals);
            Assert.Contains("saved in Hub", model.Notice);
            Assert.True(model.Choosing);
            Assert.Equal(store.Saved, model.Profiles.Select(p => p.Host));
            Assert.Empty(store.Connections);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task HubSignIn_CancellationDuringPreviewNeverSubmitsEnrollment(bool otherTab)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            using var temp = Sunder.Core.TestSupport.TemporaryDirectoryScope.Create("sunder-account");
            var profiles = new NativeCompanionProfiles(temp.RootPath);
            var requests = 0;
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reply = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hub = new CompanionHub((_, _, _) =>
            {
                requests++;
                started.TrySetResult();
                return reply.Task;
            });
            await using var model = new RemoteHostsViewModel(new CompanionConnections(profiles), account: new(profiles, hub));
            await model.RefreshAsync();
            model.Authenticate = (_, _) => Task.FromResult(new HubReturn(new('c', 64), null));
            var sync = model.ConnectLinkedHostsAsync();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(model.Busy);
            if (otherTab) await model.ProfileRemovedAsync(Guid.NewGuid().ToString("D"));
            else await model.BackAsync();
            reply.SetResult("{\"hosts\":[]}"u8.ToArray());
            await sync;
            Assert.Equal(1, requests);
            Assert.True(model.Choosing);
            Assert.Empty(model.Profiles);
            Assert.False(model.SigningIn);
        });

    [Fact]
    public Task InterruptedFirstEnrollmentOffersHubManagementWithoutReplayingTheRequest()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            using var temp = Sunder.Core.TestSupport.TemporaryDirectoryScope.Create("sunder-account");
            var profiles = new NativeCompanionProfiles(temp.RootPath);
            var requests = 0;
            var hub = new CompanionHub((_, _, _) => ++requests == 1
                ? Task.FromResult("{\"hosts\":[]}"u8.ToArray()) : throw new IOException());
            await using var model = new RemoteHostsViewModel(new CompanionConnections(profiles), account: new(profiles, hub));
            var dialog = new RemoteHostsWindow { DataContext = model };
            dialog.Show();
            try
            {
                Uri? opened = null;
                model.LaunchHub = url => { opened = url; return Task.FromResult(true); };
                model.Authenticate = (_, _) => Task.FromResult(new HubReturn(new('c', 64), null));
                await model.ConnectLinkedHostsAsync();
                Assert.Contains("Check your devices", model.Notice);
                Assert.False(model.HasSyncedHosts);
                dialog.UpdateLayout();
                var manage = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(),
                    button => button.IsEffectivelyVisible && button.Content as string == "Manage in Hub");
                Assert.Same(model.OpenHubCommand, manage.Command);
                await model.OpenHubAsync();
                Assert.Equal(HubChallenge.Management, opened);
                Assert.Equal(2, requests);
            }
            finally { dialog.Close(); }
        });

    [Fact]
    public Task HubSignInOpensTheBrowserWithoutAFormAndDiscardsLateReturns()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            using var temp = Sunder.Core.TestSupport.TemporaryDirectoryScope.Create("sunder-account");
            var profiles = new NativeCompanionProfiles(temp.RootPath);
            var requests = 0;
            var sessions = 0;
            var hub = new CompanionHub((url, _, _) =>
            {
                Assert.Equal(CompanionHub.Origin + "/api/v1/remote/connect", url.AbsoluteUri);
                requests++;
                return Task.FromResult("{\"hosts\":[]}"u8.ToArray());
            });
            await using var model = new RemoteHostsViewModel(new CompanionConnections(profiles, (_, _) =>
            {
                sessions++;
                throw new InvalidOperationException();
            }), account: new(profiles, hub));
            var dialog = new RemoteHostsWindow { DataContext = model };
            dialog.Show();
            try
            {
                await model.RefreshAsync();
                HubChallenge? launched = null;
                var returned = new TaskCompletionSource<HubReturn>(TaskCreationOptions.RunContinuationsAsynchronously);
                model.Authenticate = (challenge, _) => { launched = challenge; return returned.Task; };
                var signIn = model.ConnectLinkedHostsAsync();
                Assert.True(model.SigningIn);
                Assert.True(model.CanCancel);
                Assert.False(model.Choosing);
                Assert.Equal(CompanionHub.Origin + "/remote?purpose=device&challenge=" + launched!.Digest, launched.Address.AbsoluteUri);
                await ManagementWindowAssert.CheckLayoutsAsync(dialog, () =>
                {
                    Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<TextBox>(), t => t.IsEffectivelyVisible);
                    Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<Button>(),
                        t => t.IsEffectivelyVisible && t.Content as string == "Pair device");
                }, "sign-in");
                await model.SuspendAsync();
                returned.SetResult(new(new('c', 64), null));
                await signIn;
                Assert.True(model.Choosing);
                Assert.True(launched.Expired);
                Assert.Equal(0, requests);
                model.Authenticate = (_, _) => Task.FromResult(new HubReturn("123456", null));
                await model.ConnectLinkedHostsAsync();
                Assert.Equal(0, requests);
                model.Authenticate = (_, _) => Task.FromResult(new HubReturn(new('c', 64), null));
                await model.ConnectLinkedHostsAsync();
                Assert.Equal(2, requests);
                Assert.True(model.Choosing);
                Assert.Contains("No Hosts linked", model.Notice);
                Assert.False(model.SigningIn);
                Assert.Equal(0, sessions);
            }
            finally { dialog.Close(); }
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ProfileSignInPreservesTheWorkspaceAndIgnoresReturnsAfterLeavingProfile(bool compact)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            using var temp = Sunder.Core.TestSupport.TemporaryDirectoryScope.Create("sunder-connected");
            var profiles = new NativeCompanionProfiles(temp.RootPath);
            var requests = 0;
            var hub = new CompanionHub((_, _, _) =>
            {
                requests++;
                return Task.FromResult("{\"hosts\":[]}"u8.ToArray());
            });
            var store = new Directory();
            var session = store.Next = new Session(store.First);
            store.Saved.Add(store.First);
            await using var model = new RemoteHostsViewModel(store, account: new(profiles, hub)) { Compact = compact };
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            await model.NavigateAsync("profile");
            var response = new TaskCompletionSource<HubReturn>(TaskCreationOptions.RunContinuationsAsynchronously);
            model.Authenticate = (_, _) => response.Task;
            var signIn = model.ConnectLinkedHostsAsync();
            Assert.True(model.SigningIn);
            Assert.True(model.Connected);
            Assert.True(model.ShowHome);
            await model.NavigateAsync("settings");
            Assert.False(model.SigningIn);
            response.SetResult(new(new('d', 64), null));
            await signIn;
            Assert.Equal(0, requests);
            Assert.True(model.OnSettings);
            Assert.False(session.Disposed);
            await model.NavigateAsync("profile");
            model.Authenticate = (_, _) => Task.FromResult(new HubReturn(new('d', 64), null));
            // A changed local directory must fail before any exchange.
            store.Saved.Clear();
            await model.ConnectLinkedHostsAsync();
            Assert.Equal(0, requests);
            Assert.True(model.OnProfile);
            Assert.True(model.Connected);
            Assert.False(model.SigningIn);
            Assert.Empty(session.Updates);
            Assert.Single(model.Views, v => v.Primary && v.Name == "Conversation");
            Assert.False(session.Disposed);
        });

    [Fact]
    public Task PairingUsesOnlyTheLinkAndKeepsFingerprintsAvailableInDetails()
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
                await ManagementWindowAssert.CheckLayoutsAsync(dialog, () =>
                {
                    Assert.Equal("Waiting for approval", model.Title);
                    Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<TextBox>(), t => t.IsEffectivelyVisible);
                    Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<SelectableTextBlock>(), b => b.IsEffectivelyVisible);
                    Assert.Single(dialog.GetVisualDescendants().OfType<Expander>(),
                        e => e.IsEffectivelyVisible && !e.IsExpanded && e.Header as string == "Connection details");
                }, "waiting");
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
            var session = new Session(store.First);
            store.Admission.SetResult(session);
            await model.PairAsync();
            Assert.Equal(1, store.Enrollments);
            Assert.Equal(("Host " + store.First.Profile.Host.Id.ToString("N")[..6], "Desktop"), store.Names);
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
    public Task PackagePagesFollowActivityAndDiscardOldRangesAfterRemovalAndReconnect()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            await using var model = new RemoteHostsViewModel(store);
            await model.RefreshAsync();
            var session = store.Next = new Session(store.First);
            var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var readingLast = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var change = new TaskCompletionSource<RuntimeCompanionPackagePage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = new TaskCompletionSource<RuntimeCompanionPackagePage>(TaskCreationOptions.RunContinuationsAsynchronously);
            const int size = RuntimeCompanionPackagePage.PageSize;
            var instance = session.Snapshot.RuntimeInstanceId;
            var rows = Enumerable.Range(0, size + 1).Select(i => new RuntimeCompanionPackage($"studio.{i}", $"Studio {i}",
                "1.2.3", new string('a', 64), i == 0 ? PackageReadinessState.NeedsConfiguration : PackageReadinessState.Ready, true)).ToArray();
            var reads = 0;
            session.ReadPage = page =>
            {
                if (++reads == 3)
                {
                    readingLast.TrySetResult();
                    return pending.Task;
                }
                return Task.FromResult(new RuntimeCompanionPackagePage(instance, 1, reads, RuntimeBootstrapState.Ready,
                    true, page, rows.Length, rows.Skip(page * size).Take(size).ToArray()));
            };
            session.WaitPage = (after, token) =>
            {
                if (after.SequenceId == 2) return change.Task.WaitAsync(token);
                if (after.SequenceId == 3)
                {
                    Assert.Equal(0, after.Page);
                    return Task.FromResult(new RuntimeCompanionPackagePage(instance, 3, 4, RuntimeBootstrapState.Ready,
                        false, 0, rows.Length, rows.Take(size).ToArray()));
                }
                if (after.SequenceId == 4) refreshed.TrySetResult();
                return new TaskCompletionSource<RuntimeCompanionPackagePage>().Task.WaitAsync(token);
            };
            var dialog = new RemoteHostsWindow(model);
            dialog.Show();
            try
            {
                await model.ConnectAsync(Assert.Single(model.Profiles));
                model.ShowPackages();
                var first = model.Catalog!;
                Assert.True(first.HasNext);
                Assert.False(first.HasPrevious);
                Assert.NotEmpty(first.Activity);
                Assert.Equal("Needs configuration", first.Rows[0].Status);
                await ManagementWindowAssert.CheckLayoutsAsync(dialog, state: "packages");
                await model.NextPageAsync(first);
                Assert.True(model.Catalog!.HasPrevious);
                Assert.Equal($"Studio {size}", Assert.Single(model.Catalog.Rows).Name);
                // Remove the last package then restore it. Returning to the same
                // page must never re-enable a button from the previous generation.
                change.SetResult(new(instance, 2, 3, RuntimeBootstrapState.Ready, false, 0, size, rows.Take(size).ToArray()));
                await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Empty(model.Catalog.Activity);
                Assert.False(model.Catalog.HasPrevious);
                await model.NextPageAsync(first);
                Assert.Equal(2, reads);
                var reading = model.NextPageAsync(model.Catalog);
                await readingLast.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(3, reads);
                await model.BackAsync();
                Assert.Null(model.Catalog);
                store.Next = new Session(store.First);
                await model.ConnectAsync(Assert.Single(model.Profiles));
                pending.SetResult(new(instance, 3, 5, RuntimeBootstrapState.Ready, true, 1, rows.Length, [rows[^1]]));
                await reading;
                Assert.True(model.Connected);
                Assert.False(model.ShowingPackages);
                Assert.Empty(model.Catalog!.Rows);
                Assert.Empty(model.Catalog.Activity);
            }
            finally { dialog.Close(); }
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

    private sealed class Directory : ICompanionLoopback
    {
        public ICompanionAssetStore? Assets { get; init; }
        internal readonly RememberedHost First = new("Office", new(new(Guid.NewGuid(), new('a', 64), new('b', 32)), Guid.NewGuid()), new('c', 64));
        internal List<RememberedHost> Saved { get; } = [];
        internal TaskCompletionSource<IRemoteSession> Admission { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Session? Next;
        internal int Enrollments;
        internal (string Host, string Device) Names;
        internal bool DenyStorage;
        internal readonly HashSet<RememberedHost> Local = [];
        internal readonly HashSet<RememberedHost> Unconfirmed = [];
        internal readonly List<RememberedHost> Connections = [];
        internal Func<IReadOnlyList<RememberedHost>, CancellationToken, Task<RememberedHost?>> Find = (_, _) =>
            throw new InvalidOperationException("Unexpected local discovery.");
        public Task<RememberedHost?> FindLocalAsync(IReadOnlyList<RememberedHost> saved, CancellationToken token)
            => Find(saved, token);
        public bool IsLocal(RememberedHost host) => Local.Contains(host);
        public Task SetLocalAsync(RememberedHost host, bool local)
        {
            if (DenyStorage) throw new IOException();
            if (local) Local.Add(host);
            else Local.Remove(host);
            return Task.CompletedTask;
        }
        internal Func<Task<RememberedHost[]>>? ReadProfiles;
        internal Func<RememberedHost, CancellationToken, Task<bool>> Probe = (_, _) => Task.FromResult(true);

        public Task<bool> CheckReadyAsync(RememberedHost host, CancellationToken token) => Probe(host, token);
        public Task<RememberedHost[]> ListAsync(CancellationToken token) => DenyStorage
            ? throw new UnauthorizedAccessException("sensitive-marker") : ReadProfiles?.Invoke() ?? Task.FromResult(Saved.ToArray());
        public Task<RememberedHost[]> ConfirmedGuestsAsync(RememberedHost[] expected, CancellationToken token)
        {
            Assert.Equal(Saved, expected);
            return Task.FromResult(expected.Where(h => h.Profile.LinkId is null && !Unconfirmed.Contains(h)).ToArray());
        }
        public Task ForgetAsync(RememberedHost host, CancellationToken token)
        {
            Saved.Remove(host);
            return Task.CompletedTask;
        }
        public Task<IRemoteSession> PairAsync(CompanionInvitation invitation, string hostName, string deviceName,
            Action<RememberedHost> staged, CancellationToken token)
        {
            Enrollments++;
            Names = (hostName, deviceName);
            Saved.Add(First);
            staged(First);
            return Admission.Task;
        }
        public Task<IRemoteSession> ConnectAsync(RememberedHost host, CancellationToken token)
        {
            Connections.Add(host);
            return Task.FromResult<IRemoteSession>(Next?.Host == host ? Next! : throw new InvalidDataException());
        }
    }

    private sealed class Session(RememberedHost host) : IRemoteSession
    {
        public RememberedHost Host => host;
        public CancellationToken ConnectionClosed { get; init; }
        internal bool IgnoreCancellation;
        internal bool Disposed;
        internal Func<Task>? OnDispose;
        internal int Reads;
        private int _waits;
        internal readonly List<RuntimeShellNavigationUpdate> Updates = [];
        internal readonly TaskCompletionSource FirstUpdate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<RuntimeShellNavigationSnapshot> Change = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ObservedAgain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<RuntimeShellNavigationCommit> Receipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal RuntimeShellNavigationSnapshot Snapshot = new(host.Profile.Host.Id, 1, 1, Guid.NewGuid(),
            new(new("agent", "Workspace"), new("agent", "Conversation"), PrimaryViewId: "Conversation"));
        internal Func<int, Task<RuntimeCompanionPackagePage>>? ReadPage;
        internal Func<RuntimeCompanionMenuRequest, Task<RuntimeCompanionMenuPage>>? Menu { get; set; }
        internal Func<RuntimeCompanionManagementRequest, Task<RuntimeCompanionManagementResult>>? Management { get; set; }
        internal Func<RuntimeCompanionManagementRequest, Task<RuntimeCompanionManagementResult>>? Fields { get; set; }
        public Task<RuntimeCompanionManagementResult> ManageAsync(RuntimeCompanionManagementRequest request, CancellationToken token)
            => CompanionSettingRules.Operation(request.Operation)
                ? Fields?.Invoke(request) ?? throw new CompanionRequestException(CompanionMessage.Unsupported)
                : Management?.Invoke(request) ?? throw new InvalidOperationException("Unexpected management request.");
        public Task<RuntimeCompanionMenuPage> ReadMenuAsync(RuntimeCompanionMenuRequest request, CancellationToken token)
            => Menu?.Invoke(request) ?? Task.FromResult(new RuntimeCompanionMenuPage(request, 0, [], default));
        internal Func<RuntimeCompanionPackagePage, CancellationToken, Task<RuntimeCompanionPackagePage>>? WaitPage;
        public Task<RuntimeCompanionPackagePage> ReadPackagesAsync(Guid instance, int page, CancellationToken token)
        {
            Assert.Equal(Snapshot.RuntimeInstanceId, instance);
            return ReadPage?.Invoke(page) ?? Task.FromResult(new RuntimeCompanionPackagePage(
                instance, 1, 1, RuntimeBootstrapState.Ready, false, 0, 0, []));
        }
        public Task<RuntimeCompanionPackagePage> WaitPackagesAsync(RuntimeCompanionPackagePage after, CancellationToken token)
            => WaitPage?.Invoke(after, token) ?? new TaskCompletionSource<RuntimeCompanionPackagePage>().Task.WaitAsync(token);
        internal Func<RuntimeBrowserPageRequest, RuntimeBrowserPage>? Metadata;
        internal Func<RuntimeBrowserChunkRequest, RuntimeBrowserChunk>? Range;
        public bool CanPrepare { get; set; } = true;
        public int DownloadWindow { get; set; } = 1;
        public bool? ZlibRanges { get; set; } = false;
        internal Func<RuntimeBrowserChunkRequest, CancellationToken, Task<RuntimeBrowserChunk>>? ReadRange;
        internal Func<RuntimeBrowserServiceFrame, CancellationToken, Task<RuntimeBrowserServiceFrame>>? Service { get; set; }
        public Task<RuntimeBrowserServiceFrame> ExchangeAsync(RuntimeBrowserServiceFrame request, CancellationToken token)
            => Service?.Invoke(request, token) ?? throw new InvalidOperationException("Unexpected service request.");
        public Task<RuntimeBrowserPage> ReadBrowserPageAsync(RuntimeBrowserPageRequest request, CancellationToken token)
            => Task.FromResult(Metadata?.Invoke(request) ?? throw new InvalidOperationException("Unexpected presentation."));
        public Task<RuntimeBrowserChunk> ReadBrowserChunkAsync(RuntimeBrowserChunkRequest request, CancellationToken token)
            => ReadRange?.Invoke(request, token)
                ?? Task.FromResult(Range?.Invoke(request) ?? throw new InvalidOperationException("Unexpected download."));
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
            FirstUpdate.TrySetResult();
            return Receipt.Task;
        }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return OnDispose is null ? ValueTask.CompletedTask : new(OnDispose());
        }
    }
}
