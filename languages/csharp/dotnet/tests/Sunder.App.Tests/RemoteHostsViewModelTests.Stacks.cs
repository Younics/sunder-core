using Avalonia.Controls;
using Avalonia.VisualTree;
using Sunder.App.Tests.TestSupport;
using Sunder.App.ViewModels;
using Sunder.App.Views;
using Sunder.Companions;
using Sunder.Runtime.Contracts;
using Xunit;
using Request = Sunder.Runtime.Contracts.RuntimeCompanionManagementRequest;
using Result = Sunder.Runtime.Contracts.RuntimeCompanionManagementResult;

namespace Sunder.App.Tests;

public sealed partial class RemoteHostsViewModelTests
{
    private static Result StackPage(Request request) => new Result(request, "page", "Host library", "",
        request.Operation == "stack-library"
            ? [new("stack-entry", "team-notes", "Shared notes", "1 package")]
            : [new("requirement", MarketPackage, "Notes", "Required")]) { ManageStacks = true };

    private static Result StackInputs(Request request) => new Result(request, "form", "Choose actions",
        "Inputs go to the selected packages.", [], Ticket: Guid.NewGuid())
    {
        ManageStacks = true,
        Form = new([new("option", "Create notes", "example.notes · notes · Create", "1"),
            new("secret", "Private value", "example.notes · notes · credential", "", true)]),
    };

    [Fact]
    public Task CompanionStacks_ProtectInputsAcrossLayoutsNavigationCancellationAndLostReplies()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var directory = new Directory();
            var session = directory.Next = new Session(directory.First);
            directory.Saved.Add(directory.First);
            var calls = new List<string>();
            var observed = Guid.NewGuid();
            string[]? submitted = null;
            session.Management = request =>
            {
                calls.Add(request.Operation);
                if (request.Answers is not null) submitted = request.Answers.Values.ToArray();
                return Task.FromResult<Result>(request.Operation switch
                {
                    "stack-library" or "stack-entry" => StackPage(request),
                    "stack-import" => StackInputs(request),
                    "stack-step" => new(request with { Answers = null }, "working", "Preparing review", "", [], Ticket: observed)
                        { ManageStacks = true },
                    "stack-status" when request.Ticket == observed => new(request, "review", "Review", "Create notes", [], Ticket: Guid.NewGuid())
                        { ManageStacks = true },
                    "stack-discard" => new(request, "done", "Cancelled", "", []) { ManageStacks = true },
                    "stack-confirm" => throw new IOException("synthetic-sensitive-marker"),
                    _ => throw new InvalidDataException(),
                });
            };
            await using var model = new RemoteHostsViewModel(directory);
            var dialog = new RemoteHostsWindow(model);
            dialog.Show();
            try
            {
                await model.RefreshAsync();
                await model.ConnectAsync(Assert.Single(model.Profiles));
                await model.NavigateAsync("stacks");
                var market = model.StacksMarket!;
                await market.SwitchAsync("installed");
                Assert.True(market.CanExportStack);
                await market.ChooseAsync(Assert.Single(market.Rows));
                Assert.True(market.SavedStack);
                Assert.False(market.CanInstallRequirements);
                await market.StackActionAsync("stack-packages");
                await market.StackActionAsync("stack-import");
                Assert.True(market.HasForm);
                var first = market.Decision!;
                var input = market.Fields[1];
                await ManagementWindowAssert.CheckLayoutsAsync(dialog, () =>
                {
                    var box = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>(), b => b.IsEffectivelyVisible);
                    Assert.NotEqual('\0', box.PasswordChar);
                    Assert.False(box.IsUndoEnabled);
                    Assert.True(market.Fields[0].Selected);
                }, "stack-inputs");
                input.Value = "synthetic-sensitive-marker";
                await model.NavigateAsync("settings");
                Assert.Empty(input.Value);
                await model.NavigateAsync("stacks");
                input.Value = "discard-me";
                await market.DiscardAsync(first);
                Assert.Empty(input.Value);
                await market.StackActionAsync("stack-import");
                var next = market.Decision!;
                var secret = market.Fields[1];
                secret.Value = new('漢', 1500);
                await market.ContinueAsync(next);
                Assert.Contains("4 KiB", market.Message);
                Assert.Same(next, market.Decision);
                secret.Value = "synthetic-sensitive-marker";
                await market.ContinueAsync(first);
                Assert.Null(submitted);
                await market.ContinueAsync(next);
                Assert.Empty(secret.Value);
                Assert.NotNull(submitted);
                Assert.Equal(["1", "synthetic-sensitive-marker"], submitted);
                Assert.True(market.HasReview);
                var approval = market.Decision!;
                await market.ConfirmAsync(approval);
                await market.ConfirmAsync(approval);
                Assert.Equal("error", market.Decision!.State);
                Assert.DoesNotContain("synthetic-sensitive-marker", market.Decision.Description);
                Assert.Contains("Check the library", market.Decision.Description);
                await market.ReturnAsync();
                Assert.Equal(["stack-library", "stack-entry", "stack-import", "stack-discard", "stack-import",
                    "stack-step", "stack-status", "stack-confirm", "stack-library"], calls);
                await market.ChooseAsync(Assert.Single(market.Rows));
                await market.StackActionAsync("stack-import");
                var last = market.Fields[1];
                last.Value = "clear-on-disconnect";
                await model.BackAsync();
                Assert.Empty(last.Value);
                Assert.Null(model.StacksMarket);
                Assert.Empty(session.Updates);
            }
            finally { dialog.Close(); }
        });

    [Fact]
    public async Task CompanionStacks_UnsupportedAndReadOnlyHostsCannotStartAChange()
    {
        var session = new Session(new Directory().First);
        var calls = new List<string>();
        session.Management = request =>
        {
            calls.Add(request.Operation);
            return request.Operation == "stack-library" ? throw new CompanionRequestException(CompanionMessage.Unsupported)
                : Task.FromResult(MarketPage(request, true));
        };
        var market = new CompanionMarketViewModel(session, session.Snapshot.RuntimeInstanceId, true, default, () => { });
        await market.SwitchAsync("marketplace");
        await market.ChooseAsync(Assert.Single(market.Rows));
        Assert.True(market.ReadOnly);
        await market.StackActionAsync("stack-save");
        await market.SwitchAsync("installed");
        Assert.Contains("Remote access", market.Message);
        await market.StackActionAsync("stack-export");
        Assert.Equal(["stacks", "stack", "stack-library"], calls);
    }

    [Fact]
    public void CompanionStacks_RejectEchoedAnswersPrepopulatedSecretsAndOversizedForms()
    {
        var request = new Request(Guid.NewGuid(), "stack-step", Ticket: Guid.NewGuid())
            { Answers = new(["synthetic-sensitive-marker"]) };
        Assert.True(CompanionManagementRules.Valid(request));
        Assert.DoesNotContain("synthetic-sensitive-marker", request.ToString());
        Assert.False(CompanionManagementRules.Valid(request with { Operation = "stack-confirm" }));
        Assert.False(CompanionManagementRules.Valid(request with { Answers = new(["line\nbreak"]) }));
        Assert.Throws<ArgumentException>(() => new RuntimeCompanionStackAnswers(Enumerable.Repeat("1", 81).ToArray()));
        Assert.False(CompanionManagementRules.Matches(request, StackInputs(request)));
        var clean = StackInputs(request with { Answers = null });
        Assert.True(CompanionManagementRules.Matches(request, clean));
        Assert.False(CompanionManagementRules.Matches(request, clean with { ManageStacks = false }));
        Assert.False(CompanionManagementRules.Matches(request, clean with { Ticket = request.Ticket }));
        Assert.False(CompanionManagementRules.Matches(request, clean with
            { Form = new([new("secret", "Value", "", "pre-filled")]) }));
    }
}
