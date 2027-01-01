using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Sunder.App.Tests.TestSupport;
using Sunder.App.ViewModels;
using Sunder.App.Views;
using Sunder.Companions;
using Sunder.Runtime.Contracts;
using Xunit;

namespace Sunder.App.Tests;

public sealed partial class RemoteHostsViewModelTests
{
    [Theory]
    [InlineData(1194, 251, 549, 270)]
    [InlineData(1024, 212, 461, 227)]
    [InlineData(960, 197, 428, 211)]
    [InlineData(901, 183, 398, 196)]
    public void TabletLayoutReservesRailsSplittersAndAnIndependentLowerRow(int width, int left, int middle, int right)
    {
        var size = new Size(width - 116, 798);
        var fit = CompanionPanePanel.Fit(size, new(), true, true, true, true);
        Assert.Equal(left, fit.Left);
        Assert.Equal(right, fit.Right);
        Assert.Equal(middle, size.Width - 8 - fit.Left - fit.Right);
        Assert.Equal(223, fit.Height);
        Assert.Equal(Math.Ceiling((size.Width - 4) / 2), fit.Lower);
        var preferred = new CompanionDimensions(610, 493, .9, .8);
        var small = CompanionPanePanel.Fit(size, preferred, true, true, false, true);
        Assert.True(small.Left >= 180 && small.Right >= 180 && small.Left + small.Right <= size.Width - 328);
        Assert.Equal(573, small.Height);
        Assert.Equal(0, small.Lower);
        var wide = CompanionPanePanel.Fit(new(1800, 1000), preferred, true, true, false, false);
        Assert.Equal(new CompanionPanePanel.Sizes(610, 493, 0, 0), wide);
    }

    private static Session WorkspaceSession(Directory store, RememberedHost? workspace = null)
    {
        if (workspace is null) store.Saved.Add(store.First);
        var session = store.Next = MenuSession(workspace ?? store.First);
        static RuntimeShellView View(int i) => new($"pkg.{i}", $"pkg.{i}.main");
        session.Snapshot = session.Snapshot with
        {
            Navigation = new(View(0), View(1), View(2), View(3), View(4), PrimaryViewId: View(1).ViewId),
        };
        session.Metadata = request => request.Key.PackageId == "studio" ? Page(request)
            : new(request.Key, new('c', 64), 0, 1, 1, [new(request.Key.PackageId + ".main", "Main")], [Entry]);
        return session;
    }

    [Fact]
    public Task RestoredSideViewLeadsItsRailUntilTheUserReordersIt()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = WorkspaceSession(store);
            var layout = new Layout();
            var package = new RuntimeCompanionPackage("studio", "Studio", "1.0.0", new('a', 64),
                PackageReadinessState.Ready, true, true);
            RuntimeBrowserView[] views = [new("studio.history", "History", "leftTop"), new("studio.work", "Work", "leftTop")];
            session.Menu = request => Task.FromResult(new RuntimeCompanionMenuPage(request, 2,
                views.Select(v => new RuntimeCompanionMenuItem(package, v, false)).ToArray(), default));
            session.Metadata = request => new(request.Key, new('c', 64), 0, 1, 1, views, [Entry]);
            session.Snapshot = session.Snapshot with
            {
                Navigation = new(LeftTop: new("studio", "studio.work"), PrimaryViewId: "studio.work")
            };
            await using var model = new RemoteHostsViewModel(store, () => new Surface(), layout);
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            Assert.Equal(["Work", "History"], model.Left.Items.Select(row => row.Name));
            session.Change.SetResult(session.Snapshot with
            {
                Revision = 2,
                Navigation = new(LeftTop: new("studio", "studio.history"), PrimaryViewId: "studio.history")
            });
            await session.ObservedAgain.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("History", model.Left.Selected?.Name);
            Assert.Equal(["Work", "History"], model.Left.Items.Select(row => row.Name));
            await model.MoveViewAsync(model.Left.Items[1], model.Left, model.Left.Items[0]).WaitAsync(TimeSpan.FromSeconds(5));
            model.Compact = true;
            model.Compact = false;
            Assert.Equal(["History", "Work"], model.Left.Items.Select(row => row.Name));
            Assert.Empty(session.Updates);
        });

    [Fact]
    public Task WideToolbarReturnsFocusAfterEscapeAndSplittersResizeFromKeyboard()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = WorkspaceSession(store);
            await using var model = new RemoteHostsViewModel(store, () => new Surface(), new Layout());
            var view = new RemoteHostsView { DataContext = model };
            var window = new Window { Width = 1194, Height = 880, Content = view };
            void Press(Key key, PhysicalKey physical)
            {
                window.KeyPress(key, RawInputModifiers.None, physical, "");
                window.KeyRelease(key, RawInputModifiers.None, physical, "");
                window.UpdateLayout();
            }
            try
            {
                window.Show();
                await model.RefreshAsync();
                await model.ConnectAsync(Assert.Single(model.Profiles));
                window.UpdateLayout();
                await WaitForUiAsync();
                var wide = view.FindControl<CompanionWorkspace>("Wide")!;
                var toolbar = wide.FindControl<Grid>("Toolbar")!;
                foreach (var name in new[] { "devices", "views", "activity", "packages", "settings", "stacks", "profile" })
                {
                    var button = toolbar.GetVisualDescendants().OfType<Button>().Single(b => Equals(name, b.CommandParameter));
                    Assert.True(button.Focus(NavigationMethod.Tab));
                    Press(Key.Enter, PhysicalKey.Enter);
                    await WaitForUiAsync();
                    var overlay = model.PopupOpen ? wide.FindControl<Border>("Popover") : view.FindControl<Border>("Modal");
                    Assert.True(overlay!.IsKeyboardFocusWithin, name);
                    Press(Key.Escape, PhysicalKey.Escape);
                    await WaitForUiAsync();
                    Assert.False(model.ModalOpen || model.PopupOpen);
                    Assert.True(button.IsFocused, name);
                }
                var panes = wide.FindControl<CompanionPanePanel>("Panes")!;
                var dividers = panes.Children.Where(c => c.Classes.Contains("split")).ToArray();
                Assert.Equal(4, dividers.Length);
                foreach (var divider in dividers)
                {
                    var vertical = divider.Bounds.Height > divider.Bounds.Width;
                    var initial = divider.Bounds.Position;
                    Assert.True(divider.Focus(NavigationMethod.Tab));
                    if (vertical) Press(Key.Right, PhysicalKey.ArrowRight);
                    else Press(Key.Up, PhysicalKey.ArrowUp);
                    Assert.Equal(initial + (vertical ? new Vector(12, 0) : new Vector(0, -12)), divider.Bounds.Position);
                }
                Assert.Empty(session.Updates);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task FivePanesKeepThePrimaryDocumentAcrossRotationAndIsolatePrivateSettings()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = WorkspaceSession(store);
            var active = new List<Surface>();
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                active.Add(new());
                return active[^1];
            }, new Layout());
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            Assert.True(model.SplitBottom);
            await model.Preparation;
            Assert.Equal(5, active.Count);
            Assert.Equal(5, active.Count(x => x.Revealed));
            Assert.All(active, x => Assert.Equal(!x.Revealed, x.Covered));
            var middle = active.Single(x => x.Content == model.Middle.Content);
            await model.NavigateAsync("settings");
            await model.SelectViewAsync(Assert.Single(model.PackageSettings));
            var settings = active.Single(s => s.View == Settings);
            Assert.Equal(6, active.Count);
            Assert.Same(settings.Content, model.PresentationContent);
            model.CoverPanes(new Rect(40, 40, 640, 480), true, false);
            Assert.True(active.All(x => x.Covered == (x != settings)));
            await model.CloseViewAsync();
            model.ShowViews();
            Assert.Equal(0, settings.Disposals);
            Assert.True(settings.Covered);
            model.Compact = true;
            Assert.Same(middle.Content, model.PresentationContent);
            Assert.False(middle.Covered);
            Assert.All(active.Where(x => x != middle), x => Assert.True(x.Covered && x.Disposals == 0));
            Assert.False(model.HasBottom);
            model.Compact = false;
            Assert.True(model.SplitBottom);
            Assert.Same(middle.Content, model.Middle.Content);
            Assert.False(model.ModalOpen);
            Assert.Equal(6, active.Count);
            Assert.Empty(session.Updates);
            await model.BackAsync();
            Assert.All(active, x => Assert.Equal(1, x.Disposals));
            Assert.True(session.Disposed);
        });

    [Fact]
    public Task SelectionMovesWithoutReloadAndTheRailSurvivesClosingAndAConflictingEdit()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = WorkspaceSession(store);
            var layout = new Layout();
            await using var model = new RemoteHostsViewModel(store, () => new Surface(), layout);
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            var row = model.Left.Selected!;
            var document = model.Left.Content;
            var middle = model.Middle.Content;
            var move = model.MoveViewAsync(row, model.LowerRight, null);
            var edit = Assert.Single(session.Updates);
            Assert.Equal(row.Key, edit.Navigation.RightBottom);
            Assert.Null(edit.Navigation.LeftTop);
            session.Snapshot = session.Snapshot with { Revision = 2, Navigation = edit.Navigation, LastMutationId = edit.MutationId };
            session.Receipt.SetResult(new(edit.MutationId, 2, session.Snapshot));
            await move;
            Assert.Same(document, model.LowerRight.Content);
            Assert.Same(middle, model.Middle.Content);
            Assert.True(model.Left.Empty);
            Assert.Contains(CompanionLayout.Parse(layout.Saved.Values.Single()).Positions!,
                p => p.Key == row.Key && p.Region == "rightBottom");
            session.Receipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var close = model.TogglePaneAsync(row);
            var closing = session.Updates.Last();
            var newer = session.Snapshot with
            {
                Revision = 4, Navigation = closing.Navigation with { LeftBottom = null }, LastMutationId = Guid.NewGuid(),
            };
            session.Change.SetResult(newer);
            await session.ObservedAgain.Task.WaitAsync(TimeSpan.FromSeconds(5));
            session.Receipt.SetResult(new(closing.MutationId, 3,
                session.Snapshot with { Revision = 3, Navigation = closing.Navigation, LastMutationId = closing.MutationId }));
            await close;
            Assert.False(model.HasBottom);
            Assert.Contains(row, model.LowerRight.Items);
            Assert.Same(middle, model.Middle.Content);
            Assert.Equal(2, session.Updates.Count);
        });

    [Fact]
    public Task LateStartupCannotReplaceTheNextViewAndRetryDoesNotRetireSiblings()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = WorkspaceSession(store);
            var delayed = new Surface { Startup = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            var next = delayed;
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                var result = next;
                next = new Surface();
                return result;
            });
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            Assert.Null(model.Middle.Content);
            Assert.True(delayed.Covered);
            var right = model.Right.Content;
            var metadata = session.Metadata!;
            session.Metadata = _ => throw new IOException("private marker");
            var key = model.MenuViews[6].Key;
            session.Change.SetResult(session.Snapshot with
            {
                Revision = 2, Navigation = session.Snapshot.Navigation with { Middle = key, PrimaryViewId = key.ViewId },
            });
            await session.ObservedAgain.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(model.Middle.Failed);
            Assert.DoesNotContain("private marker", model.Middle.Status);
            session.Metadata = metadata;
            var replacement = next;
            model.RetryPane(model.Middle);
            delayed.Startup.SetResult();
            await WaitForUiAsync();
            Assert.True(replacement.Revealed);
            Assert.False(delayed.Revealed);
            Assert.True(delayed.Covered);
            Assert.Equal(1, delayed.Disposals);
            Assert.Same(replacement.Content, model.Middle.Content);
            Assert.Same(right, model.Right.Content);
        });

    [Fact]
    public async Task ALabelCannotCreateALocalRouteAndRetiredPickersRejectOldSelections()
    {
        var store = new Directory();
        store.Saved.Add(store.First);
        var actions = new List<string>();
        Task Pick(DevicePickerViewModel picker, string action, RememberedHost? host)
        {
            actions.Add(action);
            return Task.CompletedTask;
        }
        var browser = new DevicePickerViewModel(store, store.First, null, Pick);
        await browser.StartAsync(Task.CompletedTask);
        var current = Assert.Single(browser.Rows);
        Assert.False(current.Local);
        browser.InspectCommand.Execute(current);
        Assert.True(browser.CanLabel);
        await browser.ActionCommand.ExecuteAsync("label");
        Assert.True(current.ThisDevice);
        Assert.False(current.Local);
        var desktop = new DevicePickerViewModel(store, store.First, "Local", Pick);
        await desktop.StartAsync(browser.Stop());
        var local = Assert.Single(desktop.Rows, row => row.Local);
        Assert.True(local.ThisDevice && !local.Selected);
        await desktop.SelectCommand.ExecuteAsync(local);
        await desktop.Stop();
        await desktop.SelectCommand.ExecuteAsync(local);
        Assert.Equal(["label", "local"], actions);
    }
}
