using Sunder.App.Tests.TestSupport;
using Sunder.App.ViewModels;
using Sunder.Companions;
using Sunder.Runtime.Contracts;
using Xunit;

namespace Sunder.App.Tests;

public sealed partial class RemoteHostsViewModelTests
{
    [Fact]
    public Task CompactSettingsPreservePreparedDocumentsAndDropTheReturnTargetWhenHostSelectionChanges()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = WorkspaceSession(store);
            var panels = new List<Surface>();
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                panels.Add(new());
                return panels[^1];
            }, new Layout()) { Compact = true };
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            await model.Preparation;
            Assert.Equal(10, panels.Count);
            var primary = panels.Single(p => p.Revealed);
            Assert.Same(primary.Content, model.PresentationContent);
            Assert.False(model.ShowPresentationHeader);
            await model.NavigateAsync("settings");
            Assert.True(primary.Covered && model.ShowHome && model.CanCloseHome);
            model.ChooseThemeCommand.Execute("light");
            Assert.Equal([false, true], primary.Themes);
            await model.SelectViewAsync(Assert.Single(model.PackageSettings));
            var editor = panels.Single(p => p.View == Settings);
            Assert.Same(editor.Content, model.PresentationContent);
            Assert.True(model.ShowPresentationHeader);
            Assert.False(editor.Covered);
            model.Compact = false;
            Assert.Same(primary.Content, model.Middle.Content);
            model.Compact = true;
            Assert.True(primary.Covered);
            Assert.Same(editor.Content, model.PresentationContent);
            await model.CloseViewAsync();
            Assert.True(model.CanCloseHome);
            model.ShowViews();
            Assert.Same(primary.Content, model.PresentationContent);
            Assert.False(primary.Covered || model.ShowPresentationHeader);
            Assert.Equal(0, primary.Disposals);
            Assert.All(panels.Where(p => p != primary), p => Assert.True(p.Covered && p.Disposals == 0));
            await model.NavigateAsync("settings");
            await model.SelectViewAsync(model.MenuViews[1]);
            Assert.Same(primary.Content, model.PresentationContent);
            await model.NavigateAsync("settings");
            session.Change.SetResult(session.Snapshot with
            {
                Revision = 2,
                Navigation = session.Snapshot.Navigation with { PrimaryViewId = model.MenuViews[2].Key.ViewId },
            });
            await session.ObservedAgain.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(primary.Covered);
            Assert.Equal(0, primary.Disposals);
            Assert.False(model.CanCloseHome);
            Assert.True(model.OnSettings && model.ShowHome);
            Assert.Empty(session.Updates);
        });

    private sealed class UnavailableLayout : ICompanionLayout
    {
        public string? Read(Guid device) => throw new IOException("private marker");
        public void Write(Guid device, string? text) => throw new IOException("private marker");
        public void IconFailed() { }
    }

    [Fact]
    public Task AppearanceStorageFailureKeepsChangesInSessionWithoutExposingTheError()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            store.Next = MenuSession(store.First);
            await using var model = new RemoteHostsViewModel(store, layout: new UnavailableLayout()) { Compact = true };
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            await model.NavigateAsync("settings");
            model.ReduceMotion = true;
            model.ChooseThemeCommand.Execute("light");
            Assert.True(model.LightTheme && model.ReduceMotion);
            Assert.Contains("session only", model.Notice);
            Assert.DoesNotContain("private marker", model.Notice);
            await model.BackAsync();
            Assert.False(model.CustomAppearance);
        });

    [Fact]
    public Task AppearanceUpdatesAllOpenPanesWithoutReloadingOrChangingHostNavigation()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = WorkspaceSession(store);
            var layout = new Layout();
            var device = store.First.Profile.DeviceId;
            layout.Saved[device] = """{"Name":"Dana","Pins":[],"Dimensions":{"Left":310,"Height":0.4,"Lower":0.5}}""";
            var themes = new List<bool>();
            var opened = new List<Surface>();
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                opened.Add(new());
                return opened[^1];
            }, layout) { DefaultLightTheme = true, ApplyTheme = themes.Add };
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            var middle = model.Middle.Content;
            Assert.True(model.LightTheme);
            Assert.False(model.CustomAppearance);
            Assert.Equal(10, opened.Count);
            model.ChooseThemeCommand.Execute("dark");
            Assert.True(model.LightTheme);
            await model.NavigateAsync("settings");
            model.ChooseThemeCommand.Execute("other");
            Assert.False(model.CustomAppearance);
            model.ChooseThemeCommand.Execute("dark");
            model.ReduceMotion = true;
            Assert.True(model.CustomAppearance);
            Assert.Equal([false], themes);
            Assert.All(opened, panel => Assert.Equal([true, false], panel.Themes));
            var saved = CompanionLayout.Parse(layout.Saved[device]);
            Assert.False(saved.LightTheme);
            Assert.True(saved.ReduceMotion);
            Assert.Equal("Dana", saved.Name);
            Assert.Empty(saved.Pins!);
            Assert.Equal(310, saved.Dimensions!.Left);

            await model.SelectViewAsync(Assert.Single(model.PackageSettings));
            var editor = opened.Single(p => p.Content == model.PresentationContent);
            Assert.Equal([true, false], editor.Themes);
            model.ResetAppearanceCommand.Execute(null);
            Assert.False(model.LightTheme);
            await model.CloseViewAsync();
            model.ResetAppearanceCommand.Execute(null);
            Assert.Equal([false, true], themes);
            Assert.False(model.CustomAppearance);
            Assert.True(model.LightTheme);
            Assert.False(model.ReduceMotion);
            Assert.Same(middle, model.Middle.Content);
            Assert.All(opened, panel =>
            {
                Assert.Equal([true, false, true], panel.Themes);
                Assert.Equal(0, panel.Disposals);
            });
            Assert.True(editor.Covered);
            Assert.Equal(10, opened.Count);
            Assert.Empty(session.Updates);
            Assert.Null(CompanionLayout.Parse(layout.Saved[device]).LightTheme);
        });

    [Fact]
    public Task AppearanceFollowsTheExactPairingAndSystemMotionDoesNotOverwriteIt()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var other = new RememberedHost("Lab", new(new(Guid.NewGuid(), new('d', 64), new('e', 32)), Guid.NewGuid()), new('f', 64));
            store.Saved.AddRange([store.First, other]);
            var layout = new Layout();
            var themes = new List<bool>();
            await using var model = new RemoteHostsViewModel(store, layout: layout) { Compact = true, ApplyTheme = themes.Add };
            store.Next = MenuSession(store.First);
            await model.RefreshAsync();
            await model.ConnectAsync(model.Profiles[0]);
            await model.NavigateAsync("settings");
            model.ChooseThemeCommand.Execute("light");
            model.ReduceMotion = true;
            await model.ShowDevicesAsync();
            store.Next = MenuSession(other);
            await model.SwitchDeviceAsync(Assert.Single(model.OtherDevices));
            Assert.False(model.LightTheme);
            Assert.False(model.ReduceMotion);
            Assert.False(model.CustomAppearance);
            await model.NavigateAsync("settings");
            model.SystemReduceMotion = true;
            model.ReduceMotion = false;
            Assert.True(model.ReduceMotion);
            Assert.False(layout.Saved.ContainsKey(other.Profile.DeviceId));
            model.SystemReduceMotion = false;
            Assert.False(model.ReduceMotion);
            await model.ShowDevicesAsync();
            store.Next = MenuSession(store.First);
            await model.SwitchDeviceAsync(Assert.Single(model.OtherDevices));
            Assert.True(model.LightTheme && model.ReduceMotion);
            await model.BackAsync();
            Assert.False(model.LightTheme || model.ReduceMotion);
            Assert.Equal([true, false, true, false], themes);
            model.ReviewForget(model.Profiles[0]);
            await model.ForgetAsync();
            Assert.Empty(layout.Saved);
        });

    [Fact]
    public Task PrivateSettingsReturnToTheFilteredListAfterRotation()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            var session = store.Next = MenuSession(store.First);
            var items = Enumerable.Range(0, 7).Select(i =>
            {
                var id = i == 0 ? "studio" : $"pkg.{i}";
                return new RuntimeCompanionMenuItem(new(id, i == 0 ? "Model Server" : $"Provider {i}", "1.0.0",
                    new('a', 64), PackageReadinessState.Ready, true, true),
                    i == 0 ? Settings : new(id + ".settings", "Settings", "middle", false), false);
            }).ToArray();
            session.Menu = request => Task.FromResult(new RuntimeCompanionMenuPage(request, items.Length, items, default));
            var surface = new Surface();
            await using var model = new RemoteHostsViewModel(store, () => surface, new Layout()) { Compact = true };
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            await model.NavigateAsync("settings");
            Assert.True(model.SearchableSettings);
            model.SettingsSearch = "  STUDIO ";
            var row = Assert.Single(model.FilteredSettings);
            model.SettingsSearch = "server";
            Assert.Same(row, Assert.Single(model.FilteredSettings));
            await model.SelectViewAsync(row);
            Assert.True(surface.Revealed);
            Assert.True(model.ShowPresentationHeader);
            Assert.Equal("Model Server", model.PresentationTitle);
            model.Compact = false;
            model.Compact = true;
            Assert.Same(surface.Content, model.PresentationContent);
            await model.CloseViewAsync();
            Assert.True(model.OnSettings && model.ShowHome);
            Assert.Same(row, Assert.Single(model.FilteredSettings));
            Assert.Empty(session.Updates);
            await model.NavigateAsync("profile");
            Assert.Empty(model.SettingsSearch);
        });
}
