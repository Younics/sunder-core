using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Sunder.App.Tests.TestSupport;
using Sunder.App.ViewModels;
using Sunder.App.Views;
using Sunder.Companions;
using Sunder.Runtime.Contracts;
using Xunit;
using Item = Sunder.Runtime.Contracts.RuntimeCompanionManagementItem;
using Request = Sunder.Runtime.Contracts.RuntimeCompanionManagementRequest;
using Result = Sunder.Runtime.Contracts.RuntimeCompanionManagementResult;

namespace Sunder.App.Tests;

public sealed partial class RemoteHostsViewModelTests
{
    private const string MarketPackage = "example.notes";

    private static Result MarketPage(Request request, bool allowed)
    {
        Item item = request.Operation switch
        {
            "installed" => new("enabled", MarketPackage, "Notes", "Enabled", "1.2.3"),
            "details" => new("disable", MarketPackage, "Disable", "", "1.2.3"),
            "packages" => new("package", MarketPackage, "Notes", "Summary", "1.2.3"),
            "package" => new("track", MarketPackage, "1.2.3", "Follow latest", "1.2.3"),
            "stacks" => new("stack", "team-notes", "Team notes", "Summary"),
            "stack" => new("requirement", MarketPackage, "Notes", "Required"),
            _ => throw new InvalidDataException(),
        };
        return new(request, "page", "Packages", "", [item], ManagePackages: allowed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LocalWelcomeBrowsesBothMarketplacesAndOpensTheLayoutDevicePicker(bool installedViews)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var store = new Directory();
            var local = new RememberedHost("This device", new(store.First.Profile.Host, Guid.Empty), new('d', 64));
            var session = installedViews ? MenuSession(local) : new Session(local);
            session.Snapshot = session.Snapshot with { Navigation = new() };
            session.Management = request => Task.FromResult(MarketPage(request, false));
            await using var model = new RemoteHostsViewModel(store)
            {
                Workspace = (_, _, _) => Task.FromResult<IRemoteSession?>(session), Loopback = store, SystemReduceMotion = true,
            };
            var window = new RemoteHostsWindow { DataContext = model };
            window.Show();
            try
            {
                await model.OpenWorkspaceAsync(null);
                Assert.True(model.Connected);
                window.UpdateLayout();
                Assert.DoesNotContain(window.GetVisualDescendants(), c => c is CompanionDrawer or DevicePicker
                    or CompanionHome or CompanionMarket or CompanionSettingsMenu or CompanionFieldEditor or TextBox);
                foreach (var width in new[] { 1040, 360 })
                {
                    window.Width = width;
                    window.Height = 640;
                    await WaitForUiAsync();
                    window.UpdateLayout();
                    var welcome = Assert.Single(window.GetVisualDescendants().OfType<CompanionWelcome>(), c => c.IsEffectivelyVisible);
                    Assert.Equal(installedViews, model.MenuViews.Count > 0);
                    if (!model.Compact) Assert.Equal(installedViews, model.Middle.Items.Count > 0);
                    var actions = welcome.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();
                    Assert.Equal(["Browse Stacks", "Browse Packages", "Pair a device"], actions.Select(b => b.Content));
                    Assert.Same(actions[0], Assert.Single(actions, b => b.Classes.Contains("primary-action")));
                    void Click(string label)
                    {
                        window.UpdateLayout();
                        ManagementWindowAssert.Click(window, Assert.Single(welcome.GetVisualDescendants().OfType<Button>(),
                            button => button.IsEffectivelyVisible && Equals(button.Content, label)));
                    }
                    foreach (var destination in new[] { "Stacks", "Packages" })
                    {
                        Click($"Browse {destination}");
                        Assert.True(model.ShowHomeContent && model.CanCloseHome);
                        Assert.Equal(destination, model.HomeTitle);
                        Assert.True(model.Market!.Marketplace && model.Market.ReadOnly);
                        window.UpdateLayout();
                        var market = Assert.Single(window.GetVisualDescendants().OfType<CompanionMarket>());
                        Assert.True(market.IsEffectivelyVisible);
                        Assert.Same(model.Market, market.DataContext);
                        model.ShowViews();
                    }
                    Click("Pair a device");
                    window.UpdateLayout();
                    Assert.True(model.DevicesOpen);
                    Assert.Equal(width == 360, model.DrawerOpen);
                    var popover = Assert.Single(window.GetVisualDescendants().OfType<DevicePicker>(), c => c.IsEffectivelyVisible);
                    Assert.Same(model.Picker, popover.DataContext);
                    Assert.True(Assert.Single(model.Picker!.Rows).Selected);
                    Assert.True(model.Picker.CanAdd);
                }
                Assert.Empty(session.Updates);
                Assert.Equal(0, store.Enrollments);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task ReadOnlyPairingCanInspectPackagesAndStacksWithoutChangingSharedNavigation()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var directory = new Directory();
            directory.Saved.Add(directory.First);
            var session = directory.Next = new Session(directory.First);
            var calls = new List<Request>();
            session.Management = request =>
            {
                calls.Add(request);
                return Task.FromResult(MarketPage(request, false));
            };
            await using var model = new RemoteHostsViewModel(directory) { Compact = true };
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            await model.NavigateAsync("packages");
            var packages = model.Market!;
            await packages.SwitchAsync("installed");
            Assert.True(packages.ReadOnly);
            Assert.False(packages.CanUpdate);
            await packages.UpdateAllAsync();
            var stale = Assert.Single(packages.Rows);
            await packages.ChooseAsync(stale);
            Assert.False(Assert.Single(packages.Rows).CanChoose);
            await packages.ChooseAsync(packages.Rows[0]);
            await packages.SwitchAsync("marketplace");
            await packages.ChooseAsync(stale);
            await packages.ChooseAsync(Assert.Single(packages.Rows));
            Assert.False(Assert.Single(packages.Rows).CanChoose);
            model.Compact = false;
            Assert.True(model.ShowHome);
            await model.NavigateAsync("stacks");
            var stacks = model.Market!;
            Assert.NotSame(packages, stacks);
            await stacks.SwitchAsync("marketplace");
            await stacks.ChooseAsync(Assert.Single(stacks.Rows));
            Assert.False(Assert.Single(stacks.Rows).CanChoose);
            await model.NavigateAsync("settings");
            Assert.Null(model.Market);
            await model.NavigateAsync("packages");
            Assert.Same(packages, model.Market);
            Assert.True(packages.Details);
            Assert.Equal(["installed", "details", "packages", "package", "stacks", "stack"],
                calls.Select(c => c.Operation));
            Assert.Empty(session.Updates);
        });

    [Fact]
    public Task InstalledAndMarketplaceArtworkRejectsMixedAndCorruptRepliesAndRetiresLateImages()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var session = new Session(new Directory().First);
            var instance = session.Snapshot.RuntimeInstanceId;
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
            var digest = Convert.ToHexStringLower(SHA256.HashData(png));
            Result Icon(Request request, string hash, int size, byte[] bytes)
                => new(request, "icon", "Icon", "", [], Icon: new(hash, size, bytes));
            var installed = new CompanionPackageIcon("Notes", MarketPackage, "1.2.3");
            var chunks = new List<Request>();
            session.Management = request =>
            {
                chunks.Add(request);
                return Task.FromResult(Icon(request, request.Page == 0 ? digest : new('a', 64),
                    RuntimeBrowserChunk.MaxBytes + 1, new byte[request.Page == 0 ? RuntimeBrowserChunk.MaxBytes : 1]));
            };
            await Assert.ThrowsAsync<InvalidDataException>(() => installed.LoadAsync(session, instance, default));
            var first = new Request(instance, "installed-icon", MarketPackage, "1.2.3");
            Assert.Equal([first, first with { Page = 1 }], chunks);
            Assert.Null(installed.Image);
            session.Management = request => Task.FromResult(Icon(request, new('a', 64), png.Length, png));
            await Assert.ThrowsAsync<InvalidDataException>(() => installed.LoadAsync(session, instance, default));
            Assert.Equal("N", installed.Glyph);

            var delayed = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
            var expected = first with { Operation = "package-icon" };
            var catalog = new RemoteHostsViewModel.PackagePage(await session.ReadPackagesAsync(instance, 0, default));
            var market = new CompanionMarketViewModel(session, instance, false, default, () => { });
            market.ShowIcons(catalog);
            chunks.Clear();
            session.Management = request =>
            {
                if (request.Operation is "installed" or "packages") return Task.FromResult(MarketPage(request, false));
                chunks.Add(request);
                return request == expected ? delayed.Task : Task.FromResult(Icon(request, digest, png.Length, png));
            };
            await market.SwitchAsync("installed");
            var visible = Assert.Single(market.Rows).Artwork!;
            Assert.NotNull(visible.Image);
            await market.SwitchAsync("marketplace");
            Assert.Null(visible.Image);
            Assert.Equal([first, expected], chunks);
            var previous = Assert.Single(market.Rows).Artwork!;
            market.ShowIcons(null);
            delayed.SetResult(Icon(expected, digest, png.Length, png));
            await WaitForUiAsync();
            Assert.Null(previous.Image);
            Assert.Empty(market.Message);
            market.ShowIcons(catalog);
            await WaitForUiAsync();
            Assert.NotNull(previous.Image);
            market.ShowIcons(null);
            Assert.Null(previous.Image);
        });

    [Fact]
    public Task MatchingPackageIconsShareVerifiedBytesOnlyAfterCheckingEachFirstChunk()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var session = new Session(new Directory().First);
            var png = new byte[RuntimeBrowserChunk.MaxBytes + 1];
            Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=")
                .CopyTo(png, 0);
            var digest = Convert.ToHexStringLower(SHA256.HashData(png));
            var chunks = new List<(string?, int)>();
            session.Management = request =>
            {
                chunks.Add((request.Id, request.Page));
                var bytes = request.Page == 0 ? png[..^1] : png[^1..];
                if (request.Id == "damaged") bytes[0] ^= 1;
                return Task.FromResult(new Result(request, "icon", "Icon", "", [], Icon: new(digest, png.Length, bytes)));
            };
            var instance = session.Snapshot.RuntimeInstanceId;
            var first = new CompanionPackageIcon("Studio", "studio", "1.2.3");
            var second = new CompanionPackageIcon("Web", "web", "1.0.0");
            var previous = await first.LoadAsync(session, instance, default);
            Assert.NotNull(previous);
            Assert.Same(previous, await second.LoadAsync(session, instance, default, previous));
            Assert.Equal([("studio", 0), ("studio", 1), ("web", 0)], chunks);
            Assert.NotSame(first.Image, second.Image);
            first.Clear();
            Assert.NotNull(second.Image);
            second.Clear();
            var damaged = new CompanionPackageIcon("Damaged", "damaged", "1.0.0");
            await Assert.ThrowsAsync<InvalidDataException>(() => damaged.LoadAsync(session, instance, default, previous));
            previous.Bytes[^1] ^= 1;
            await Assert.ThrowsAsync<InvalidDataException>(() => second.LoadAsync(session, instance, default, previous));
            Assert.Null(second.Image);
        });

    [Fact]
    public async Task PinningTheLatestVersionSendsAnExactInstallAndIgnoresStaleRows()
    {
        var session = new Session(new Directory().First);
        var instance = session.Snapshot.RuntimeInstanceId;
        var market = new CompanionMarketViewModel(session, instance, false, default, () => { });
        var actions = new List<Request>();
        session.Management = request =>
        {
            if (request.Operation is "packages" or "package") return Task.FromResult(MarketPage(request, true));
            actions.Add(request);
            return Task.FromResult(new Result(request, "review", "Pin exact package version", "Notes 1.2.3", [],
                Ticket: Guid.NewGuid(), ManagePackages: true));
        };
        await market.SwitchAsync("marketplace");
        await market.ChooseAsync(Assert.Single(market.Rows));
        var stale = Assert.Single(market.Rows);
        await market.BackToListAsync();
        await market.ChooseAsync(Assert.Single(market.Rows));
        await market.PinAsync(stale);
        Assert.Empty(actions);
        await market.PinAsync(Assert.Single(market.Rows));
        Assert.True(market.HasReview);
        Assert.Equal(new Request(instance, "install", MarketPackage, "1.2.3"), Assert.Single(actions));
    }

    [Fact]
    public Task ConfirmationIsSingleUseAndAnObservedCatalogChangeRefreshesInstalledOnce()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var directory = new Directory();
            var session = new Session(directory.First);
            var calls = new List<Request>();
            var observation = Guid.NewGuid();
            var approval = Guid.NewGuid();
            session.Management = request =>
            {
                calls.Add(request);
                return Task.FromResult<Result>(request.Operation switch
                {
                    "discard" => new(request, "done", "Cancelled", "", [], ManagePackages: true),
                    "disable" => new(request, "review", "Disable", MarketPackage, [], Ticket: approval = Guid.NewGuid(), ManagePackages: true),
                    "confirm" => new(request, "working", "Applying", "", [], Ticket: observation, ManagePackages: true),
                    "status" => new(request, "done", "Packages changed", "Done", [], ManagePackages: true),
                    _ => MarketPage(request, true),
                });
            };
            var market = new CompanionMarketViewModel(session, session.Snapshot.RuntimeInstanceId, false, default, () => { });
            await market.SwitchAsync("installed");
            await market.ChooseAsync(Assert.Single(market.Rows));
            await market.ChooseAsync(Assert.Single(market.Rows));
            var cancelled = market.Decision!;
            await market.DiscardAsync(cancelled);
            await market.ChooseAsync(Assert.Single(market.Rows));
            await market.ConfirmAsync(cancelled);
            var review = market.Decision!;
            var applying = market.ConfirmAsync(review);
            Assert.True(market.Applying);
            market.ChangedOnHost();
            await market.ConfirmAsync(review);
            await applying;
            Assert.True(market.HasOutcome);
            await market.ReturnAsync();
            Assert.False(market.Busy);
            Assert.Equal(["installed", "details", "disable", "discard", "disable", "confirm", "status", "installed"],
                calls.Select(c => c.Operation));
            Assert.Equal(cancelled.Ticket, calls[3].Ticket);
            Assert.Equal(approval, calls[5].Ticket);
            Assert.Equal(observation, calls[6].Ticket);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task UnknownResultAndReconnectionNeverReplayOrRetargetPackageChanges(bool automatic)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var directory = new Directory();
            directory.Saved.Add(directory.First);
            var session = directory.Next = new Session(directory.First);
            var pending = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
            var confirms = 0;
            session.Management = request => request.Operation switch
            {
                "update-all" => Task.FromResult(new Result(request, "review", "Update", MarketPackage, [],
                    Ticket: Guid.NewGuid(), ManagePackages: true)),
                "confirm" => ++confirms == 1 ? throw new IOException("sensitive-marker") : pending.Task,
                _ => Task.FromResult(MarketPage(request, true)),
            };
            await using var model = new RemoteHostsViewModel(directory);
            await model.RefreshAsync();
            await model.ConnectAsync(Assert.Single(model.Profiles));
            model.ShowPackages();
            var market = model.Market!;
            await market.SwitchAsync("installed");
            await market.UpdateAllAsync();
            var lost = market.Decision!;
            await market.ConfirmAsync(lost);
            await market.ConfirmAsync(lost);
            Assert.Equal("error", market.Decision!.State);
            Assert.Contains("Check Installed", market.Decision.Description);
            Assert.DoesNotContain("sensitive-marker", market.Decision.Description);
            await market.ReturnAsync();
            await market.UpdateAllAsync();
            var outstanding = market.Decision!;
            var applying = market.ConfirmAsync(outstanding);
            var readbacks = new List<Request>();
            var replacement = directory.Next = new Session(directory.First);
            replacement.Snapshot = session.Snapshot with { RuntimeInstanceId = Guid.NewGuid() };
            replacement.Management = request =>
            {
                readbacks.Add(request);
                return Task.FromResult(MarketPage(request, false));
            };
            if (automatic)
            {
                session.Change.SetException(new IOException());
                await AsyncAssert.WaitForConditionAsync(() => session.Disposed && model.Connected);
                Assert.True(model.ShowingPackages && model.Market!.Installed && model.Market.ReadOnly);
                Assert.Equal(new Request(replacement.Snapshot.RuntimeInstanceId, "installed"), Assert.Single(readbacks));
            }
            else
            {
                await model.BackAsync();
                Assert.Contains("may have been applied", model.Notice);
                await model.ConnectAsync(Assert.Single(model.Profiles));
                Assert.Empty(readbacks);
            }
            if (automatic) Assert.Contains("may have been applied", model.Notice);
            pending.SetResult(new(new(session.Snapshot.RuntimeInstanceId, "confirm", Ticket: outstanding.Ticket),
                "done", "Updated", "", [], ManagePackages: true));
            await applying;
            await market.ConfirmAsync(outstanding);
            await market.UpdateAllAsync();
            Assert.Equal(2, confirms);
            Assert.NotSame(market, model.Market);
            Assert.Null(model.Market!.Decision);
            Assert.Null(market.Decision);
        });

    [Fact]
    public void ManagementRejectsMixedResponsesAndInvalidApprovals()
    {
        var instance = Guid.NewGuid();
        var request = new Request(instance, "package", MarketPackage);
        var row = Assert.Single(MarketPage(request, true).Items);
        foreach (var item in new[] { row with { Id = "other" }, row with { Kind = "disable" },
            row with { Description = "unsafe\u202e" }, row with { Description = new('a', 513) } })
            Assert.False(CompanionManagementRules.Matches(request, new(request, "page", "Title", "", [item])));
        Assert.False(CompanionManagementRules.Matches(request, new(request, "page", "Title", "", [row, row])));
        var confirm = new Request(instance, "confirm", Ticket: Guid.NewGuid());
        Assert.False(CompanionManagementRules.Valid(confirm with { Query = "extra" }));
        Assert.False(CompanionManagementRules.Valid(confirm with { Ticket = Guid.Empty }));
        Assert.False(CompanionManagementRules.Matches(confirm, new(confirm, "review", "Title", "Review", [],
            Ticket: Guid.NewGuid(), ManagePackages: true)));
        Assert.False(CompanionManagementRules.Matches(confirm, new(confirm, "working", "Title", "", [],
            Ticket: confirm.Ticket, ManagePackages: true)));
        Assert.False(CompanionManagementRules.Valid(request with { Id = "weak..id" }));
        Assert.False(CompanionManagementRules.Valid(request with { Id = "path/file" }));
    }
}
