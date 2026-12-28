using Avalonia;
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

    private static Session WorkspaceSession(Directory store)
    {
        store.Saved.Add(store.First);
        var session = store.Next = MenuSession(store.First);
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
            Assert.Equal(5, active.Count);
            Assert.All(active, x => Assert.True(x.Revealed));
            var middle = active.Single(x => x.Content == model.Middle.Content);
            await model.NavigateAsync("settings");
            await model.SelectViewAsync(Assert.Single(model.PackageSettings));
            var settings = active.Last();
            Assert.Equal(6, active.Count);
            Assert.Same(settings.Content, model.PresentationContent);
            model.CoverPanes(new Rect(40, 40, 640, 480), true, false);
            Assert.True(active.All(x => x.Covered == (x != settings)));
            await model.CloseViewAsync();
            model.ShowViews();
            Assert.Equal(1, settings.Disposals);
            model.Compact = true;
            Assert.Same(middle.Content, model.PresentationContent);
            Assert.False(middle.Covered);
            Assert.All(active.Where(x => x != middle), x => Assert.Equal(1, x.Disposals));
            Assert.False(model.HasBottom);
            model.Compact = false;
            Assert.True(model.SplitBottom);
            Assert.Same(middle.Content, model.Middle.Content);
            Assert.False(model.ModalOpen);
            Assert.Equal(10, active.Count);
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
            Assert.Same(delayed.Content, model.Middle.Content);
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
            Assert.Equal(1, delayed.Disposals);
            Assert.Same(replacement.Content, model.Middle.Content);
            Assert.Same(right, model.Right.Content);
        });

    [Fact]
    public async Task OnlyDesktopOffersALocalRouteAndRetiredPickersRejectOldSelections()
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
