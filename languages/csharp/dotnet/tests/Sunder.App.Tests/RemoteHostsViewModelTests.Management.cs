using Sunder.App.Tests.TestSupport;
using Sunder.App.ViewModels;
using Sunder.Companions;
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

    [Fact]
    public Task UnknownResultAndReconnectionNeverReplayOrRetargetPackageChanges()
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
            await model.BackAsync();
            Assert.Contains("may have been applied", model.Notice);
            directory.Next = new Session(directory.First);
            await model.ConnectAsync(Assert.Single(model.Profiles));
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
