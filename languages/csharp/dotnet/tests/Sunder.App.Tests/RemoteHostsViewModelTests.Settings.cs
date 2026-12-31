using System.Security.Cryptography;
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
    [InlineData(true)]
    [InlineData(false)]
    public Task PreparedSettingsArtworkSurvivesClosingAndChangingPagesUntilTheMenuRetires(bool prepare)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            var session = store.Next = MenuSession(store.First);
            session.CanPrepare = prepare;
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
            var digest = Convert.ToHexStringLower(SHA256.HashData(png));
            var requests = new List<string>();
            session.Management = request =>
            {
                requests.Add(request.Id!);
                return Task.FromResult(new RuntimeCompanionManagementResult(request, "icon", "Icon", "", [],
                    Icon: new(digest, png.Length, png)));
            };
            await using var model = new RemoteHostsViewModel(store, layout: new Layout());
            var window = new Window { Width = 1150, Height = 700, Content = new RemoteHostsView { DataContext = model } };
            try
            {
                window.Show();
                await model.RefreshAsync();
                await model.ConnectAsync(Assert.Single(model.Profiles));
                var icon = Assert.Single(model.PackageSettings).Artwork;
                Assert.Equal(prepare, icon.Image is not null);
                await model.NavigateAsync("settings");
                var image = icon.Image;
                Assert.NotNull(image);
                model.ShowViews();
                Assert.Equal(prepare, icon.Image is not null);
                await model.NavigateAsync("packages");
                Assert.All(model.Catalog!.Rows, row => Assert.NotNull(row.Artwork.Image));
                await model.NavigateAsync("settings");
                Assert.Equal(prepare ? 1 : 2, requests.Count(id => id == "studio"));
                if (prepare) Assert.Same(image, icon.Image);
                model.ReloadMenuCommand.Execute(null);
                Assert.Null(icon.Image);
                var replacement = Assert.Single(model.PackageSettings).Artwork;
                Assert.NotNull(replacement.Image);
                await model.BackAsync();
                Assert.Null(replacement.Image);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task SettingsGroupAcrossPagesHasSeparateRootAndToggleAndKeepsTheSelectedChildAlive()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            var session = store.Next = MenuSession(store.First);
            var rows = Enumerable.Range(0, 7).Select(i => Editor($"provider.{i}", $"AI Agent - Provider {i}", "root"))
                .Append(Editor("maker", "Maker")).Append(Editor("root", "AI Agent")).ToArray();
            var pages = new List<RuntimeCompanionMenuRequest>();
            session.Menu = request =>
            {
                pages.Add(request);
                return Task.FromResult(new RuntimeCompanionMenuPage(request, rows.Length,
                    rows.Skip(request.Page * 8).Take(8).ToArray(), default));
            };
            session.Metadata = request => new(request.Key, new('c', 64), 0, 1, 1,
                [rows.Single(i => i.Package.PackageId == request.Key.PackageId).View!], [Entry]);
            var panels = new List<Surface>();
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                panels.Add(new());
                return panels[^1];
            }, new Layout());
            var view = new RemoteHostsView { DataContext = model };
            var window = new Window { Width = 390, Height = 520, Content = view };
            async Task Press(Button button)
            {
                Assert.True(button.IsEffectivelyVisible && button.Focus(NavigationMethod.Tab));
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
                window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
                await WaitForUiAsync();
                window.UpdateLayout();
            }
            try
            {
                window.Show();
                await model.RefreshAsync();
                await model.ConnectAsync(Assert.Single(model.Profiles));
                await model.Preparation;
                Assert.Equal([0, 1], pages.Select(p => p.Page));
                Assert.All(pages, p => Assert.True(p.IncludeSettingsGroups));
                Assert.Empty(panels);
                await model.NavigateAsync("settings");
                window.UpdateLayout();
                var menu = Assert.Single(view.GetVisualDescendants().OfType<CompanionSettingsMenu>());
                var scroll = menu.FindControl<ScrollViewer>("MenuScroll")!;
                var back = view.FindControl<Button>("DetailBack")!;
                Button ButtonFor(object row) => menu.GetVisualDescendants().OfType<Button>().Single(b => b.CommandParameter == row);
                var root = Assert.Single(model.SettingsEntries, entry => entry.CanToggle);
                var toggle = ButtonFor(root);
                var child = model.SettingsEntries.Single(e => e.Title == "Provider 6");
                Assert.Equal(["AI Agent", "Maker"], model.FilteredSettings.Select(r => r.PackageName));
                Assert.Equal("AI Agent - Provider 6", child.Row.PackageName);
                Assert.False(child.Visible);
                Assert.Equal("Expand AI Agent dependent settings", root.ToggleDescription);
                await Press(ButtonFor(root.Row));
                Assert.True(root.Row.Current && !root.ShowChildren);
                await Press(back);
                model.SettingsSearch = "provider 6";
                Assert.Equal([root.Row, child.Row], model.FilteredSettings);
                model.ClearSettingsSearchCommand.Execute(null);
                Assert.False(child.Visible);
                await Press(toggle);
                Assert.False(model.ShowingPresentation);
                Assert.Equal("Collapse AI Agent dependent settings", root.ToggleDescription);
                Assert.Equal(9, model.FilteredSettings.Count);
                var button = ButtonFor(child.Row);
                scroll.Offset = new(0, scroll.Extent.Height - scroll.Viewport.Height);
                window.UpdateLayout();
                var position = scroll.Offset;
                await Press(button);
                var editor = model.PresentationContent;
                Assert.NotNull(editor);
                await Press(back);
                Assert.True(root.ShowChildren && button.IsFocused);
                Assert.Equal(position, scroll.Offset);
                await Press(button);
                window.Width = 1100;
                await WaitForUiAsync();
                window.UpdateLayout();
                Assert.True(model.WideSettings && child.Row.Current && button.IsEffectivelyVisible);
                await Press(toggle);
                Assert.Same(editor, model.PresentationContent);
                Assert.False(button.IsEffectivelyVisible);
                model.SettingsSearch = "PROVIDER.6";
                Assert.True(child.Visible && root.ShowChildren);
                await Press(ButtonFor(root.Row));
                await Press(button);
                model.ClearSettingsSearchCommand.Execute(null);
                Assert.True(child.Visible && root.ShowChildren);
                Assert.Same(editor, model.PresentationContent);
                model.ShowViews();
                await model.NavigateAsync("settings");
                Assert.False(child.Visible);
                Assert.Equal(2, panels.Count);
                Assert.Empty(session.Updates);
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData(CompanionMessage.Invalid)]
    [InlineData(CompanionMessage.Unsupported)]
    public Task OnlyTheFirstMenuPageNegotiatesLegacySettings(byte rejection)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            var session = store.Next = MenuSession(store.First);
            var menu = session.Menu!;
            var requests = new List<(int Page, bool Groups)>();
            session.Menu = request =>
            {
                requests.Add((request.Page, request.IncludeSettingsGroups));
                return request.IncludeSettingsGroups ? throw new CompanionRequestException(rejection) : menu(request);
            };
            await using var model = new RemoteHostsViewModel(store);
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            Assert.Equal([(0, true), (0, false), (1, false)], requests);
            Assert.Same(Assert.Single(model.PackageSettings), Assert.Single(model.FilteredSettings));

            requests.Clear();
            session.Menu = request =>
            {
                requests.Add((request.Page, request.IncludeSettingsGroups));
                return request.Page == 1 ? throw new CompanionRequestException(rejection) : menu(request);
            };
            model.ReloadMenuCommand.Execute(null);
            Assert.Equal([(0, true), (1, true)], requests);
            Assert.Empty(model.MenuViews);
            Assert.Empty(model.SettingsEntries);
            Assert.Contains("unavailable", model.MenuNotice);
        });

    [Theory]
    [InlineData("missing", null)]
    [InlineData("child", null)]
    [InlineData("other", "child")]
    [InlineData("other", "root")]
    [InlineData("OTHER", null)]
    public Task InvalidSettingsParentsRejectTheEntireMenuBeforePreparingViews(string parent, string? otherParent)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            var session = store.Next = MenuSession(store.First);
            session.Menu = request => Task.FromResult(new RuntimeCompanionMenuPage(request, 3,
                [Editor("child", "Child", parent), Editor("other", "Other", otherParent), Editor("root", "Root")], default));
            var prepared = 0;
            await using var model = new RemoteHostsViewModel(store, () => { prepared++; return new Surface(); });
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            Assert.Empty(model.SettingsEntries);
            Assert.Empty(model.PackageSettings);
            Assert.Contains("unavailable", model.MenuNotice);
            Assert.Equal(0, prepared);
        });

    private static RuntimeCompanionMenuItem Editor(string id, string name, string? parent = null)
        => new(new(id, name, "1.0.0", new('a', 64), PackageReadinessState.Ready, true, true),
            new(id + ".settings", "Settings", ShowInHotbar: false), false) { SettingsParentId = parent };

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
            var primary = Assert.Single(panels);
            Assert.True(primary.Revealed);
            Assert.Same(primary.Content, model.PresentationContent);
            Assert.False(model.ShowPresentationHeader);
            await model.NavigateAsync("settings");
            Assert.True(primary.Covered && model.ShowHome && model.CanCloseHome);
            Assert.True(model.ShowSettingsMenu);
            Assert.False(model.ShowAppearance || model.ShowPresentationHeader);
            model.OpenAppearanceCommand.Execute(null);
            Assert.True(model.ShowAppearance && model.ShowPresentationHeader);
            Assert.False(model.ShowSettingsMenu);
            model.ChooseThemeCommand.Execute("light");
            Assert.Equal([false, true], primary.Themes);
            model.CloseDetail();
            await model.SelectViewAsync(Assert.Single(model.PackageSettings));
            var editor = panels.Single(p => p.View == Settings);
            Assert.Same(editor.Content, model.PresentationContent);
            Assert.True(model.ShowPresentationHeader);
            Assert.False(editor.Covered);
            model.Compact = false;
            Assert.True(model.ShowSettingsMenu && model.PackageSettings.Single().Current);
            Assert.False(model.ShowPresentationHeader || model.ShowAppearance);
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
            Assert.True(model.CanCloseHome);
            Assert.True(model.OnSettings && model.ShowHome);
            Assert.Empty(session.Updates);
            model.ShowViews();
            Assert.NotSame(primary.Content, model.PresentationContent);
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
            model.OpenAppearanceCommand.Execute(null);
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
            Assert.Equal(5, opened.Count);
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
            Assert.Equal([false], editor.Themes);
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
                Assert.Equal(panel == editor ? [false, true] : new[] { true, false, true }, panel.Themes);
                Assert.Equal(0, panel.Disposals);
            });
            Assert.True(editor.Covered);
            Assert.Equal(6, opened.Count);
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
            model.OpenAppearanceCommand.Execute(null);
            model.ChooseThemeCommand.Execute("light");
            model.ReduceMotion = true;
            await model.ShowDevicesAsync();
            store.Next = MenuSession(other);
            await model.Picker!.SelectCommand.ExecuteAsync(Assert.Single(model.Picker.Rows, row => !row.Selected));
            Assert.False(model.LightTheme);
            Assert.False(model.ReduceMotion);
            Assert.False(model.CustomAppearance);
            await model.NavigateAsync("settings");
            model.OpenAppearanceCommand.Execute(null);
            model.SystemReduceMotion = true;
            model.ReduceMotion = false;
            Assert.True(model.ReduceMotion);
            Assert.False(layout.Saved.ContainsKey(other.Profile.DeviceId));
            model.SystemReduceMotion = false;
            Assert.False(model.ReduceMotion);
            await model.ShowDevicesAsync();
            store.Next = MenuSession(store.First);
            await model.Picker!.SelectCommand.ExecuteAsync(Assert.Single(model.Picker.Rows, row => !row.Selected));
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
            Assert.True(model.WideSettings && model.ShowSettingsMenu && row.Current);
            Assert.False(model.ShowPresentationHeader);
            model.Compact = true;
            Assert.False(model.ShowSettingsMenu);
            Assert.Same(surface.Content, model.PresentationContent);
            model.CloseDetail();
            Assert.True(model.ShowSettingsMenu && !row.Current);
            Assert.True(model.OnSettings && model.ShowHome);
            Assert.Same(row, Assert.Single(model.FilteredSettings));
            Assert.Empty(session.Updates);
            await model.NavigateAsync("profile");
            Assert.Empty(model.SettingsSearch);
        });

    [Theory]
    [InlineData(320, 568)]
    [InlineData(900, 420)]
    [InlineData(901, 610)]
    [InlineData(1194, 880)]
    public Task SettingsMenuAndBackFollowTheAvailableWidth(int width, int height)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = WorkspaceSession(store);
            await using var model = new RemoteHostsViewModel(store, () => new Surface(), new Layout());
            var view = new RemoteHostsView { DataContext = model };
            var window = new Window { Width = width, Height = height, Content = view };
            var compact = width <= 900;
            async Task Press(Button button)
            {
                Assert.True(button.IsEffectivelyVisible);
                Assert.True(button.Focus(NavigationMethod.Tab));
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
                window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
                await WaitForUiAsync();
                window.UpdateLayout();
            }
            try
            {
                window.Show();
                await model.RefreshAsync();
                await model.ConnectAsync(Assert.Single(model.Profiles));
                await model.Preparation;
                await model.NavigateAsync("settings");
                window.UpdateLayout();
                await WaitForUiAsync();
                var menu = Assert.Single(view.GetVisualDescendants().OfType<CompanionSettingsMenu>());
                var appearance = menu.FindControl<Button>("Appearance")!;
                var back = view.FindControl<Button>("DetailBack")!;
                var close = view.FindControl<Button>("CloseSettings")!;
                var home = view.FindControl<ContentControl>("Home")!;
                var detail = view.FindControl<Panel>("Details")!;
                var splitter = view.GetVisualDescendants().OfType<GridSplitter>().Single();
                var row = Assert.Single(model.PackageSettings);
                var package = menu.GetVisualDescendants().OfType<Button>().Single(b => b.CommandParameter == row);
                Assert.True(menu.IsEffectivelyVisible && close.IsEffectivelyVisible);
                Assert.False(back.IsEffectivelyVisible);
                Assert.Equal(!compact, home.IsEffectivelyVisible);
                Assert.Equal(!compact, splitter.IsEffectivelyVisible);
                if (compact) Assert.Equal(width, menu.Bounds.Width);
                else
                {
                    Assert.InRange(menu.Bounds.Width, 180, 360);
                    Assert.Equal(menu.Bounds.Right + 4, detail.Bounds.X);
                    Assert.True(detail.Bounds.Width >= 490);
                    var original = menu.Bounds.Width;
                    Assert.True(splitter.Focus(NavigationMethod.Tab));
                    window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, "");
                    window.KeyRelease(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, "");
                    window.UpdateLayout();
                    Assert.True(menu.Bounds.Width > original);
                    Assert.Equal(menu.Bounds.Right + 4, detail.Bounds.X);
                }
                await Press(appearance);
                Assert.True(home.IsEffectivelyVisible);
                var page = Assert.Single(home.GetVisualDescendants().OfType<CompanionHome>());
                Assert.Empty(page.GetVisualDescendants().OfType<CompanionMarket>());
                Assert.Equal(compact, back.IsEffectivelyVisible);
                Assert.Equal(!compact, menu.IsEffectivelyVisible);
                if (compact)
                {
                    Assert.True(back.IsFocused);
                    await Press(back);
                    Assert.True(appearance.IsFocused);
                }
                await Press(package);
                var live = model.PresentationContent;
                Assert.NotNull(live);
                Assert.True(row.Current && package.Classes.Contains("active"));
                Assert.Equal(!compact, menu.IsEffectivelyVisible);
                Assert.Equal(compact, back.IsEffectivelyVisible);
                if (compact)
                {
                    Assert.Equal(width, detail.Bounds.Width);
                    Assert.True(back.IsFocused);
                    window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                    window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                    await WaitForUiAsync();
                    Assert.True(package.IsFocused);
                }
                else await Press(appearance);
                Assert.Same(page, Assert.Single(home.GetVisualDescendants().OfType<CompanionHome>()));
                Assert.False(row.Current || back.IsEffectivelyVisible);
                Assert.True(menu.IsEffectivelyVisible);
                await Press(package);
                Assert.Same(live, model.PresentationContent);
                if (compact) await Press(back);
                await Press(close);
                Assert.False(model.OnSettings || model.ModalOpen || row.Current);
                Assert.Empty(session.Updates);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task WideSettingsCloseDuringStartupAndDeniedReopenLeaveOtherPanesIntact()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var session = WorkspaceSession(store);
            var startup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var all = new List<Surface>();
            await using var model = new RemoteHostsViewModel(store, () =>
            {
                all.Add(new() { Startup = all.Count == 5 ? startup : null });
                return all[^1];
            });
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            var primary = model.Middle.Content;
            var row = Assert.Single(model.PackageSettings);
            await model.NavigateAsync("settings");
            var opening = model.SelectViewAsync(row);
            var editor = all.Single(s => s.View == Settings);
            Assert.True(model.WideSettings && row.Current && !opening.IsCompleted);
            model.ShowViews();
            await opening.WaitAsync(TimeSpan.FromSeconds(5));
            startup.SetResult();
            await model.Preparation.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(model.ModalOpen || row.Current || editor.Revealed);
            Assert.Equal(1, editor.Disposals);
            Assert.True(editor.Covered);
            await model.NavigateAsync("settings");
            session.Metadata = _ => throw new UnauthorizedAccessException("private");
            await model.SelectViewAsync(row);
            Assert.True(model.ShowSettingsMenu && row.Current && !model.ShowPresentationHeader);
            Assert.Null(model.PresentationContent);
            Assert.NotEmpty(model.PresentationStatus);
            Assert.DoesNotContain("private", model.PresentationStatus);
            model.OpenAppearanceCommand.Execute(null);
            Assert.True(model.ShowAppearance && !row.Current);
            Assert.Equal(1, editor.Disposals);
            Assert.Same(primary, model.Middle.Content);
            Assert.Empty(session.Updates);
        });

    [Fact]
    public Task CompactBackRestoresMenuScrollAndWideSwitchesReuseTheSameEditors()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            store.Saved.Add(store.First);
            var session = store.Next = MenuSession(store.First);
            var items = Enumerable.Range(0, 8).Select(i =>
            {
                var id = $"app.{i}";
                return new RuntimeCompanionMenuItem(new(id, $"Provider {i}", "1.0.0", new('a', 64),
                    PackageReadinessState.Ready, true, true), new(id + ".settings", "Settings", ShowInHotbar: false), false);
            }).ToArray();
            session.Menu = request => Task.FromResult(new RuntimeCompanionMenuPage(request, items.Length, items, default));
            session.Metadata = request => new(request.Key, new('c', 64), 0, 1, 1,
                [items.Single(i => i.Package.PackageId == request.Key.PackageId).View!], [Entry]);
            await using var model = new RemoteHostsViewModel(store, () => new Surface(), new Layout());
            var view = new RemoteHostsView { DataContext = model };
            var window = new Window { Width = 390, Height = 460, Content = view };
            try
            {
                window.Show();
                await model.RefreshAsync();
                await model.ConnectAsync(Assert.Single(model.Profiles));
                await model.Preparation;
                await model.NavigateAsync("settings");
                model.SettingsSearch = "Provider";
                window.UpdateLayout();
                var menu = Assert.Single(view.GetVisualDescendants().OfType<CompanionSettingsMenu>());
                var scroll = menu.FindControl<ScrollViewer>("MenuScroll")!;
                scroll.Offset = new(0, scroll.Extent.Height - scroll.Viewport.Height);
                window.UpdateLayout();
                var offset = scroll.Offset;
                Assert.True(offset.Y > 0);
                var last = model.FilteredSettings[^1];
                await model.SelectViewAsync(last);
                window.UpdateLayout();
                var editor = model.PresentationContent;
                Assert.NotNull(editor);
                Assert.False(menu.IsEffectivelyVisible);
                model.CloseDetail();
                await WaitForUiAsync();
                window.UpdateLayout();
                Assert.True(menu.IsEffectivelyVisible);
                Assert.Equal(offset, scroll.Offset);
                Assert.Equal("Provider", model.SettingsSearch);
                await model.SelectViewAsync(last);
                window.Width = 1024;
                await WaitForUiAsync();
                window.UpdateLayout();
                Assert.True(model.WideSettings && menu.IsEffectivelyVisible);
                Assert.Same(editor, model.PresentationContent);
                var first = model.FilteredSettings[0];
                await model.SelectViewAsync(first);
                Assert.Same(first, Assert.Single(model.FilteredSettings, r => r.Current));
                Assert.NotSame(editor, model.PresentationContent);
                await model.SelectViewAsync(last);
                Assert.Same(last, Assert.Single(model.FilteredSettings, r => r.Current));
                Assert.Same(editor, model.PresentationContent);
                model.ShowViews();
                Assert.Empty(model.SettingsSearch);
                Assert.Empty(session.Updates);
            }
            finally { window.Close(); }
        });
}
