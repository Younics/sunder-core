using Avalonia;
using Avalonia.Controls;
using Sunder.App.Tests.TestSupport;
using Sunder.App.ViewModels;
using Sunder.App.Views;
using Sunder.Companions;
using Sunder.Runtime.Contracts;
using Xunit;

namespace Sunder.App.Tests;

public sealed partial class RemoteHostsViewModelTests
{
    [Fact]
    public Task CompactDrawerDefersSharedSelectionUntilDismissedAndPreservesAnEmptyStrip()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            var layout = new Layout();
            var session = store.Next = MenuSession(store.First);
            var surfaces = new List<Surface>();
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                surfaces.Add(new());
                return surfaces[^1];
            }, layout) { Compact = true };
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            foreach (var pin in model.Pins) model.TogglePin(pin);
            model.Compact = false;
            model.Compact = true;
            Assert.Empty(model.Pins);
            model.ToggleDrawer();
            var target = model.MenuViews.Last();
            session.Change.SetResult(session.Snapshot with
            {
                Revision = 2,
                Navigation = new(RightTop: target.Key, PrimaryViewId: target.Key.ViewId),
            });
            await session.ObservedAgain.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(surfaces);
            model.Dismiss();
            await WaitForUiAsync();
            var surface = Assert.Single(surfaces);
            Assert.Equal(Home, surface.View);
            Assert.True(surface.Revealed);
            Assert.True(target.Current);
            Assert.Empty(session.Updates);
        });

    [Fact]
    public void InvalidSavedLayoutsDoNotSupplyMenuOrProfileData()
    {
        Assert.Same(CompanionLayout.Empty, CompanionLayout.Parse("{"));
        Assert.Same(CompanionLayout.Empty, CompanionLayout.Parse("""{"Name":"bad\nname"}"""));
        var pin = new RuntimeShellView("example", "example.main");
        foreach (var value in new CompanionLayout[]
        {
            new("Test", [pin, pin]), new("Test", [new("other", pin.ViewId)]),
            new("Test", [null!]), new("Test", Enumerable.Repeat(pin, 65).ToArray()),
        }) Assert.Same(CompanionLayout.Empty, CompanionLayout.Parse(value.Serialize()));
        Assert.Null(CompanionLayout.Parse(new CompanionLayout("Test", [], new byte[20481]).Serialize()).Photo);
    }

    [Fact]
    public Task CompactMenuResolvesEveryPageAndNeverTreatsAStoredPinAsAnActivationGrant()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            var layout = new Layout();
            var session = store.Next = MenuSession(store.First);
            var inspected = 0;
            session.Metadata = request => { inspected++; return Page(request); };
            var surfaces = new List<Surface>();
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                surfaces.Add(new());
                return surfaces[^1];
            }, layout) { Compact = true };
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            Assert.True(model.ShowHome);
            Assert.False(model.ShowStandard);
            Assert.Equal(9, model.MenuViews.Count);
            Assert.Equal(5, model.Pins.Count);
            Assert.Equal("studio", Assert.Single(model.StackPackages).Key.PackageId);
            // Only studio's verified inventory actually contains the menu's
            // view IDs. The eight other rows (including every pin) fail closed.
            await model.Preparation;
            Assert.Empty(surfaces);
            var inspectedBeforePinning = inspected;
            Assert.True(inspectedBeforePinning >= 9);
            var home = model.MenuViews.Last();
            var settings = Assert.Single(model.PackageSettings);
            model.ToggleDrawer();
            model.EditPinsCommand.Execute(null);
            await model.SelectViewAsync(home);
            model.TogglePin(settings);
            Assert.Equal(6, model.Pins.Count);
            Assert.Same(home, model.Pins.Last());
            Assert.True(model.DrawerOpen);
            Assert.Equal(inspectedBeforePinning, inspected);
            model.Dismiss();
            await model.SelectViewAsync(settings);
            Assert.False(model.DrawerOpen);
            var editor = Assert.Single(surfaces);
            Assert.Equal(Settings, editor.View);
            Assert.True(editor.Revealed);
            Assert.Empty(session.Updates);
            await model.NavigateAsync("profile");
            Assert.True(editor.Covered);
            Assert.Equal(0, editor.Disposals);
            model.NameDraft = "Morgan Lee";
            model.SaveProfileCommand.Execute(null);
            Assert.Equal("ML", model.Initials);
            model.Compact = false;
            Assert.True(model.WideConnected && model.ShowHome && model.OnProfile);
            Assert.False(model.ShowStandard);
            Assert.Empty(model.Pins);
            model.Compact = true;
            Assert.Equal(6, model.Pins.Count);
            Assert.Equal("Morgan Lee", model.ProfileName);
            model.ReloadMenuCommand.Execute(null);
            var priorCount = inspected;
            await model.SelectViewAsync(home);
            model.TogglePin(home);
            Assert.Equal(6, model.Pins.Count);
            Assert.Equal(priorCount, inspected);
            var active = model.Pins.Last();
            var opening = model.SelectViewAsync(active);
            var surface = Assert.Single(surfaces, s => s.View == Home);
            var update = Assert.Single(session.Updates);
            Assert.Equal(active.Key, update.Navigation.RightTop);
            session.Receipt.SetResult(new(update.MutationId, 2, session.Snapshot with
            {
                Revision = 2, Navigation = update.Navigation, LastMutationId = update.MutationId,
            }));
            await opening;
            Assert.True(surface.Revealed && active.Current);
            Assert.False(model.PackagesSelected);
            Assert.DoesNotContain(model.Catalog!.Rows, p => p.Package.PackageId == active.Key.PackageId);
            await model.BackAsync();
            Assert.Empty(model.Pins);
            Assert.False(model.ShowHome);
            Assert.All(surfaces, item => Assert.Equal(1, item.Disposals));
            model.ReviewForget(Assert.Single(model.Profiles));
            await model.ForgetAsync();
            Assert.Empty(layout.Saved);
        });

    [Fact]
    public Task SwitchingDevicesRejectsOldMenuRepliesAndClicksIncludingReconnectionToTheFirstDevice()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var lab = new RememberedHost("Lab", new(new(Guid.NewGuid(), new('d', 64), new('e', 32)), Guid.NewGuid()), new('f', 64));
            store.Saved.AddRange([store.First, lab]);
            var layout = new Layout();
            await using var model = new RemoteHostsViewModel(store, layout: layout) { Compact = true };
            var office = store.Next = MenuSession(store.First);
            await model.RefreshAsync();
            await model.ConnectAsync(model.Profiles[0]);
            var old = model.Pins[0];
            model.TogglePin(old);
            Assert.Equal(4, model.Pins.Count);
            var delayed = new TaskCompletionSource<RuntimeCompanionMenuPage>(TaskCreationOptions.RunContinuationsAsynchronously);
            office.Menu = _ => delayed.Task;
            model.ReloadMenuCommand.Execute(null);
            await model.ShowDevicesAsync();
            var click = Assert.Single(model.Picker!.Rows, row => !row.Selected);
            Assert.Equal("Available", click.Availability);
            store.Next = MenuSession(lab);
            await model.Picker.SelectCommand.ExecuteAsync(click);
            Assert.True(office.Disposed);
            Assert.Equal(5, model.Pins.Count);
            Assert.Equal("Lab", model.Selected!.Name);
            delayed.SetResult(new(new(office.Snapshot.RuntimeInstanceId, 1, 0), 0, [], default));
            await WaitForUiAsync();
            Assert.Equal(9, model.MenuViews.Count);
            store.Probe = (_, _) => Task.FromResult(false);
            await model.ShowDevicesAsync();
            var other = Assert.Single(model.Picker!.Rows, row => !row.Selected);
            Assert.Equal("Runtime stopped", other.Availability);
            await model.Picker.SelectCommand.ExecuteAsync(click);
            Assert.True(model.DevicesOpen);
            Assert.Equal("Lab", model.Selected.Name);
            store.Next = MenuSession(store.First);
            await model.Picker.SelectCommand.ExecuteAsync(other);
            model.TogglePin(old);
            Assert.Equal(4, model.Pins.Count);
            Assert.DoesNotContain(model.Pins, row => row.Key == old.Key);
            await model.ShowDevicesAsync();
            await model.Picker!.ActionCommand.ExecuteAsync("add");
            await model.Picker.ActionCommand.ExecuteAsync("qr");
            Assert.True(model.Picker.Scanning);
            model.Dismiss();
            Assert.True(model.Picker.Adding);
            await model.Picker.ActionCommand.ExecuteAsync("link");
            Assert.True(model.Pairing && !model.Connected && !model.DrawerOpen);
        });

    [Theory]
    [InlineData(320, 568)]
    [InlineData(390, 844)]
    [InlineData(660, 360)]
    [InlineData(862, 1205)]
    public Task PushReservesTheWholePageAtEveryPosition(int width, int height)
        => HeadlessAppCollection.DispatchAsync(() =>
        {
            var panel = new CompanionPushPanel { Children = { new Border(), new Border(), new Border() }, UseLayoutRounding = false };
            var size = new Size(width, height);
            panel.Measure(size);
            foreach (var progress in new[] { 0, .45, 1 })
            {
                panel.Move(progress);
                panel.Arrange(new Rect(size));
                var expected = Math.Min(332, width * .81) * progress;
                Assert.InRange(Math.Abs(panel.Children[0].Bounds.Right - expected), 0, 1);
                Assert.InRange(Math.Abs(panel.Children[1].Bounds.X - expected), 0, 1);
                Assert.Equal(size, panel.Children[1].Bounds.Size);
                Assert.Equal(panel.Children[1].Bounds, panel.Children[2].Bounds);
            }
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ArtworkStopsWithTheTransportBeforeNavigationReportsDisconnection(bool menu)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            using var closed = new CancellationTokenSource();
            var store = new Directory();
            store.Saved.Add(store.First);
            var session = store.Next = new Session(store.First) { ConnectionClosed = closed.Token };
            var layout = new Layout();
            var requests = 0;
            var items = Enumerable.Range(0, 4).Select(i => new RuntimeCompanionPackage($"pkg.{i}", $"Package {i}",
                "1.0.0", new('a', 64), PackageReadinessState.Ready, true, true)).ToArray();
            session.ReadPage = _ => Task.FromResult(new RuntimeCompanionPackagePage(session.Snapshot.RuntimeInstanceId,
                1, 1, RuntimeBootstrapState.Ready, false, 0, items.Length, items));
            Exception Fail()
            {
                if (++requests == 1) return new InvalidDataException();
                closed.Cancel();
                return new IOException("Transport closed.");
            }
            session.Menu = request => request.IconSha256 is not null ? throw Fail()
                : Task.FromResult(new RuntimeCompanionMenuPage(request, items.Length, items.Select(p =>
                    new RuntimeCompanionMenuItem(p, new(p.PackageId + ".main", "Main"), false,
                        menu ? new('b', 64) : null, menu ? 10 : 0)).ToArray(), default));
            session.Management = _ => throw Fail();
            await using var model = new RemoteHostsViewModel(store, layout: layout) { Compact = true };
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            var market = model.PackagesMarket!;
            market.ShowIcons(model.Catalog);
            market.ShowIcons(null);
            market.ShowIcons(model.Catalog);
            model.ReloadMenuCommand.Execute(null);
            await WaitForUiAsync();

            // A bad image is a real diagnostic. Closing the channel stops both
            // artwork loaders, even if a view closes before the shell observer runs.
            Assert.True(model.Connected);
            Assert.True(closed.IsCancellationRequested);
            Assert.Equal(2, requests);
            Assert.Equal(1, layout.IconFailures);
        });

    private sealed class Layout : ICompanionLayout
    {
        internal readonly Dictionary<Guid, string> Saved = [];
        internal int IconFailures;
        public string? Read(Guid device) => Saved.GetValueOrDefault(device);
        public void Write(Guid device, string? text)
        {
            if (text is null) Saved.Remove(device);
            else Saved[device] = text;
        }
        public void IconFailed() => IconFailures++;
    }

    private static Session MenuSession(RememberedHost host)
    {
        var session = new Session(host) { Metadata = Page, Range = Range };
        var inventory = Enumerable.Range(0, 8).Select(i => new RuntimeCompanionPackage($"pkg.{i}", $"Package {i}",
            "1.0.0", new('a', 64), PackageReadinessState.Ready, true, true)).ToArray();
        var studio = inventory[0] with { PackageId = "studio", DisplayName = "Studio" };
        var items = inventory.Select(p => new RuntimeCompanionMenuItem(p, new(p.PackageId + ".main", "Main"), false))
            .Append(new(studio, Home, true)).Append(new(studio, Settings, true)).ToArray();
        session.ReadPage = _ => Task.FromResult(new RuntimeCompanionPackagePage(session.Snapshot.RuntimeInstanceId, 1, 1,
            RuntimeBootstrapState.Ready, false, 0, 9, inventory));
        session.Menu = request => Task.FromResult(new RuntimeCompanionMenuPage(request, items.Length,
            items.Skip(request.Page * 8).Take(8).ToArray(), default));
        return session;
    }
}
