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
using Kind = Sunder.Runtime.Contracts.PackageSettingsFieldKind;
using Request = Sunder.Runtime.Contracts.RuntimeCompanionManagementRequest;
using Result = Sunder.Runtime.Contracts.RuntimeCompanionManagementResult;

namespace Sunder.App.Tests;

public sealed partial class RemoteHostsViewModelTests
{
    private sealed class SettingsHost
    {
        internal readonly Directory Store = new();
        internal readonly Session Session;
        internal readonly List<string> Calls = [];
        internal RuntimeCompanionSettingsGroup[] Groups = [new("web", "studio")];
        internal readonly RuntimeCompanionSetting[] Fields;
        internal readonly PackageSettingsFieldDescriptor[] Schema =
        [
            new("provider", "Search provider", Kind.Select, "Choose a service.", false, null, "auto",
                [new("auto", "Auto"), new("exa", "Exa")]),
            new("count", "Results", Kind.Text, null, false, "Count", "5", []),
            new("enabled", "Enabled", Kind.Boolean, null, true, null, "true", []),
            new("key", "API key", Kind.Secret, null, false, null, null, []),
            new("token", "Access token", Kind.Secret, null, false, null, null, []),
            new("other", "Another key", Kind.Secret, null, false, null, null, []),
            new("studio.key", "Studio key", Kind.Secret, null, false, null, null, []),
        ];
        internal Func<Request, Task<Result>>? OnWrite;
        internal SettingsHost()
        {
            Store.Saved.Add(Store.First);
            Session = Store.Next = MenuSession(Store.First);
            var studio = Editor("studio", "Studio");
            var web = new RuntimeCompanionPackage("web", "Studio - Web tools", "1.0.0", new('b', 64),
                PackageReadinessState.Ready, false, false);
            Session.ReadPage = _ => Task.FromResult(new RuntimeCompanionPackagePage(Session.Snapshot.RuntimeInstanceId,
                5, 1, RuntimeBootstrapState.Ready, false, 0, 2, [studio.Package, web]));
            Session.Menu = request => Task.FromResult(new RuntimeCompanionMenuPage(request, 1, [studio], default));
            Session.Metadata = request => new(request.Key, new('c', 64), 0, 1, 1, [Settings], [Entry]);
            Fields = Schema.Select((field, index) =>
            {
                var package = index == 6 ? studio.Package : web;
                return new RuntimeCompanionSetting(package,
                    CompanionSettingRules.Identity(package, field), field.Key, field.Label, field.Kind);
            }).ToArray();
            Session.Fields = Respond;
        }

        internal Task<Result> Respond(Request request)
        {
            Assert.Equal(Session.Snapshot.RuntimeInstanceId, request.RuntimeInstanceId);
            Assert.Equal(5, request.SessionGeneration);
            Assert.True(CompanionManagementRules.Valid(request));
            Calls.Add(request.Operation);
            if (request.Operation == "settings")
                return Task.FromResult(new Result(request, "settings", "Settings", "", [], request.Page == 0)
                    { Settings = new(Fields.Skip(request.Page * Result.PageSize).Take(Result.PageSize).ToArray(),
                        request.Page == 0 ? Groups : []) });
            var index = Array.FindIndex(Fields, f => f.Identity == request.Id);
            Assert.InRange(index, 0, Schema.Length - 1);
            if (request.Operation == "setting")
                return Task.FromResult(new Result(request, "setting", "Open", "", [], Ticket: Guid.NewGuid())
                    { Editor = new(Schema[index], Schema[index].Kind == Kind.Secret, null) });
            return OnWrite!(request);
        }
    }

    [Fact]
    public Task SharedFieldsGroupWithPreparedSettingsAndSecretInputStaysInTheShell()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var host = new SettingsHost();
            var surfaces = new List<Surface>();
            await using var model = new RemoteHostsViewModel(host.Store, () =>
            {
                surfaces.Add(new());
                return surfaces[^1];
            });
            var view = new RemoteHostsView { DataContext = model };
            var window = new Window { Width = 390, Height = 625, Content = view };
            async Task Press(Button button)
            {
                Assert.True(button.IsEffectivelyVisible && button.Focus(NavigationMethod.Tab));
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
                window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
                await WaitForUiAsync();
                window.UpdateLayout();
            }
            Button Find(string caption) => Assert.Single(view.GetVisualDescendants().OfType<Button>(),
                b => b.IsEffectivelyVisible && b.Content as string == caption);
            try
            {
                window.Show();
                await model.RefreshAsync();
                await model.ConnectAsync(Assert.Single(model.Profiles));
                await model.Preparation;
                Assert.Empty(surfaces);
                Assert.Equal(["settings", "settings"], host.Calls);
                Assert.Empty(model.MenuViews);
                Assert.Empty(model.Pins);
                await model.NavigateAsync("settings");
                window.UpdateLayout();
                var menu = Assert.Single(view.GetVisualDescendants().OfType<CompanionSettingsMenu>());
                Button For(object row) => menu.GetVisualDescendants().OfType<Button>().Single(b => b.CommandParameter == row);
                var root = Assert.Single(model.SettingsEntries, e => e.CanToggle);
                var web = Assert.Single(model.SettingsEntries, e => e.IsChild);
                Assert.Equal("Web tools", web.Title);
                Assert.False(web.Row.CanOpen);
                await Press(For(root));
                var launcher = For(web.Row);
                await Press(launcher);
                Assert.True(model.ShowPresentationHeader && web.Row.Current);
                Assert.False(model.ShowingPresentation || model.ShowSettingsMenu || model.ShowAppearance);
                var page = Assert.IsType<CompanionFieldPage>(model.FieldPage);
                Assert.Equal(6, page.Settings.Count);
                await Press(view.GetVisualDescendants().OfType<Button>().Single(b => b.CommandParameter == page.Settings[3]));
                var secret = Assert.IsType<CompanionFieldPage.Edit>(page.Editor);
                var box = Assert.Single(view.GetVisualDescendants().OfType<TextBox>(), t => t.IsEffectivelyVisible);
                Assert.Equal('●', box.PasswordChar);
                Assert.False(box.IsUndoEnabled);
                Assert.True(secret.CanClear);
                Assert.Empty(secret.Value);
                box.Text = "fixture-secret";
                Assert.Equal("fixture-secret", secret.Value);
                await Press(view.FindControl<Button>("DetailBack")!);
                Assert.Empty(secret.Value);
                Assert.Null(page.Editor);
                Assert.Null(model.FieldPage);
                Assert.True(launcher.IsFocused && root.ShowChildren);
                Assert.Empty(surfaces);
                await Press(For(root.Row));
                var original = Assert.IsAssignableFrom<Control>(model.PresentationContent);
                await Press(Find("Credentials"));
                var protectedPage = Assert.IsType<CompanionFieldPage>(model.FieldPage);
                Assert.Null(model.PresentationContent);
                await protectedPage.EditFieldAsync(Assert.Single(protectedPage.Settings));
                var edit = Assert.IsType<CompanionFieldPage.Edit>(protectedPage.Editor);
                edit.Value = "test-only-credential";
                window.Width = 1150;
                await WaitForUiAsync();
                window.UpdateLayout();
                Assert.True(model.ShowSettingsMenu && model.WideSettings && !model.ShowPresentationHeader);
                Assert.Same(protectedPage, model.FieldPage);
                await Press(Find("Package settings"));
                Assert.Empty(edit.Value);
                Assert.Same(original, model.PresentationContent);
                Assert.Single(surfaces);
                Assert.Empty(host.Session.Updates);
                Assert.DoesNotContain("setting-save", host.Calls);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task StackContributorOpensThePreparedSettingsMenuAndItsShellCredentials()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var host = new SettingsHost();
            var editor = Editor("studio", "Studio") with { StackContributor = true };
            host.Session.Menu = request => Task.FromResult(new RuntimeCompanionMenuPage(request, 1, [editor], default));
            var surface = new Surface();
            await using var model = new RemoteHostsViewModel(host.Store, () => surface);
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            await model.Preparation;
            await model.NavigateAsync("stacks");
            var contributor = Assert.Single(model.StackPackages);
            await model.SelectViewAsync(contributor);
            Assert.True(model.OnSettings && model.WideSettings && model.ShowSettingsMenu);
            Assert.False(model.ShowPresentationHeader);
            Assert.Same(surface.Content, model.PresentationContent);
            Assert.Same(contributor, model.FieldTabs);
            await model.OpenFieldsAsync(contributor);
            Assert.Same(contributor, model.FieldPage!.Row);
            model.Compact = true;
            Assert.True(model.ShowPresentationHeader && !model.ShowSettingsMenu);
            model.CloseDetail();
            Assert.True(model.ShowSettingsMenu);
            Assert.Null(model.FieldPage);
            await model.SelectViewAsync(contributor);
            Assert.Same(surface.Content, model.PresentationContent);
            Assert.Empty(host.Session.Updates);
            Assert.Equal(0, surface.Disposals);
        });

    [Fact]
    public Task LateMenuRecognizesAnEditorOpenedFromPackagesWithoutRecreatingIt()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var host = new SettingsHost();
            var menu = new TaskCompletionSource<RuntimeCompanionMenuPage>(TaskCreationOptions.RunContinuationsAsynchronously);
            RuntimeCompanionMenuRequest? pending = null;
            host.Session.Menu = request =>
            {
                pending = request;
                return menu.Task;
            };
            var surface = new Surface();
            await using var model = new RemoteHostsViewModel(host.Store, () => surface) { Compact = true };
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            await model.NavigateAsync("packages");
            await model.InspectPackageAsync(model.Catalog!.Rows[0]);
            Assert.Same(surface.Content, model.PresentationContent);
            Assert.Null(model.FieldTabs);
            menu.SetResult(new(pending!, 1, [Editor("studio", "Studio")], default));
            await WaitForUiAsync();
            Assert.True(model.OnSettings && model.ShowPresentationHeader);
            Assert.Same(model.PackageSettings.Single(row => row.CanOpen), model.FieldTabs);
            model.Compact = false;
            Assert.True(model.ShowSettingsMenu && !model.ShowPresentationHeader);
            Assert.Same(surface.Content, model.PresentationContent);
            Assert.Equal(0, surface.Disposals);
            Assert.Empty(host.Session.Updates);
        });

    [Fact]
    public Task SharedFieldWritesUseOneTicketAndNeverEchoOrRetryAnUncertainChange()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var host = new SettingsHost();
            await using var model = new RemoteHostsViewModel(host.Store);
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            await model.NavigateAsync("settings");
            await model.SelectViewAsync(model.PackageSettings.Single(row => !row.CanOpen));
            var page = Assert.IsType<CompanionFieldPage>(model.FieldPage);
            Request? sent = null;
            host.OnWrite = request =>
            {
                sent = request;
                return Task.FromResult(new Result(request with { Answers = null }, "done", "Saved", "", []));
            };
            foreach (var (index, expected) in new[] { (0, "exa"), (1, "20"), (2, "false") })
            {
                await page.EditFieldAsync(page.Settings[index]);
                var edit = Assert.IsType<CompanionFieldPage.Edit>(page.Editor);
                Assert.Equal(host.Schema[index].DefaultValue, edit.Answer);
                if (edit.Select) edit.Option = edit.Field.Options[1];
                if (edit.Text) edit.Value = expected;
                if (edit.Boolean) edit.Enabled = false;
                await page.ApplyEditAsync(edit);
                Assert.Null(page.Editor);
                Assert.Equal(expected, Assert.Single(sent!.Answers!.Values));
                Assert.Equal(edit.Ticket, sent.Ticket);
                Assert.Equal(host.Fields[index].Identity, sent.Id);
                Assert.Equal("Saved on the Host.", page.Message);
            }
            await page.EditFieldAsync(page.Settings[3]);
            var clear = Assert.IsType<CompanionFieldPage.Edit>(page.Editor);
            page.ReviewClearCommand.Execute(clear);
            Assert.True(clear.ConfirmClear);
            await page.ApplyEditAsync(clear);
            Assert.Equal("setting-clear", sent!.Operation);
            Assert.Null(sent.Answers);
            await page.EditFieldAsync(page.Settings[3]);
            var secret = Assert.IsType<CompanionFieldPage.Edit>(page.Editor);
            secret.Value = new string('漢', 2048);
            await page.ApplyEditAsync(secret);
            Assert.Same(secret, page.Editor);
            Assert.Contains("shorter", page.Message);
            host.OnWrite = request => throw new IOException(Assert.Single(request.Answers!.Values));
            secret.Value = "fixture-secret";
            await page.ApplyEditAsync(secret);
            await page.ApplyEditAsync(secret);
            Assert.Null(page.Editor);
            Assert.Empty(secret.Value);
            Assert.DoesNotContain("fixture-secret", page.Message);
            Assert.Contains("check it", page.Message);
            Assert.Equal(4, host.Calls.Count(op => op == "setting-save"));
            await page.EditFieldAsync(page.Settings[3]);
            var newEdit = Assert.IsType<CompanionFieldPage.Edit>(page.Editor);
            newEdit.Value = "test-only-value";
            model.ReloadMenuCommand.Execute(null);
            Assert.Empty(newEdit.Value);
            Assert.Null(model.FieldPage);
            await page.ApplyEditAsync(newEdit);
            Assert.Equal(4, host.Calls.Count(op => op == "setting-save"));
        });

    [Fact]
    public Task LateWorkerParentKeepsTheOpenBrowserEditorAndItsArtwork()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var host = new SettingsHost { Groups = [new("studio", "web")] };
            var last = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
            Request? pending = null;
            host.Session.Fields = request =>
            {
                if (request.Page == 0) return host.Respond(request);
                pending = request;
                return last.Task;
            };
            await using var model = new RemoteHostsViewModel(host.Store, () => new Surface());
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            await model.Preparation;
            await model.NavigateAsync("settings");
            var row = Assert.Single(model.PackageSettings);
            var artwork = row.Artwork;
            await model.SelectViewAsync(row);
            var content = Assert.IsAssignableFrom<Control>(model.PresentationContent);
            last.SetResult(await host.Respond(pending!));
            await WaitForUiAsync();
            var child = Assert.Single(model.SettingsEntries, e => e.IsChild);
            Assert.Same(row, child.Row);
            Assert.True(child.Visible && child.Row.Current && child.Parent!.ShowChildren);
            Assert.Same(artwork, child.Row.Artwork);
            Assert.Same(content, model.PresentationContent);
            host.Session.Fields = host.Respond;
            host.Groups = [new("studio", "web"), new("web", "studio")];
            model.ReloadMenuCommand.Execute(null);
            Assert.NotEmpty(model.FieldDiscoveryNotice);
            Assert.Empty(Assert.Single(model.PackageSettings).Fields);
            Assert.False(Assert.Single(model.SettingsEntries).IsChild);
        });

    [Fact]
    public Task CompactBackFindsTheSamePackageAfterLateGroupingRebuildsTheMenu()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var host = new SettingsHost { Groups = [new("studio", "web")] };
            var last = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
            Request? pending = null;
            host.Session.Fields = request =>
            {
                if (request.Page == 0) return host.Respond(request);
                pending = request;
                return last.Task;
            };
            await using var model = new RemoteHostsViewModel(host.Store, () => new Surface());
            var view = new RemoteHostsView { DataContext = model };
            var window = new Window { Width = 390, Height = 625, Content = view };
            try
            {
                window.Show();
                await model.RefreshAsync();
                await model.ConnectAsync(Assert.Single(model.Profiles));
                await model.Preparation;
                await model.NavigateAsync("settings");
                window.UpdateLayout();
                var row = Assert.Single(model.PackageSettings);
                var menu = Assert.Single(view.GetVisualDescendants().OfType<CompanionSettingsMenu>());
                Button Launcher() => menu.GetVisualDescendants().OfType<Button>().Single(b => b.CommandParameter == row);
                Assert.True(Launcher().Focus(NavigationMethod.Tab));
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
                window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
                await WaitForUiAsync();
                Assert.True(model.ShowPresentationHeader && row.Current);
                last.SetResult(await host.Respond(pending!));
                await WaitForUiAsync();
                Assert.True(Assert.Single(model.SettingsEntries, e => e.Row == row).IsChild);
                model.CloseDetail();
                await WaitForUiAsync();
                window.UpdateLayout();
                Assert.True(Launcher().IsFocused);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task LateCredentialsKeepAManuallyCollapsedSettingsGroupClosed()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var host = new SettingsHost();
            var root = Editor("parent", "Parent");
            var child = Editor("studio", "Studio", "parent");
            host.Session.ReadPage = _ => Task.FromResult(new RuntimeCompanionPackagePage(host.Session.Snapshot.RuntimeInstanceId,
                5, 1, RuntimeBootstrapState.Ready, false, 0, 2, [root.Package, child.Package]));
            host.Session.Menu = request => Task.FromResult(new RuntimeCompanionMenuPage(request, 2, [root, child], default));
            host.Session.Metadata = request => new(request.Key, new('c', 64), 0, 1, 1,
                [request.Key.PackageId == "parent" ? root.View! : child.View!], [Entry]);
            var pending = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
            Request? discovery = null;
            host.Session.Fields = request =>
            {
                discovery = request;
                return pending.Task;
            };
            await using var model = new RemoteHostsViewModel(host.Store, () => new Surface());
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            await model.Preparation;
            await model.NavigateAsync("settings");
            var parent = Assert.Single(model.SettingsEntries, e => e.CanToggle);
            var studio = Assert.Single(model.SettingsEntries, e => e.IsChild);
            await model.SelectViewAsync(studio.Row);
            Assert.True(parent.ShowChildren);
            model.ToggleSettingsGroupCommand.Execute(parent);
            Assert.False(parent.ShowChildren);
            pending.SetResult(new(discovery!, "settings", "Settings", "", []) { Settings = new([host.Fields[6]], []) });
            await WaitForUiAsync();
            Assert.Same(studio.Row, model.FieldTabs);
            Assert.False(parent.ShowChildren);
            Assert.False(studio.Visible);
        });

    [Fact]
    public Task SharedFieldsMustBelongToTheCompletePackageCatalog()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var host = new SettingsHost { Groups = [] };
            for (var i = 0; i < 6; i++)
            {
                var field = host.Fields[i];
                host.Fields[i] = field with { Package = field.Package with { PackageId = "absent" } };
            }
            await using var model = new RemoteHostsViewModel(host.Store);
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            Assert.NotEmpty(model.FieldDiscoveryNotice);
            Assert.Empty(Assert.Single(model.PackageSettings).Fields);
        });

    [Fact]
    public Task SharedFieldDiscoveryResumesAfterPackageWorkWithoutRestartingPreparedViews()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var host = new SettingsHost();
            var session = host.Session;
            var initial = await session.ReadPage!(0);
            var changes = System.Threading.Channels.Channel.CreateUnbounded<RuntimeCompanionPackagePage>();
            var observed = System.Threading.Channels.Channel.CreateUnbounded<long>();
            session.ReadPage = _ => Task.FromResult(initial with { PackageOperationActive = true });
            session.WaitPage = (page, token) =>
            {
                observed.Writer.TryWrite(page.SequenceId);
                return changes.Reader.ReadAsync(token).AsTask();
            };
            async Task Change(long sequence, bool active)
            {
                changes.Writer.TryWrite(initial with { SequenceId = sequence, PackageOperationActive = active });
                Assert.Equal(sequence, await observed.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            }
            var surfaces = new List<Surface>();
            await using var model = new RemoteHostsViewModel(host.Store, () =>
            {
                surfaces.Add(new());
                return surfaces[^1];
            });
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            await model.Preparation;
            Assert.Equal(initial.SequenceId, await observed.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            var studio = Assert.Single(model.PackageSettings);
            Assert.Empty(host.Calls);
            await Change(2, false);
            await model.NavigateAsync("settings");
            await model.SelectViewAsync(model.PackageSettings.Single(r => !r.CanOpen));
            var page = Assert.IsType<CompanionFieldPage>(model.FieldPage);
            await page.EditFieldAsync(page.Settings[3]);
            var edit = Assert.IsType<CompanionFieldPage.Edit>(page.Editor);
            edit.Value = "fixture-secret";
            await Change(3, true);
            Assert.Empty(edit.Value);
            Assert.Null(model.FieldPage);
            Assert.Same(studio, Assert.Single(model.PackageSettings));
            Assert.Empty(studio.Fields);
            var delayed = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
            Request? late = null;
            session.Fields = request =>
            {
                late = request;
                return delayed.Task;
            };
            await Change(4, false);
            await Change(5, true);
            delayed.SetResult(await host.Respond(late!));
            await WaitForUiAsync();
            Assert.Same(studio, Assert.Single(model.PackageSettings));
            session.Fields = host.Respond;
            await Change(6, false);
            Assert.Equal(2, model.PackageSettings.Count);
            Assert.Single(studio.Fields);
            await model.SelectViewAsync(studio);
            Assert.NotNull(model.PresentationContent);
            Assert.Single(surfaces);
        });

    [Fact]
    public Task WrongOrLateFieldDescriptionsNeverReplaceTheCurrentEditor()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var host = new SettingsHost();
            var original = host.Fields[6];
            host.Fields[6] = original with { Identity = host.Fields[0].Identity };
            await using var model = new RemoteHostsViewModel(host.Store);
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            Assert.Single(model.PackageSettings);
            Assert.NotEmpty(model.FieldDiscoveryNotice);
            host.Fields[6] = original;
            var delayed = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
            Request? pending = null;
            host.Session.Fields = request =>
            {
                if (request.Operation == "settings") return host.Respond(request);
                if (request.Id == host.Fields[0].Identity)
                {
                    pending = request;
                    return delayed.Task;
                }
                return Task.FromResult(new Result(request, "setting", "Open", "", [], Ticket: Guid.NewGuid())
                {
                    Editor = new(host.Schema[3] with { Description = "changed" }, false, null),
                });
            };
            model.ReloadMenuCommand.Execute(null);
            await model.NavigateAsync("settings");
            await model.SelectViewAsync(model.PackageSettings.Single(row => !row.CanOpen));
            var page = Assert.IsType<CompanionFieldPage>(model.FieldPage);
            await page.EditFieldAsync(page.Settings[3]);
            Assert.Null(page.Editor);
            Assert.Contains("Couldn’t open", page.Message);
            var read = page.EditFieldAsync(page.Settings[0]);
            model.OpenAppearanceCommand.Execute(null);
            delayed.SetResult(await host.Respond(pending!));
            await read;
            Assert.Null(page.Editor);
            Assert.Null(model.FieldPage);
            Assert.True(model.ShowAppearance);
        });
}
