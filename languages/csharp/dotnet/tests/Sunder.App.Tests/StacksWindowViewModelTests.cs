using Sunder.App.Services;
using Sunder.App.ViewModels;
using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using static Sunder.App.Tests.TestSupport.AsyncAssert;
using Xunit;

namespace Sunder.App.Tests;

public sealed partial class StacksWindowViewModelTests
{
    [Fact]
    public async Task SearchRegistryStacksCommand_PopulatesRegistryStackResults()
    {
        var root = CreateTempDirectory();
        var registryClient = new FakeRegistryApiClient
        {
            StackSearchResults =
            [
                CreateRegistryStackSummary("team-stack", "Team Stack"),
            ],
        };
        using var viewModel = CreateViewModel(root, registryClient);
        viewModel.Registry.SearchText = "team";

        await viewModel.SearchRegistryStacksCommand.ExecuteAsync(null);

        var result = Assert.Single(viewModel.Registry.Stacks);
        Assert.Equal("team-stack", result.StackId);
        Assert.Equal("team", registryClient.LastStackSearchQuery);
        Assert.Equal(result, viewModel.Registry.SelectedStack);
    }

    [Fact]
    public async Task RegistrySearchText_WhenMarketplaceMode_SearchesRegistryAfterThrottle()
    {
        var root = CreateTempDirectory();
        var registryClient = new FakeRegistryApiClient
        {
            StackSearchResults = [CreateRegistryStackSummary("team-stack", "Team Stack")],
        };
        using var viewModel = CreateViewModel(root, registryClient, registrySearchThrottleDelay: TimeSpan.FromMilliseconds(40));

        viewModel.Registry.SearchText = " team ";

        await WaitForConditionAsync(() => registryClient.StackSearchQueries.Count == 1);

        Assert.Collection(registryClient.StackSearchQueries, query => Assert.Equal("team", query));
        Assert.Equal("team-stack", Assert.Single(viewModel.Registry.Stacks).StackId);
        Assert.True(viewModel.HasRegistrySearchText);
    }

    [Fact]
    public async Task RegistrySearchText_WhenChangedBeforeThrottleElapsed_SearchesOnlyLatestText()
    {
        var root = CreateTempDirectory();
        var registryClient = new FakeRegistryApiClient
        {
            StackSearchResults = [CreateRegistryStackSummary("team-stack", "Team Stack")],
        };
        using var viewModel = CreateViewModel(root, registryClient, registrySearchThrottleDelay: TimeSpan.FromMilliseconds(50));

        viewModel.Registry.SearchText = "t";
        viewModel.Registry.SearchText = "team";

        await WaitForConditionAsync(() => registryClient.StackSearchQueries.Count == 1);

        Assert.Collection(registryClient.StackSearchQueries, query => Assert.Equal("team", query));
    }

    [Fact]
    public async Task RegistrySortOption_WhenChanged_SearchesWithSelectedSort()
    {
        var root = CreateTempDirectory();
        var registryClient = new FakeRegistryApiClient
        {
            StackSearchResults = [CreateRegistryStackSummary("team-stack", "Team Stack")],
        };
        using var viewModel = CreateViewModel(
            root,
            registryClient,
            registryDetailSpinnerDelay: TimeSpan.FromMilliseconds(40));

        await viewModel.SearchRegistryStacksCommand.ExecuteAsync(null);
        viewModel.Registry.SelectedSortOption = viewModel.Registry.SortOptions.Single(option => option.Sort == RegistrySearchSort.Stars);

        await WaitForConditionAsync(() => registryClient.StackSearchSorts.Count == 2);

        Assert.Collection(
            registryClient.StackSearchSorts,
            sort => Assert.Equal(RegistrySearchSort.Downloads, sort),
            sort => Assert.Equal(RegistrySearchSort.Stars, sort));
    }

    [Fact]
    public async Task SearchRegistryStacksCommand_LoadsSelectedRegistryStackDetails()
    {
        var root = CreateTempDirectory();
        var registryClient = new FakeRegistryApiClient
        {
            StackSearchResults = [CreateRegistryStackSummary("team-stack", "Team Stack")],
            StackDetails = CreateRegistryStackDetails("team-stack", "Team Stack"),
        };
        using var viewModel = CreateViewModel(root, registryClient);

        viewModel.ShowMarketplaceCommand.Execute(null);
        await viewModel.SearchRegistryStacksCommand.ExecuteAsync(null);
        await WaitForConditionAsync(() => viewModel.RegistrySelectedDetails.Count == 1);

        Assert.True(viewModel.IsMarketplaceMode);
        Assert.True(viewModel.ShowRegistrySelectedDetails);
        Assert.Equal("Team Stack", viewModel.SelectedRegistryStackTitle);
        Assert.Equal("younics.ai.agent", Assert.Single(viewModel.RegistrySelectedPackages).PackageId);
        var detailPackage = Assert.Single(viewModel.RegistrySelectedDetails);
        Assert.Equal("younics.ai.agent", detailPackage.PackageId);
        var group = Assert.Single(detailPackage.ItemGroups);
        Assert.Equal("Agent Profiles", group.DisplayName);
        var item = Assert.Single(group.Items);
        Assert.Equal("Agent profile", item.DisplayName);
        Assert.Equal("Custom instructions", Assert.Single(item.Values).Label);
        Assert.Equal("API key", Assert.Single(viewModel.RegistrySelectedRequiredInputs));
    }

    [Fact]
    public async Task RegistryStackSelection_WhenDetailsAreLoading_ClearsStaleDetailContent()
    {
        var root = CreateTempDirectory();
        var toolsDetailsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseToolsDetails = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registryClient = new FakeRegistryApiClient
        {
            StackSearchResults =
            [
                CreateRegistryStackSummary("team-stack", "Team Stack"),
                CreateRegistryStackSummary("tools-stack", "Tools Stack"),
            ],
            StackDetailsFactory = async (stackId, cancellationToken) =>
            {
                if (string.Equals(stackId, "tools-stack", StringComparison.OrdinalIgnoreCase))
                {
                    toolsDetailsStarted.SetResult();
                    await releaseToolsDetails.Task.WaitAsync(cancellationToken);
                    return CreateRegistryStackDetails(stackId, "Tools Stack");
                }

                return CreateRegistryStackDetails(stackId, "Team Stack");
            },
        };
        using var viewModel = CreateViewModel(root, registryClient);

        await viewModel.SearchRegistryStacksCommand.ExecuteAsync(null);
        await WaitForConditionAsync(() => viewModel.RegistryStackDetailsLoaded);
        Assert.Equal("Team Stack", viewModel.SelectedRegistryStackTitle);
        Assert.Single(viewModel.RegistrySelectedPackages);
        Assert.Single(viewModel.RegistrySelectedDetails);

        viewModel.Registry.SelectedStack = viewModel.Registry.Stacks[1];
        await toolsDetailsStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(viewModel.IsRegistryStackDetailsLoading);
        Assert.False(viewModel.RegistryStackDetailsLoaded);
        Assert.False(viewModel.ShowRegistryStackDetailsLoading);
        Assert.False(viewModel.ShowRegistryStackDetailsContent);
        Assert.Equal(string.Empty, viewModel.SelectedRegistryStackSummary);
        Assert.Empty(viewModel.RegistrySelectedPackages);
        Assert.Empty(viewModel.RegistrySelectedDetails);
        Assert.False(viewModel.CanImportSelectedRegistryStack);
        Assert.False(viewModel.CanUseSelectedRegistryStack);

        await WaitForConditionAsync(() => viewModel.ShowRegistryStackDetailsLoading);

        releaseToolsDetails.SetResult();
        await WaitForConditionAsync(() => viewModel.RegistryStackDetailsLoaded && viewModel.SelectedRegistryStackTitle == "Tools Stack");

        Assert.False(viewModel.IsRegistryStackDetailsLoading);
        Assert.True(viewModel.ShowRegistryStackDetailsContent);
        Assert.Single(viewModel.RegistrySelectedPackages);
        Assert.Single(viewModel.RegistrySelectedDetails);
    }

    [Fact]
    public async Task RegistryStackSelection_WhenDetailsLoadBeforeDelay_DoesNotShowLoadingSpinner()
    {
        var root = CreateTempDirectory();
        var registryClient = new FakeRegistryApiClient
        {
            StackSearchResults = [CreateRegistryStackSummary("team-stack", "Team Stack")],
            StackDetails = CreateRegistryStackDetails("team-stack", "Team Stack"),
        };
        using var viewModel = CreateViewModel(
            root,
            registryClient,
            registryDetailSpinnerDelay: TimeSpan.FromMilliseconds(40));

        await viewModel.SearchRegistryStacksCommand.ExecuteAsync(null);
        await Task.Delay(80);

        Assert.True(viewModel.RegistryStackDetailsLoaded);
        Assert.False(viewModel.IsRegistryStackDetailsLoading);
        Assert.False(viewModel.ShowRegistryStackDetailsLoading);
    }

    [Fact]
    public async Task RegistryStackSelection_WhenEarlierDetailsCompleteLater_DoesNotOverwriteCurrentDetails()
    {
        var root = CreateTempDirectory();
        var teamDetailsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var teamDetailsCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTeamDetails = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registryClient = new FakeRegistryApiClient
        {
            StackSearchResults =
            [
                CreateRegistryStackSummary("team-stack", "Team Stack"),
                CreateRegistryStackSummary("tools-stack", "Tools Stack"),
            ],
            StackDetailsFactory = async (stackId, cancellationToken) =>
            {
                if (string.Equals(stackId, "team-stack", StringComparison.OrdinalIgnoreCase))
                {
                    teamDetailsStarted.SetResult();
                    try
                    {
                        await releaseTeamDetails.Task.WaitAsync(cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        teamDetailsCancelled.SetResult();
                        throw;
                    }

                    return CreateRegistryStackDetails(stackId, "Team Stack");
                }

                return CreateRegistryStackDetails(stackId, "Tools Stack");
            },
        };
        using var viewModel = CreateViewModel(root, registryClient);

        await viewModel.SearchRegistryStacksCommand.ExecuteAsync(null);
        await teamDetailsStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        viewModel.Registry.SelectedStack = viewModel.Registry.Stacks[1];
        await teamDetailsCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitForConditionAsync(() => viewModel.RegistryStackDetailsLoaded && viewModel.SelectedRegistryStackTitle == "Tools Stack");

        Assert.Equal("Tools Stack", viewModel.SelectedRegistryStackTitle);
        Assert.Equal("tools-stack", viewModel.SelectedRegistryStackSubtitle);
        Assert.Single(viewModel.RegistrySelectedPackages);
        Assert.Single(viewModel.RegistrySelectedDetails);

        releaseTeamDetails.SetResult();
        await Task.Delay(50);

        Assert.Equal("Tools Stack", viewModel.SelectedRegistryStackTitle);
        Assert.Equal("tools-stack", viewModel.SelectedRegistryStackSubtitle);
    }

    [Fact]
    public async Task ApplyLaunchRequestAsync_WhenStackDetailsLink_SelectsExactMarketplaceStackWithoutImporting()
    {
        var root = CreateTempDirectory();
        var registryClient = new FakeRegistryApiClient
        {
            StackSearchResults =
            [
                CreateRegistryStackSummary("team-stack-tools", "Team Stack Tools"),
                CreateRegistryStackSummary("team-stack", "Team Stack"),
            ],
            StackDetailsFactory = (stackId, _) => Task.FromResult<RegistryStackDetails?>(
                CreateRegistryStackDetails(
                    stackId,
                    string.Equals(stackId, "team-stack", StringComparison.OrdinalIgnoreCase) ? "Team Stack" : "Team Stack Tools")),
        };
        using var viewModel = CreateViewModel(root, registryClient);

        await viewModel.ApplyLaunchRequestAsync(new AppLaunchRequest(
            AppLaunchRequestKind.StackDetails,
            StackId: "team-stack",
            RegistryUrl: new Uri("https://registry.example/")));
        await WaitForConditionAsync(() => viewModel.RegistryStackDetailsLoaded && viewModel.Registry.SelectedStack?.StackId == "team-stack");

        Assert.True(viewModel.IsMarketplaceMode);
        Assert.Equal("team-stack", viewModel.Registry.SearchText);
        Assert.Collection(viewModel.Registry.Stacks, stack => Assert.Equal("team-stack", stack.StackId));
        Assert.Equal("Team Stack", viewModel.SelectedRegistryStackTitle);
        Assert.Empty(viewModel.Local.Stacks);
        Assert.Null(registryClient.LastDownloadedStackId);
        Assert.Collection(registryClient.StackSearchQueries, query => Assert.Equal("team-stack", query));
    }

    [Theory]
    [InlineData("team-stack", "team-stack", true)]
    [InlineData("other-stack", "team-stack", false)]
    [InlineData("team-stack", "other-stack", false)]
    public async Task UseLink_OpensOnlyTheRequestedArchiveWithoutReplacingTheLocalStack(string returnedId, string archiveId, bool accepted)
    {
        var root = CreateTempDirectory();
        var library = new LocalStackLibraryService(Path.Combine(root, "library"));
        await library.ImportAsync(await CreateStackArchiveAsync(root, "team-stack", "Local copy"));
        var client = new FakeRegistryApiClient
        {
            StackDetails = CreateRegistryStackDetails(returnedId, "Linked stack"),
            StackDownloadSourcePath = await CreateStackArchiveAsync(CreateTempDirectory(), archiveId, "Linked stack"),
        };
        using var model = CreateViewModel(root, client, library);
        var request = AppLaunchRequestParser.Parse("sunder://stacks/team-stack/use?registry=https://registry.example/");
        await using var wizard = await model.PrepareLinkedStackUseAsync(request, CreateTempDirectory(), CancellationToken.None);
        if (accepted)
        {
            Assert.NotNull(wizard);
            Assert.Equal("Linked stack", wizard.StackTitle);
            Assert.Equal("https://registry.example/", wizard.PackageSource);
        }
        else
        {
            Assert.Null(wizard);
        }
        Assert.Equal("Local copy", Assert.Single(await library.ListAsync()).Name);
        Assert.Equal(returnedId == "team-stack" ? returnedId : null, client.LastDownloadedStackId);
    }

    [Fact]
    public async Task ImportSelectedRegistryStackCommand_DownloadsAndImportsLocalStack()
    {
        var root = CreateTempDirectory();
        var stackPath = await CreateStackArchiveAsync(root, "team-stack", "Team Stack");
        var registryClient = new FakeRegistryApiClient
        {
            StackSearchResults = [CreateRegistryStackSummary("team-stack", "Team Stack")],
            StackDetails = CreateRegistryStackDetails("team-stack", "Team Stack"),
            StackDownloadSourcePath = stackPath,
        };
        using var viewModel = CreateViewModel(root, registryClient);

        await viewModel.SearchRegistryStacksCommand.ExecuteAsync(null);
        await viewModel.ImportSelectedRegistryStackCommand.ExecuteAsync(null);

        var localStack = Assert.Single(viewModel.Local.Stacks);
        Assert.Equal("team-stack", localStack.StackId);
        Assert.True(File.Exists(localStack.LocalPath));
        Assert.Equal("team-stack", registryClient.LastDownloadedStackId);
    }

    [Fact]
    public async Task ImportSelectedRegistryStackAsLocalAsync_WhenDownloadIsCancelled_DoesNotPublishPartialImport()
    {
        var root = CreateTempDirectory();
        var downloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registryClient = new FakeRegistryApiClient
        {
            StackSearchResults = [CreateRegistryStackSummary("team-stack", "Team Stack")],
            StackDetails = CreateRegistryStackDetails("team-stack", "Team Stack"),
            StackDownloadFactory = async (_, _, cancellationToken) =>
            {
                downloadStarted.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            },
        };
        var library = new LocalStackLibraryService(Path.Combine(root, "library"));
        using var viewModel = CreateViewModel(root, registryClient, library);
        await viewModel.SearchRegistryStacksCommand.ExecuteAsync(null);
        using var cancellation = new CancellationTokenSource();

        var importTask = viewModel.ImportSelectedRegistryStackAsLocalAsync(cancellationToken: cancellation.Token);
        await downloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();

        Assert.False(await importTask);
        Assert.Empty(await library.ListAsync());
        Assert.Empty(viewModel.Local.Stacks);
        Assert.False(viewModel.IsBusy);
        Assert.NotNull(registryClient.LastStackDownloadDestination);
        Assert.False(Directory.Exists(Path.GetDirectoryName(registryClient.LastStackDownloadDestination)!));
    }

    [Fact]
    public void StackSelectionCoordinator_RapidSelectionsCancelEveryStaleRequest()
    {
        using var lifetime = new CancellationTokenSource();
        using var coordinator = new StackSelectionCoordinator(lifetime.Token);
        var requests = Enumerable.Range(0, 100)
            .Select(_ => coordinator.BeginRegistry(hasSelection: true))
            .ToArray();

        Assert.All(requests[..^1], request => Assert.True(request.Token.IsCancellationRequested));
        Assert.All(requests[..^1], request => Assert.False(coordinator.IsCurrent(request)));
        Assert.False(requests[^1].Token.IsCancellationRequested);
        Assert.True(coordinator.IsCurrent(requests[^1]));

        coordinator.Dispose();

        Assert.True(requests[^1].Token.IsCancellationRequested);
        Assert.False(coordinator.IsCurrent(requests[^1]));
    }

    [Fact]
    public async Task CreateStackWizard_InitializesItemsGroupedByOwnerPackage()
    {
        var root = CreateTempDirectory();
        var runtimeApiClient = new FakeRuntimeApiClient
        {
            ExportDiscoveryResponse = new RuntimeStackExportDiscoveryResponse(
                [
                    CreateExportItem("younics.ai.agent", "profile", "Agent profile", kind: "agent-profile"),
                    CreateExportItem("younics.ai.agent", "workspace", "Agent workspace", kind: "agent-workspace"),
                    CreateExportItem("younics.ai.agent.tools.files", "tool", "Tool config"),
                ],
                [],
                []),
        };
        var viewModel = new CreateStackWizardViewModel(
            new LocalStackLibraryService(Path.Combine(root, "library")),
            runtimeApiClient);

        await viewModel.InitializeAsync();

        Assert.Equal(2, viewModel.PackageGroups.Count);
        Assert.Contains(viewModel.PackageGroups, group => group.PackageId == "younics.ai.agent" && group.Items.Count == 2);
        Assert.Contains(viewModel.PackageGroups, group => group.PackageId == "younics.ai.agent.tools.files" && group.Items.Count == 1);
        Assert.All(viewModel.PackageGroups, group => Assert.False(group.IsSelected));
        Assert.All(viewModel.PackageGroups.SelectMany(group => group.Items), item => Assert.True(item.IsSelected));
        Assert.Equal(0, viewModel.SelectedPackageCount);
        Assert.Equal(0, viewModel.SelectedItemCount);
        Assert.False(viewModel.CanGoNext);
        viewModel.SelectAllPackagesCommand.Execute(null);
        Assert.All(viewModel.PackageGroups, group => Assert.True(group.IsSelected));
        Assert.True(viewModel.CanGoNext);

        viewModel.NextCommand.Execute(null);

        Assert.True(viewModel.CanGoNext);
        var agentGroup = viewModel.PackageGroups.First(group => group.PackageId == "younics.ai.agent");
        Assert.Equal(["Agent Profiles", "Agent Workspaces"], agentGroup.ItemGroups.Select(group => group.DisplayName));
        agentGroup.SelectAllItemsCommand.Execute(null);
        Assert.Equal("2/2 items", agentGroup.CountText);
        Assert.Equal(3, viewModel.SelectedItemCount);
        Assert.True(viewModel.CanGoNext);
        agentGroup.UnselectAllItemsCommand.Execute(null);
        Assert.Equal("0/2 items", agentGroup.CountText);
        Assert.True(viewModel.CanGoNext);
    }

    [Fact]
    public async Task CreateStackWizard_HonorsExportItemDefaultSelected()
    {
        var root = CreateTempDirectory();
        var runtimeApiClient = new FakeRuntimeApiClient
        {
            ExportDiscoveryResponse = new RuntimeStackExportDiscoveryResponse(
                [
                    CreateExportItem("younics.ai.agent", "profile", "Agent profile"),
                    CreateExportItem("younics.ai.agent", "workspace", "Agent workspace", defaultSelected: false),
                ],
                [],
                []),
        };
        var viewModel = new CreateStackWizardViewModel(
            new LocalStackLibraryService(Path.Combine(root, "library")),
            runtimeApiClient);

        await viewModel.InitializeAsync();

        var items = Assert.Single(viewModel.PackageGroups).Items;
        Assert.True(Assert.Single(items, item => item.ItemId == "profile").IsSelected);
        Assert.False(Assert.Single(items, item => item.ItemId == "workspace").IsSelected);
    }

    [Fact]
    public async Task CreateStackWizard_HidesZeroItemPackagesOnItemsStepAndShowsThemInReview()
    {
        var root = CreateTempDirectory();
        var runtimeApiClient = new FakeRuntimeApiClient
        {
            ActivePackages =
            [
                CreateActivePackage("younics.ai.agent.tools.shell", "AI Agent - Shell"),
                CreateActivePackage("younics.ai.agent.tools.web", "AI Agent - Web"),
            ],
        };
        var viewModel = new CreateStackWizardViewModel(
            new LocalStackLibraryService(Path.Combine(root, "library")),
            runtimeApiClient);

        await viewModel.InitializeAsync();

        Assert.Equal(2, viewModel.PackageGroups.Count);
        Assert.All(viewModel.PackageGroups, group => Assert.Empty(group.Items));
        Assert.All(viewModel.PackageGroups, group => Assert.Contains("No setup items", group.ContentSummary, StringComparison.Ordinal));
        viewModel.SelectAllPackagesCommand.Execute(null);
        viewModel.NextCommand.Execute(null);
        Assert.Equal(0, viewModel.SelectedItemCount);
        Assert.False(viewModel.HasSelectedPackagesWithItems);
        Assert.True(viewModel.ShowNoItemsStepPackages);
        Assert.True(viewModel.CanGoNext);

        viewModel.NextCommand.Execute(null);

        Assert.True(viewModel.IsReviewStep);
        Assert.All(viewModel.PackageGroups, group => Assert.True(group.ShowReviewNoSelectedItems));
        Assert.All(viewModel.PackageGroups, group => Assert.Contains("Package will be installed", group.ReviewNoSelectedItemsText, StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreateStackWizard_UsesUserFacingExportDetails()
    {
        var root = CreateTempDirectory();
        var runtimeApiClient = new FakeRuntimeApiClient
        {
            ExportDiscoveryResponse = new RuntimeStackExportDiscoveryResponse(
                [CreateExportItem(
                    "younics.ai.agent",
                    "profile",
                    "Agent profile",
                    [
                        new RuntimeStackExportItemDetail("Custom instructions", "Use a concise tone.", "Public", ValueWhenExcluded: "Not exported"),
                        new RuntimeStackExportItemDetail("Provider connections", "OpenAI", "Secret", ValueWhenExcluded: "Not exported", SupportsAskOnImport: true),
                    ])],
                [],
                []),
        };
        var viewModel = new CreateStackWizardViewModel(
            new LocalStackLibraryService(Path.Combine(root, "library")),
            runtimeApiClient);

        await viewModel.InitializeAsync();

        var item = Assert.Single(Assert.Single(viewModel.PackageGroups).Items);
        Assert.Contains("Provider connections", item.SummaryText, StringComparison.Ordinal);
        Assert.Contains("secret prompt", item.SecretChips);
        var instructions = Assert.Single(item.Details, detail => detail.Label == "Custom instructions");
        Assert.Equal("Use a concise tone.", instructions.Value);
        Assert.Equal("Include value", Assert.Single(instructions.AvailableExportBehaviors));
        Assert.Equal("Include value", instructions.SelectedExportBehavior);
        Assert.False(instructions.HasFlagText);
        Assert.False(instructions.IsExpanded);
        Assert.True(instructions.IsCollapsed);
        instructions.ToggleExpandedCommand.Execute(null);
        Assert.True(instructions.IsExpanded);
        Assert.All(item.Details, detail => Assert.True(detail.IsIncludedByOptions));
        Assert.All(item.Details, detail => Assert.True(detail.IsSelected));
        var provider = Assert.Single(item.Details, detail => detail.Label == "Provider connections");
        provider.IsSelected = false;
        Assert.False(provider.IsSelected);
        Assert.Equal(1, item.SelectedDetailCount);
        Assert.Single(viewModel.PackageGroups).IsSelected = true;
        var projectedItem = Assert.Single(CreateStackExportSelectionProjector.Project(viewModel.PackageGroups).Items);
        var excludedSelection = Assert.Single(
            projectedItem.Details!,
            detail => string.Equals(detail.DetailId, provider.DetailId, StringComparison.Ordinal));
        Assert.False(excludedSelection.IsSelected);
        provider.IsSelected = true;
        Assert.Contains("Ask on import", provider.AvailableExportBehaviors);
        provider.SelectedExportBehavior = "Ask on import";
        Assert.Equal("ask on import", provider.FlagText);
        Assert.Null(provider.SensitivityOverride);
        Assert.Equal("Importer will provide this value.", provider.EffectiveValue);
        provider.SelectedExportBehavior = "Include value";
        provider.EditedValue = "OpenAI shared endpoint";
        Assert.False(provider.HasFlagText);
        Assert.Equal("OpenAI shared endpoint", provider.ValueOverride);
        Assert.Equal("Public", provider.SensitivityOverride);
        Assert.DoesNotContain("contributor", item.SummaryText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreateStackWizard_UnclassifiedDetailDoesNotDiscloseSecretSensitivity()
    {
        var root = CreateTempDirectory();
        var runtimeApiClient = new FakeRuntimeApiClient
        {
            ExportDiscoveryResponse = new RuntimeStackExportDiscoveryResponse(
                [CreateExportItem(
                    "younics.ai.agent",
                    "profile",
                    "Agent profile",
                    [new RuntimeStackExportItemDetail("Unclassified value", "Value")])],
                [],
                []),
        };
        var viewModel = new CreateStackWizardViewModel(
            new LocalStackLibraryService(Path.Combine(root, "library")),
            runtimeApiClient);

        await viewModel.InitializeAsync();

        var item = Assert.Single(Assert.Single(viewModel.PackageGroups).Items);
        Assert.False(item.HasSecretValues);
        Assert.Empty(item.SecretChips);
        Assert.Equal("Include value", Assert.Single(item.Details).SelectedExportBehavior);
    }

    [Fact]
    public async Task CreateStackWizard_ReviewGroupsOnlyIncludeSelectedItems()
    {
        var root = CreateTempDirectory();
        var runtimeApiClient = new FakeRuntimeApiClient
        {
            ExportDiscoveryResponse = new RuntimeStackExportDiscoveryResponse(
                [
                    CreateExportItem("younics.ai.agent", "profile", "Agent profile", kind: "agent-profile"),
                    CreateExportItem("younics.ai.agent", "workspace", "Agent workspace", kind: "agent-workspace"),
                ],
                [],
                []),
        };
        var viewModel = new CreateStackWizardViewModel(
            new LocalStackLibraryService(Path.Combine(root, "library")),
            runtimeApiClient);

        await viewModel.InitializeAsync();

        var packageGroup = Assert.Single(viewModel.PackageGroups);
        packageGroup.IsSelected = true;
        packageGroup.Items.Single(item => item.ItemId == "profile").IsSelected = true;
        packageGroup.Items.Single(item => item.ItemId == "workspace").IsSelected = false;

        var includedGroup = Assert.Single(packageGroup.ItemGroups, group => group.Kind == "agent-profile");
        var emptyGroup = Assert.Single(packageGroup.ItemGroups, group => group.Kind == "agent-workspace");
        Assert.True(includedGroup.IsIncludedInReview);
        Assert.Equal("1 item", includedGroup.ReviewCountText);
        Assert.Equal("profile", Assert.Single(includedGroup.ReviewItems).ItemId);
        Assert.False(emptyGroup.IsIncludedInReview);
        Assert.Empty(emptyGroup.ReviewItems);
    }

    [Fact]
    public async Task CreateStackWizard_CreateCommand_ExportsAndImportsCreatedStack()
    {
        var root = CreateTempDirectory();
        var runtimeApiClient = new FakeRuntimeApiClient
        {
            ExportDiscoveryResponse = new RuntimeStackExportDiscoveryResponse(
                [CreateExportItem("younics.ai.agent", "profile", "Agent profile")],
                [],
                []),
            WriteArchiveOnExport = true,
        };
        var library = new LocalStackLibraryService(Path.Combine(root, "library"));
        var viewModel = new CreateStackWizardViewModel(library, runtimeApiClient)
        {
            StackId = "team-stack",
            StackName = "Team Stack",
            StackShortDescription = "Team setup\nfor coding agents",
        };
        await viewModel.InitializeAsync();
        viewModel.SelectAllPackagesCommand.Execute(null);
        viewModel.NextCommand.Execute(null);
        Assert.Single(viewModel.PackageGroups).SelectAllItemsCommand.Execute(null);
        Assert.Single(Assert.Single(viewModel.PackageGroups).Items).Details[0].EditedValue = "Edited setup detail";
        viewModel.NextCommand.Execute(null);

        await viewModel.CreateCommand.ExecuteAsync(null);

        Assert.NotNull(runtimeApiClient.LastExportRequest);
        Assert.Equal("team-stack", runtimeApiClient.LastExportRequest.StackId);
        Assert.Equal("Team Stack", runtimeApiClient.LastExportRequest.Name);
        Assert.Null(runtimeApiClient.LastExportRequest.ReadmeMarkdown);
        Assert.Equal("Team setup\nfor coding agents", runtimeApiClient.LastExportRequest.Summary);
        Assert.Null(runtimeApiClient.LastExportRequest.Media);
        Assert.Equal(["younics.ai.agent"], runtimeApiClient.LastExportRequest.SelectedPackages);
        var selectedItem = Assert.Single(runtimeApiClient.LastExportRequest.SelectedItems);
        var selectedDetail = Assert.Single(selectedItem.Details ?? []);
        Assert.True(selectedDetail.IsSelected);
        Assert.Equal("Edited setup detail", selectedDetail.ValueOverride);
        var stacks = await library.ListAsync();
        var stack = Assert.Single(stacks);
        Assert.Equal("team-stack", stack.StackId);
        var detailPackage = Assert.Single(stack.Details ?? []);
        Assert.Equal("younics.ai.agent", detailPackage.PackageId);
        var detailItem = Assert.Single(detailPackage.Items);
        Assert.Equal("Agent profile", detailItem.DisplayName);
        var detailValue = Assert.Single(detailItem.Values);
        Assert.Equal("Setup item", detailValue.Label);
        Assert.Equal("Edited setup detail", detailValue.Value);
        Assert.Equal("team-stack", viewModel.CreatedStackId);
    }

    [Fact]
    public async Task CreateStackWizard_CreateCommand_AllowsPackageOnlyStack()
    {
        var root = CreateTempDirectory();
        var runtimeApiClient = new FakeRuntimeApiClient
        {
            ActivePackages = [CreateActivePackage("younics.ai.agent.tools.shell", "AI Agent - Shell")],
            WriteArchiveOnExport = true,
        };
        var library = new LocalStackLibraryService(Path.Combine(root, "library"));
        var viewModel = new CreateStackWizardViewModel(library, runtimeApiClient)
        {
            StackId = "tools-stack",
            StackName = "Tools Stack",
        };
        await viewModel.InitializeAsync();
        viewModel.SelectAllPackagesCommand.Execute(null);
        viewModel.NextCommand.Execute(null);
        Assert.True(viewModel.CanGoNext);
        viewModel.NextCommand.Execute(null);
        Assert.True(viewModel.CanCreate);

        await viewModel.CreateCommand.ExecuteAsync(null);

        Assert.NotNull(runtimeApiClient.LastExportRequest);
        Assert.Empty(runtimeApiClient.LastExportRequest.SelectedItems);
        Assert.Equal(["younics.ai.agent.tools.shell"], runtimeApiClient.LastExportRequest.SelectedPackages);
        var stack = Assert.Single(await library.ListAsync());
        Assert.Equal("tools-stack", stack.StackId);
    }

    [Fact]
    public async Task CreateStackWizard_EditMode_PrepopulatesExistingStackSelections()
    {
        var root = CreateTempDirectory();
        var stackPath = await CreateStackArchiveAsync(root, "team-stack", "Team Stack", includeFragment: true, includeDisplayDetails: true);
        var library = new LocalStackLibraryService(Path.Combine(root, "library"));
        var stack = await library.ImportAsync(stackPath);
        var runtimeApiClient = new FakeRuntimeApiClient
        {
            ExportDiscoveryResponse = new RuntimeStackExportDiscoveryResponse(
                [CreateExportItem(
                    "younics.ai.agent",
                    "profile",
                    "Agent profile",
                    [
                        new RuntimeStackExportItemDetail("Custom instructions", "Use a concise tone.", "Public"),
                        new RuntimeStackExportItemDetail("Provider connections", "OpenAI", "Secret", SupportsAskOnImport: true),
                    ],
                    kind: "agent-profile",
                    contributorId: "agent")],
                [],
                []),
        };
        var viewModel = new CreateStackWizardViewModel(library, runtimeApiClient, new CreateStackWizardEditContext(stack));

        await viewModel.InitializeAsync();

        Assert.True(viewModel.IsEditMode);
        Assert.Equal("Edit Stack", viewModel.WindowTitle);
        Assert.Equal("Save Changes", viewModel.PrimaryActionText);
        Assert.True(viewModel.IsStackIdReadOnly);
        Assert.Equal("team-stack", viewModel.StackId);
        Assert.Equal("Team Stack", viewModel.StackName);
        var package = Assert.Single(viewModel.PackageGroups);
        Assert.True(package.IsSelected);
        var item = Assert.Single(package.Items);
        Assert.True(item.IsSelected);
        var instructions = Assert.Single(item.Details, detail => detail.Label == "Custom instructions");
        Assert.True(instructions.IsSelected);
        Assert.Equal("Use a concise tone.", instructions.EditedValue);
        var provider = Assert.Single(item.Details, detail => detail.Label == "Provider connections");
        Assert.True(provider.IsSelected);
        Assert.Equal("Ask on import", provider.SelectedExportBehavior);
        Assert.Empty(viewModel.PreservedFragments);
    }

    [Fact]
    public async Task CreateStackWizard_EditCommand_PreservesUnmatchedFragmentsAndPublishState()
    {
        var root = CreateTempDirectory();
        var stackPath = await CreateStackArchiveAsync(
            root,
            "team-stack",
            "Team Stack",
            includeFragment: true,
            includePackage: true,
            requiredFeatures: [SunderStackFormat.RequiredInputsFeature]);
        var library = new LocalStackLibraryService(Path.Combine(root, "library"));
        var stack = await library.ImportAsync(stackPath);
        var publishedAt = DateTimeOffset.UtcNow.AddDays(-2);
        var publishedUpdatedAt = DateTimeOffset.UtcNow.AddDays(-1);
        await library.UpdatePublishStateAsync(stack.StackId, "https://registry.example/", "team-stack", publishedAt, publishedUpdatedAt);
        var runtimeApiClient = new FakeRuntimeApiClient
        {
            WriteArchiveOnExport = true,
        };
        var viewModel = new CreateStackWizardViewModel(library, runtimeApiClient, new CreateStackWizardEditContext(stack));

        await viewModel.InitializeAsync();
        Assert.Single(viewModel.PreservedFragments);
        viewModel.StackName = "Updated Team Stack";
        viewModel.NextCommand.Execute(null);
        viewModel.NextCommand.Execute(null);
        await viewModel.CreateCommand.ExecuteAsync(null);

        Assert.NotNull(runtimeApiClient.LastExportRequest);
        Assert.Equal(["younics.ai.agent"], runtimeApiClient.LastExportRequest.SelectedPackages);
        Assert.Empty(runtimeApiClient.LastExportRequest.SelectedItems);
        var listed = Assert.Single(await library.ListAsync());
        Assert.Equal("Updated Team Stack", listed.Name);
        Assert.Equal("https://registry.example/", listed.RegistryUrl);
        Assert.Equal("team-stack", listed.PublishedStackId);
        Assert.Equal(publishedAt, listed.PublishedAtUtc);
        Assert.Equal(publishedUpdatedAt, listed.PublishedUpdatedAtUtc);
        var manifest = await library.ReadManifestAsync(listed.LocalPath);
        var preservedFragment = Assert.Single(manifest.Fragments ?? []);
        Assert.Equal("agent-profile", preservedFragment.FragmentId);
        Assert.Equal([SunderStackFormat.RequiredInputsFeature], manifest.RequiredFeatures);
    }

    [Fact]
    public async Task UseStackWizard_ExposesReadOnlyProfileMediaAndMarkdown()
    {
        var root = CreateTempDirectory();
        var mediaPath = Path.Combine(root, "hero.png");
        await File.WriteAllBytesAsync(mediaPath, [1, 2, 3, 4]);
        var stackPath = await CreateStackArchiveAsync(
            root,
            "team-stack",
            "Team Stack",
            includeFragment: true,
            includePackage: false,
            fragmentDefaultSelected: true);
        var library = new LocalStackLibraryService(Path.Combine(root, "library"));
        var stack = (await library.ImportAsync(stackPath)) with
        {
            ReadmeMarkdown = "# Team Stack\n\nUse this setup.",
            Media =
            [
                new LocalStackMedia(
                    "payload/media/hero.png",
                    "hero.png",
                    "image/png",
                    4,
                    "Hero image",
                    0,
                    mediaPath),
            ],
        };
        var viewModel = new UseStackWizardViewModel(
            library,
            stack,
            new FakeRuntimeApiClient(),
            new RegistryPackageInstallService((_, _) => Task.FromResult(true)),
            (_, _) => Task.CompletedTask,
            _ => new FakeRegistryApiClient(),
            "https://registry.example/");

        await viewModel.InitializeAsync();

        Assert.True(viewModel.HasStackReadme);
        Assert.True(viewModel.HasStackProfileMedia);
        Assert.True(viewModel.StackReadmeMarkdownBuilder.Length > 0);
        var media = Assert.Single(viewModel.StackProfileMedia);
        Assert.Equal("Hero image", media.Caption);
        Assert.Equal("hero.png", media.FileName);
    }

    [Fact]
    public async Task StacksWindowViewModel_SelectsCreatedStackDetailsFromLocalLibrary()
    {
        var root = CreateTempDirectory();
        var stackPath = await CreateStackArchiveAsync(root, "team-stack", "Team Stack", includeFragment: true, includeRequiredInput: true);
        var library = new LocalStackLibraryService(Path.Combine(root, "library"));
        var imported = await library.ImportAsync(stackPath);
        await library.UpdateDetailsAsync(imported.StackId,
        [
            new LocalStackDetailPackage(
                "younics.ai.agent",
                "Agent",
                "A",
                [new LocalStackDetailItem(
                    "profile",
                    "Agent profile",
                    "Instructions",
                    [new LocalStackDetailValue("Tone", "Concise", "Include value")])]),
        ]);
        var runtimeApiClient = new FakeRuntimeApiClient
        {
            ActivePackages =
            [
                new ActivePackageDescriptor(
                    "younics.ai.agent",
                    "Agent",
                    "1.0.0",
                    PackageHostRoles.App | PackageHostRoles.Runtime,
                    new PackageIconDescriptor("A", "icons/agent.png"),
                    true,
                    PackageReadinessState.Ready,
                    []),
            ],
        };
        using var viewModel = CreateViewModel(root, new FakeRegistryApiClient(), library, runtimeApiClient: runtimeApiClient);

        viewModel.ShowLocalCommand.Execute(null);
        await viewModel.InitializeAsync();
        await WaitForConditionAsync(() => viewModel.SelectedLocalDetails.Count == 1 && viewModel.SelectedLocalDetails[0].IconUri is not null);

        Assert.True(viewModel.CanRemoveSelectedStack);
        Assert.True(viewModel.CanExportSelectedStack);
        Assert.True(viewModel.CanPublishSelectedStack);
        Assert.DoesNotContain("Loaded", viewModel.StatusText, StringComparison.OrdinalIgnoreCase);
        var package = Assert.Single(viewModel.SelectedLocalDetails);
        Assert.Equal("Agent", package.DisplayName);
        Assert.Equal("file:///packages/younics.ai.agent/icons/agent.png", package.IconUri?.ToString());
        Assert.True(package.IsExpanded);
        Assert.False(package.IsCollapsed);
        Assert.Equal("Agent Profiles", Assert.Single(package.ItemGroups).DisplayName);
        package.ToggleExpandedCommand.Execute(null);
        Assert.False(package.IsExpanded);
        package.ToggleExpandedCommand.Execute(null);
        Assert.True(package.IsExpanded);
        var item = Assert.Single(package.Items);
        Assert.Equal("Agent profile", item.DisplayName);
        Assert.False(item.IsExpanded);
        item.ToggleExpandedCommand.Execute(null);
        Assert.True(item.IsExpanded);
        var value = Assert.Single(item.Values);
        Assert.Equal("Concise", value.Value);
        Assert.False(value.IsExpanded);
        value.ToggleExpandedCommand.Execute(null);
        Assert.True(value.IsExpanded);
        await WaitForConditionAsync(() => viewModel.SelectedFragments.Count == 1);
        Assert.False(viewModel.HasSelectedRequiredInputs);
    }

    [Fact]
    public async Task PublishSelectedStackCommand_DelegatesPublishAndRefreshesOwnedLocalCatalog()
    {
        var root = CreateTempDirectory();
        var stackPath = await CreateStackArchiveAsync(root, "team-stack", "Team Stack");
        var library = new LocalStackLibraryService(Path.Combine(root, "library"));
        await library.ImportAsync(stackPath);
        var runtimeClient = new FakeRuntimeApiClient();
        using var viewModel = CreateViewModel(
            root,
            new FakeRegistryApiClient(),
            library,
            runtimeApiClient: runtimeClient);
        viewModel.ShowLocalCommand.Execute(null);
        await viewModel.InitializeAsync();

        var registryUrl = viewModel.Registry.RegistryUrlText;
        viewModel.Registry.RegistryUrlText = "invalid";
        await viewModel.PublishSelectedStackCommand.ExecuteAsync(null);
        Assert.True(viewModel.ShowStatusError);
        Assert.Null(runtimeClient.LastPublishRequest);
        viewModel.Registry.RegistryUrlText = registryUrl;
        await viewModel.PublishSelectedStackCommand.ExecuteAsync(null);

        Assert.False(viewModel.ShowStatusError);
        Assert.Equal("stack-upload", runtimeClient.LastPublishRequest?.UploadId);
        var published = Assert.Single(viewModel.Local.Stacks);
        Assert.True(published.IsPublished);
        Assert.Equal("team-stack", published.PublishedStackId);
    }

    [Fact]
    public async Task UseStackWizard_DefaultsSetupItemsSelectedAndAppliesGeneratedActions()
    {
        var root = CreateTempDirectory();
        var stackPath = await CreateStackArchiveAsync(
            root,
            "team-stack",
            "Team Stack",
            includeFragment: true,
            includePackage: false,
            fragmentDefaultSelected: true);
        var library = new LocalStackLibraryService(Path.Combine(root, "library"));
        var stack = (await library.ImportAsync(stackPath)) with
        {
            Details =
            [
                new LocalStackDetailPackage(
                    "younics.ai.agent",
                    "AI Agent",
                    "A",
                    [new LocalStackDetailItem(
                        "profile",
                        "Blender Artist",
                        "Custom instructions, Provider connections",
                        [new LocalStackDetailValue("Custom instructions", "# Professional Blender 3D Agent Instructions", "Include value")])]),
            ],
        };
        var runtimeApiClient = new FakeRuntimeApiClient
        {
            ImportPreviewResponse = new RuntimeStackImportPreviewResponse(
                true,
                "plan-1",
                DateTimeOffset.UtcNow.AddMinutes(15),
                [
                    new RuntimeStackImportActionDescriptor("action-key", "younics.ai.agent", "agent", "profile", "Agent profile", "Profile", DefaultSelected: false, "Import profile."),
                ],
                [new RuntimeStackRequiredInputDescriptor("input-key", "younics.ai.agent", "agent", "api-key", "API key", RuntimeStackInputSensitivity.Secret, true, "Provider key.")],
                [],
                [],
                []),
            ImportResponse = new RuntimeStackImportResponse(
                RuntimeStackImportOutcome.Completed,
                [new RuntimeStackImportedItemDescriptor("profile", "younics.ai.agent", "agent", "Agent profile", "Profile")],
                new Dictionary<string, string>(),
                [],
                [],
                []),
        };
        var viewModel = new UseStackWizardViewModel(
            library,
            stack,
            runtimeApiClient,
            new RegistryPackageInstallService((_, _) => Task.FromResult(true)),
            (_, _) => Task.CompletedTask,
            _ => new FakeRegistryApiClient(),
            "https://registry.example/");

        await viewModel.InitializeAsync();

        var packageGroup = Assert.Single(viewModel.SetupPackageGroups);
        Assert.Equal("Agent Profiles", Assert.Single(packageGroup.ItemGroups).DisplayName);
        var setupItem = Assert.Single(packageGroup.Items);
        Assert.Equal("Blender Artist", setupItem.DisplayName);
        var detail = Assert.Single(setupItem.Details);
        Assert.Equal("Custom instructions", detail.Label);
        Assert.Equal("# Professional Blender 3D Agent Instructions", detail.ValuePreview);
        Assert.True(setupItem.IsSelected);
        var importAction = Assert.Single(viewModel.ImportActions);
        Assert.False(importAction.IsSelected);
        importAction.IsSelected = true;
        Assert.False(viewModel.CanApply);
        Assert.Equal("input-key", Assert.Single(viewModel.RequiredInputs).InputId);
        Assert.Equal("Not provided", Assert.Single(viewModel.RequiredInputs).ReviewValue);
        Assert.True(Assert.Single(viewModel.RequiredInputs).IsSecret);
        Assert.Equal('*', Assert.Single(viewModel.RequiredInputs).PasswordCharacter);
        Assert.Single(viewModel.RequiredInputs).Value = "secret-local-value";
        Assert.Equal("Provided locally", Assert.Single(viewModel.RequiredInputs).ReviewValue);
        Assert.DoesNotContain("secret-local-value", Assert.Single(viewModel.RequiredInputs).ReviewValue, StringComparison.Ordinal);
        Assert.True(viewModel.CanApply);

        await viewModel.ApplyCommand.ExecuteAsync(null);

        Assert.NotNull(runtimeApiClient.LastImportRequest);
        Assert.Equal(["agent-profile"], runtimeApiClient.LastImportRequest.SelectedFragmentIds);
        Assert.Equal(["action-key"], runtimeApiClient.LastImportRequest.SelectedActionIds);
        Assert.Equal("plan-1", runtimeApiClient.LastImportRequest.PlanId);
        Assert.Equal("secret-local-value", runtimeApiClient.LastPreviewRequest?.InputValues["input-key"]);
        Assert.Contains("plan-1", runtimeApiClient.DiscardedImportPlanIds);
    }

    [Fact]
    public async Task UseStackWizard_RepeatedPreviewsReleaseSupersededPlansAndCleanupIsIdempotent()
    {
        var root = CreateTempDirectory();
        var stackPath = await CreateStackArchiveAsync(
            root,
            "team-stack",
            "Team Stack",
            includeFragment: true,
            includePackage: false,
            fragmentDefaultSelected: true);
        var library = new LocalStackLibraryService(Path.Combine(root, "library"));
        var stack = await library.ImportAsync(stackPath);
        var runtimeApiClient = new FakeRuntimeApiClient
        {
            GenerateUniqueImportPlanIds = true,
            MaximumActiveImportPlans = 16,
            ImportPreviewResponse = new RuntimeStackImportPreviewResponse(
                true,
                "unused",
                DateTimeOffset.UtcNow.AddMinutes(15),
                [new RuntimeStackImportActionDescriptor("action-key", "younics.ai.agent", "agent", "profile", "Agent profile", "Profile", DefaultSelected: true)],
                [],
                [],
                [],
                []),
        };
        var viewModel = new UseStackWizardViewModel(
            library,
            stack,
            runtimeApiClient,
            new RegistryPackageInstallService((_, _) => Task.FromResult(true)),
            (_, _) => Task.CompletedTask,
            _ => new FakeRegistryApiClient(),
            "https://registry.example/");

        await viewModel.InitializeAsync();
        var setupItem = Assert.Single(Assert.Single(viewModel.SetupPackageGroups).Items);
        Assert.Equal(1, runtimeApiClient.ImportPreviewCount);
        Assert.Single(runtimeApiClient.ActiveImportPlanIds);

        for (var index = 0; index < 20; index++)
        {
            setupItem.IsSelected = false;
            await WaitForConditionAsync(() => !viewModel.IsBusy && runtimeApiClient.ActiveImportPlanIds.Count == 0);
            setupItem.IsSelected = true;
            var expectedPreviewCount = index + 2;
            await WaitForConditionAsync(() =>
                !viewModel.IsBusy
                && runtimeApiClient.ImportPreviewCount == expectedPreviewCount
                && runtimeApiClient.ActiveImportPlanIds.Count == 1);
        }

        Assert.Empty(viewModel.ImportErrors);
        Assert.Equal(21, runtimeApiClient.ImportPreviewCount);
        await viewModel.CancelCommand.ExecuteAsync(null);
        Assert.Empty(runtimeApiClient.ActiveImportPlanIds);
        Assert.Equal(
            runtimeApiClient.ImportPreviewCount,
            runtimeApiClient.DiscardedImportPlanIds.Distinct(StringComparer.Ordinal).Count());

        var discardCount = runtimeApiClient.DiscardedImportPlanIds.Count;
        viewModel.Dispose();
        viewModel.Dispose();
        Assert.Equal(discardCount, runtimeApiClient.DiscardedImportPlanIds.Count);
    }

    [Fact]
    public async Task UseStackWizard_DisposeDoesNotWaitForAsynchronousPlanDiscard()
    {
        var root = CreateTempDirectory();
        var stackPath = await CreateStackArchiveAsync(
            root,
            "team-stack",
            "Team Stack",
            includeFragment: true,
            includePackage: false,
            fragmentDefaultSelected: true);
        var library = new LocalStackLibraryService(Path.Combine(root, "library"));
        var stack = await library.ImportAsync(stackPath);
        var discardStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDiscard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtimeApiClient = new FakeRuntimeApiClient
        {
            ImportPreviewResponse = new RuntimeStackImportPreviewResponse(
                true,
                "plan-1",
                DateTimeOffset.UtcNow.AddMinutes(15),
                [new RuntimeStackImportActionDescriptor("action-key", "younics.ai.agent", "agent", "profile", "Agent profile", "Profile", DefaultSelected: true)],
                [],
                [],
                [],
                []),
            DiscardStackImportPlanFactory = async (_, _) =>
            {
                discardStarted.TrySetResult();
                await releaseDiscard.Task.ConfigureAwait(false);
            },
        };
        var viewModel = new UseStackWizardViewModel(
            library,
            stack,
            runtimeApiClient,
            new RegistryPackageInstallService((_, _) => Task.FromResult(true)),
            (_, _) => Task.CompletedTask,
            _ => new FakeRegistryApiClient(),
            "https://registry.example/");
        await viewModel.InitializeAsync();

        var dispose = Task.Run(viewModel.Dispose);
        try
        {
            await discardStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await dispose.WaitAsync(TimeSpan.FromSeconds(2));
            var cleanup = viewModel.DisposeAsync().AsTask();
            Assert.False(cleanup.IsCompleted);

            releaseDiscard.TrySetResult();
            await cleanup.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseDiscard.TrySetResult();
            await dispose.WaitAsync(TimeSpan.FromSeconds(5));
            await viewModel.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(1, runtimeApiClient.DiscardImportPlanCallCount);
        Assert.Equal(["plan-1"], runtimeApiClient.DiscardedImportPlanIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UseStackWizard_DisposeAsyncContainsDiscardFailure(bool cancellation)
    {
        var root = CreateTempDirectory();
        var stackPath = await CreateStackArchiveAsync(
            root,
            "team-stack",
            "Team Stack",
            includeFragment: true,
            includePackage: false,
            fragmentDefaultSelected: true);
        var library = new LocalStackLibraryService(Path.Combine(root, "library"));
        var stack = await library.ImportAsync(stackPath);
        var failure = new InvalidOperationException("Discard transport failed.");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var runtimeApiClient = new FakeRuntimeApiClient
        {
            ImportPreviewResponse = new RuntimeStackImportPreviewResponse(
                true,
                "plan-1",
                DateTimeOffset.UtcNow.AddMinutes(15),
                [new RuntimeStackImportActionDescriptor("action-key", "younics.ai.agent", "agent", "profile", "Agent profile", "Profile", DefaultSelected: true)],
                [],
                [],
                [],
                []),
            DiscardStackImportPlanFactory = (_, _) => cancellation
                ? Task.FromCanceled(canceled.Token)
                : Task.FromException(failure),
        };
        var viewModel = new UseStackWizardViewModel(
            library,
            stack,
            runtimeApiClient,
            new RegistryPackageInstallService((_, _) => Task.FromResult(true)),
            (_, _) => Task.CompletedTask,
            _ => new FakeRegistryApiClient(),
            "https://registry.example/");
        await viewModel.InitializeAsync();
        var logStart = AppSessionLog.Snapshot().Count;

        await viewModel.DisposeAsync();
        await viewModel.DisposeAsync();

        Assert.Equal(1, runtimeApiClient.DiscardImportPlanCallCount);
        Assert.Contains(
            AppSessionLog.Snapshot().Skip(logStart),
            entry => entry.Message == "Failed to discard a Stack import preview plan."
                     && (cancellation
                          ? entry.ExceptionText?.StartsWith(typeof(TaskCanceledException).FullName!, StringComparison.Ordinal) == true
                          : entry.ExceptionText == failure.ToString()));
    }

    [Fact]
    public async Task UseStackWizard_DisposeCancelsActivePreviewAndDiscardsItsLatePlan()
    {
        var root = CreateTempDirectory();
        var stackPath = await CreateStackArchiveAsync(
            root,
            "team-stack",
            "Team Stack",
            includeFragment: true,
            includePackage: false,
            fragmentDefaultSelected: true);
        var library = new LocalStackLibraryService(Path.Combine(root, "library"));
        var stack = await library.ImportAsync(stackPath);
        var previewStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePreview = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previewResponse = new RuntimeStackImportPreviewResponse(
            true,
            "late-plan",
            DateTimeOffset.UtcNow.AddMinutes(15),
            [new RuntimeStackImportActionDescriptor("action-key", "younics.ai.agent", "agent", "profile", "Agent profile", "Profile", DefaultSelected: true)],
            [],
            [],
            [],
            []);
        var runtimeApiClient = new FakeRuntimeApiClient
        {
            ImportPreviewResponse = previewResponse,
            PreviewStackImportFactory = async (_, cancellationToken) =>
            {
                using var registration = cancellationToken.Register(() => cancellationObserved.TrySetResult());
                previewStarted.TrySetResult();
                await releasePreview.Task.ConfigureAwait(false);
                return previewResponse;
            },
        };
        var viewModel = new UseStackWizardViewModel(
            library,
            stack,
            runtimeApiClient,
            new RegistryPackageInstallService((_, _) => Task.FromResult(true)),
            (_, _) => Task.CompletedTask,
            _ => new FakeRegistryApiClient(),
            "https://registry.example/");

        var initialization = viewModel.InitializeAsync();
        await previewStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        viewModel.Dispose();
        var cleanup = viewModel.DisposeAsync().AsTask();
        try
        {
            await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(cleanup.IsCompleted);
            releasePreview.TrySetResult();
            await Task.WhenAll(initialization, cleanup).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releasePreview.TrySetResult();
            await Task.WhenAll(initialization, cleanup).WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(1, runtimeApiClient.DiscardImportPlanCallCount);
        Assert.Equal(["late-plan"], runtimeApiClient.DiscardedImportPlanIds);
        Assert.Empty(runtimeApiClient.ActiveImportPlanIds);
    }

    [Fact]
    public async Task UseStackWizard_DisposalDoesNotDiscardApplyingPlanUntilFailedImportSettles()
    {
        var root = CreateTempDirectory();
        var stackPath = await CreateStackArchiveAsync(
            root,
            "team-stack",
            "Team Stack",
            includeFragment: true,
            includePackage: false,
            fragmentDefaultSelected: true);
        var library = new LocalStackLibraryService(Path.Combine(root, "library"));
        var stack = await library.ImportAsync(stackPath);
        var importStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseImport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtimeApiClient = new FakeRuntimeApiClient
        {
            GenerateUniqueImportPlanIds = true,
            ImportPreviewResponse = new RuntimeStackImportPreviewResponse(
                true,
                "unused",
                DateTimeOffset.UtcNow.AddMinutes(15),
                [new RuntimeStackImportActionDescriptor("action-key", "younics.ai.agent", "agent", "profile", "Agent profile", "Profile", DefaultSelected: true)],
                [],
                [],
                [],
                []),
            ImportStackFactory = async (_, _) =>
            {
                importStarted.TrySetResult();
                await releaseImport.Task;
                throw new InvalidOperationException("Import transport failed.");
            },
        };
        var viewModel = new UseStackWizardViewModel(
            library,
            stack,
            runtimeApiClient,
            new RegistryPackageInstallService((_, _) => Task.FromResult(true)),
            (_, _) => Task.CompletedTask,
            _ => new FakeRegistryApiClient(),
            "https://registry.example/");
        await viewModel.InitializeAsync();

        var apply = viewModel.ApplyCommand.ExecuteAsync(null);
        await importStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var applyingPlanId = Assert.IsType<string>(runtimeApiClient.LastImportRequest?.PlanId);
        Assert.DoesNotContain(applyingPlanId, runtimeApiClient.DiscardedImportPlanIds);

        viewModel.Dispose();
        Assert.DoesNotContain(applyingPlanId, runtimeApiClient.DiscardedImportPlanIds);

        releaseImport.TrySetResult();
        await apply;
        Assert.Contains(applyingPlanId, runtimeApiClient.DiscardedImportPlanIds);
        Assert.Contains("Import transport failed.", viewModel.ImportErrors);
    }

    [Fact]
    public void UseStackRequiredInput_PublicValuesRemainVisible()
    {
        var input = new RuntimeStackRequiredInputDescriptor(
            "input-key",
            "test.package",
            "test.contributor",
            "region",
            "Region",
            RuntimeStackInputSensitivity.Public,
            true);
        var viewModel = new UseStackRequiredInputValueViewModel(input, "us-east", () => { });

        Assert.False(viewModel.IsSecret);
        Assert.Equal('\0', viewModel.PasswordCharacter);
        Assert.Equal("us-east", viewModel.ReviewValue);
    }

    [Fact]
    public async Task UseStackWizard_ImportedStackShowsManifestDisplayDetails()
    {
        var root = CreateTempDirectory();
        var stackPath = await CreateStackArchiveAsync(root, "team-stack", "Team Stack", includeFragment: true, includePackage: false, includeDisplayDetails: true);
        var library = new LocalStackLibraryService(Path.Combine(root, "library"));
        var stack = await library.ImportAsync(stackPath);
        var viewModel = new UseStackWizardViewModel(
            library,
            stack,
            new FakeRuntimeApiClient(),
            new RegistryPackageInstallService((_, _) => Task.FromResult(true)),
            (_, _) => Task.CompletedTask,
            _ => new FakeRegistryApiClient(),
            "https://registry.example/");

        await viewModel.InitializeAsync();

        var setupItem = Assert.Single(Assert.Single(viewModel.SetupPackageGroups).Items);
        Assert.Equal("Agent Profiles", Assert.Single(Assert.Single(viewModel.SetupPackageGroups).ItemGroups).DisplayName);
        Assert.Equal("Blender Artist", setupItem.DisplayName);
        Assert.Equal("Custom instructions, Provider connections", setupItem.Summary);
        Assert.Collection(
            setupItem.Details,
            detail =>
            {
                Assert.Equal("Custom instructions", detail.Label);
                Assert.Equal("Use a concise tone.", detail.ValuePreview);
                Assert.Equal("Include value", detail.Behavior);
            },
            detail =>
            {
                Assert.Equal("Provider connections", detail.Label);
                Assert.Equal("Importer will provide this value.", detail.ValuePreview);
                Assert.Equal("Ask on import", detail.Behavior);
            });
    }

    [Fact]
    public async Task UseStackWizard_HonorsManifestDefaultSelectedFalse()
    {
        var root = CreateTempDirectory();
        var stackPath = await CreateStackArchiveAsync(root, "team-stack", "Team Stack", includeFragment: true, includePackage: false);
        var library = new LocalStackLibraryService(Path.Combine(root, "library"));
        var stack = await library.ImportAsync(stackPath);
        using var viewModel = new UseStackWizardViewModel(
            library,
            stack,
            new FakeRuntimeApiClient(),
            new RegistryPackageInstallService((_, _) => Task.FromResult(true)),
            (_, _) => Task.CompletedTask,
            _ => new FakeRegistryApiClient(),
            "https://registry.example/");

        await viewModel.InitializeAsync();

        Assert.False(Assert.Single(Assert.Single(viewModel.SetupPackageGroups).Items).IsSelected);
        Assert.Empty(viewModel.ImportActions);
    }

    [Fact]
    public async Task UseStackWizard_ApplyInstallsPackagesBeforeImportingSetup()
    {
        var root = CreateTempDirectory();
        var stackPath = await CreateStackArchiveAsync(
            root,
            "team-stack",
            "Team Stack",
            includeFragment: true,
            includePackage: true,
            includeRequiredInput: true,
            fragmentDefaultSelected: true,
            installTag: "preview",
            minimumVersion: "2.3.0",
            packageRequired: false);
        var library = new LocalStackLibraryService(Path.Combine(root, "library"));
        var stack = await library.ImportAsync(stackPath);
        var installPlan = new RegistryResolveInstallPlanResponse(
            true,
            [new RegistryPackageInstallPlanItem(
                "younics.ai.agent",
                CurrentVersion: null,
                Version: "2.3.1",
                PackageContentIdentity: "package-content-identity",
                ActionKind: RegistryPackageActionKinds.PackageInstall,
                DeprecatedMessage: null,
                DependsOn: [],
                Targets: [],
                Artifacts:
                [
                    new RegistryPackageProjectionArtifact(
                        "shared",
                        null,
                        "sha256",
                        1024,
                        "https://registry.example/packages/younics.ai.agent/2.3.1/download",
                        "source-sha256",
                        "manifest-sha256",
                        "content-identity",
                        1),
                ])],
            [],
            [],
            [],
            []);
        var noChangesPlan = new RegistryResolveInstallPlanResponse(true, [], [], [], [], []);
        var runtimeInstallPlan = new RuntimeRegistryResolveInstallPlanResponse(
            true,
            [new RuntimeRegistryPackageInstallPlanItem(
                "younics.ai.agent",
                CurrentVersion: null,
                Version: "2.3.1",
                PackageContentIdentity: "package-content-identity",
                ActionKind: RegistryPackageActionKinds.PackageInstall,
                DeprecatedMessage: null,
                DependsOn: [],
                Targets: [],
                Artifacts:
                [
                    new RuntimeRegistryPackageProjectionArtifact(
                        "shared",
                        null,
                        "sha256",
                        1024,
                        "https://registry.example/packages/younics.ai.agent/2.3.1/download",
                        "source-sha256",
                        "manifest-sha256",
                        "content-identity",
                        1),
                ])],
            [],
            [],
            [],
            [],
            ResolutionFingerprint: new string('f', 64));
        var registryClient = new FakeRegistryApiClient
        {
            InstallPlanResponses = [installPlan, installPlan, noChangesPlan],
        };
        var runtimeApiClient = new FakeRuntimeApiClient
        {
            ImportPreviewResponse = new RuntimeStackImportPreviewResponse(
                true,
                "plan-1",
                DateTimeOffset.UtcNow.AddMinutes(15),
                [new RuntimeStackImportActionDescriptor("action-key", "younics.ai.agent", "agent", "profile", "Agent profile", "Profile", DefaultSelected: true, "Import profile.")],
                [new RuntimeStackRequiredInputDescriptor("input-key", "younics.ai.agent", "agent", "api-key", "API key", RuntimeStackInputSensitivity.Secret, true)],
                [],
                [],
                []),
            ImportResponse = new RuntimeStackImportResponse(
                RuntimeStackImportOutcome.Completed,
                [new RuntimeStackImportedItemDescriptor("profile", "younics.ai.agent", "agent", "Agent profile", "Profile")],
                new Dictionary<string, string>(),
                [],
                [],
                []),
            RegistryPlan = runtimeInstallPlan,
            RegistryPlanAfterApply = new(true, [], [], [], [], [], ResolutionFingerprint: new string('f', 64)),
            PackageStoreStageOperationResult = SuccessPackageOperation() with
            {
                ImpactedPackageIds = ["younics.ai.agent"],
            },
        };
        var approvePackages = false;
        var reviews = new List<RegistryPackageChangePreflight>();
        using var installService = new RegistryPackageInstallService((review, _) =>
        {
            reviews.Add(review);
            return Task.FromResult(approvePackages);
        });
        await using var viewModel = new UseStackWizardViewModel(
            library,
            stack,
            runtimeApiClient,
            installService,
            (stamp, _) =>
            {
                runtimeApiClient.Events.Add("presentation:" + stamp.SessionGeneration);
                return Task.CompletedTask;
            },
            _ => registryClient,
            "https://registry.example/");

        await viewModel.InitializeAsync();

        var packageRow = Assert.Single(viewModel.PackageRows);
        Assert.Equal("Will install 2.3.1", packageRow.StatusText);
        Assert.False(viewModel.CanApply);
        var resolveRequirement = Assert.Single(runtimeApiClient.LastRegistryPlanRequest!.Packages);
        Assert.Equal("preview", resolveRequirement.Tag);
        Assert.Equal(">=2.3.0", resolveRequirement.VersionRange);
        Assert.False(resolveRequirement.Required);

        Assert.Single(viewModel.RequiredInputs).Value = "fresh-install-value";
        Assert.True(viewModel.CanApply);
        Assert.Equal("Review package changes", viewModel.PrimaryActionText);
        await viewModel.ApplyCommand.ExecuteAsync(null);
        Assert.Null(runtimeApiClient.LastRegistryApplyRequest);
        Assert.Null(runtimeApiClient.LastImportRequest);
        Assert.Equal("fresh-install-value", Assert.Single(viewModel.RequiredInputs).Value);
        Assert.True(viewModel.CanApply);
        Assert.Empty(viewModel.InstallPlanErrors);

        approvePackages = true;
        await viewModel.ApplyCommand.ExecuteAsync(null);

        Assert.Null(runtimeApiClient.LastImportRequest);
        Assert.Contains("Review the refreshed", viewModel.StatusText, StringComparison.Ordinal);
        Assert.Equal("Use Stack", viewModel.PrimaryActionText);
        Assert.Equal(2, reviews.Count);
        Assert.All(reviews, review =>
        {
            Assert.Equal(viewModel.PackageSource, Assert.Single(review.ExpectedPlans).RegistryOrigin);
            var change = Assert.Single(review.Plan.Items);
            Assert.Equal("younics.ai.agent", change.PackageId);
            Assert.Equal("2.3.1", change.Version);
        });
        Assert.Equal("fresh-install-value", runtimeApiClient.LastPreviewRequest!.InputValues["input-key"]);
        await viewModel.ApplyCommand.ExecuteAsync(null);
        Assert.Equal(["install", "presentation:1", "preview", "preview", "preview", "import"], runtimeApiClient.Events);
        var appliedRequirement = Assert.Single(runtimeApiClient.LastRegistryApplyRequest!.Packages);
        Assert.Equal("preview", appliedRequirement.Tag);
        Assert.Equal(">=2.3.0", appliedRequirement.VersionRange);
        Assert.False(appliedRequirement.Required);
        Assert.Equal(new string('f', 64), runtimeApiClient.LastRegistryApplyRequest.ExpectedResolutionFingerprint);
        Assert.Equal(["agent-profile"], runtimeApiClient.LastImportRequest?.SelectedFragmentIds);
        Assert.Equal(["action-key"], runtimeApiClient.LastImportRequest?.SelectedActionIds);
    }

    private static StacksWindowViewModel CreateViewModel(
        string root,
        FakeRegistryApiClient registryClient,
        LocalStackLibraryService? library = null,
        Func<Uri, object?>? tokenProvider = null,
        FakeRuntimeApiClient? runtimeApiClient = null,
        TimeSpan? registrySearchThrottleDelay = null,
        TimeSpan? registryDetailSpinnerDelay = null)
        => new(
            library ?? new LocalStackLibraryService(Path.Combine(root, "library")),
            new FakeStackArchivePicker(),
            runtimeApiClient ?? new FakeRuntimeApiClient(),
            registryClientFactory: _ => registryClient,
            registrySearchThrottleDelay: registrySearchThrottleDelay,
            registryDetailSpinnerDelay: registryDetailSpinnerDelay)
        {
            BindHostReview = () => new(() => runtimeApiClient ?? throw new InvalidOperationException()),
        };

    private static RegistryStackSummary CreateRegistryStackSummary(string stackId, string name, RegistryStackStats? stats = null)
        => new(
            stackId,
            name,
            "A shared Stack.",
            PackageCount: 1,
            FragmentCount: 0,
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow,
            stats);

    private static RegistryStackDetails CreateRegistryStackDetails(string stackId, string name, RegistryStackStats? stats = null)
        => new(
            stackId,
            name,
            "A shared Stack.",
            [new RegistryStackPackageRequirement("younics.ai.agent", "latest", null, "1.0.0", true)],
            [new RegistryStackFragmentSummary(
                "agent-profile",
                "younics.ai.agent",
                "younics.ai.agent.profile",
                "younics.ai.agent/profile",
                1,
                "Agent profile",
                "Profile settings.",
                true,
                "profile",
                "agent-profile",
                [new RegistryStackFragmentDetail("Custom instructions", "Use a concise tone.", "Include value")])],
            [new RegistryStackRequiredInput("api-key", "younics.ai.agent", "agent", "API key", "Provider key.", true)],
            new RegistryStackArtifact("", 0, $"https://registry.example/api/v1/stacks/{stackId}/download"),
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow,
            stats);

    private static RuntimeStackExportItemDescriptor CreateExportItem(
        string ownerPackageId,
        string itemId,
        string displayName,
        IReadOnlyList<RuntimeStackExportItemDetail>? details = null,
        string kind = "Configuration",
        string? contributorId = null,
        bool defaultSelected = true)
        => new(
            contributorId ?? ownerPackageId + ".contributor",
            ownerPackageId,
            itemId,
            displayName,
            kind,
            DefaultSelected: defaultSelected,
            Description: "Exportable setup item.",
            Details: details ?? []);

    private static ActivePackageDescriptor CreateActivePackage(string packageId, string displayName)
        => new(packageId, displayName, "1.0.0", PackageHostRoles.App | PackageHostRoles.Runtime, null, true, PackageReadinessState.Ready, []);

    private static async Task<string> CreateStackArchiveAsync(
        string root,
        string stackId,
        string name,
        bool includeFragment = false,
        bool includePackage = true,
        bool includeRequiredInput = false,
        bool includeDisplayDetails = false,
        bool fragmentDefaultSelected = false,
        IReadOnlyList<string>? requiredFeatures = null,
        string installTag = "latest",
        string? minimumVersion = "1.0.0",
        bool packageRequired = true)
    {
        var path = Path.Combine(root, stackId + ".sunderstack");
        var payloadFiles = new Dictionary<string, string>();
        IReadOnlyList<SunderStackFragmentManifest> fragments = [];
        if (includeFragment)
        {
            var payloadPath = Path.Combine(root, "agent-profile.json");
            await File.WriteAllTextAsync(payloadPath, "{}\n");
            payloadFiles["payload/fragments/agent-profile.json"] = payloadPath;
            fragments =
            [
                new SunderStackFragmentManifest
                {
                    FragmentId = "agent-profile",
                    OwnerPackageId = "younics.ai.agent",
                    ContributorId = "agent",
                    SchemaId = "agent.profile",
                    SchemaVersion = 1,
                    DisplayName = includeDisplayDetails ? "Blender Artist" : "Agent profile",
                    Description = "Profile settings.",
                    DefaultSelected = fragmentDefaultSelected,
                    PayloadPath = "payload/fragments/agent-profile.json",
                    RequiredInputs = includeRequiredInput
                        ? [new SunderStackRequiredInputManifest { InputId = "api-key", Label = "API key", Sensitivity = "Secret", Required = true }]
                        : [],
                    Preview = new SunderStackFragmentPreview
                    {
                        SourceItemId = "profile",
                        Kind = "agent-profile",
                        DisplayDetails = includeDisplayDetails
                            ?
                            [
                                new SunderStackFragmentDisplayDetail
                                {
                                    Label = "Custom instructions",
                                    Value = "Use a concise tone.",
                                    Behavior = "Include value",
                                },
                                new SunderStackFragmentDisplayDetail
                                {
                                    Label = "Provider connections",
                                    Value = "Importer will provide this value.",
                                    Behavior = "Ask on import",
                                },
                            ]
                            : [],
                    },
                },
            ];
        }

        await SunderStackArchiveWriter.WriteAsync(new SunderStackManifest
        {
            SchemaVersion = SunderStackFormat.CurrentSchemaVersion,
            MinReaderVersion = SunderStackFormat.CurrentReaderVersion,
            RequiredFeatures = requiredFeatures,
            StackId = stackId,
            Name = name,
            Summary = "A shared Stack.",
            CreatedAtUtc = DateTimeOffset.UtcNow.AddDays(-1),
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Packages = includePackage
                ?
                [
                    new SunderStackPackageRequirement
                    {
                        PackageId = "younics.ai.agent",
                        InstallTag = installTag,
                        MinimumVersion = minimumVersion,
                        Required = packageRequired,
                    },
                ]
                : [],
            Fragments = fragments,
        }, path, payloadFiles);
        return path;
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "sunder-stacks-window-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class FakeStackArchivePicker : IStackArchivePicker
    {
        public string? StackSavePath { get; init; }

        public string? LastSuggestedFileName { get; private set; }

        public Task<string?> PickStackPathAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(null);

        public Task<string?> PickStackSavePathAsync(string suggestedFileName, CancellationToken cancellationToken = default)
        {
            LastSuggestedFileName = suggestedFileName;
            return Task.FromResult(StackSavePath);
        }

    }

    private sealed class FakeRegistryApiClient : IRegistryApiClient
    {
        public Uri RegistryUrl { get; } = new("https://registry.example/");

        public Task<IReadOnlyList<RegistryPackageUpdateObservation>?> DiscoverUpdatesAsync(RegistryDiscoverPackageUpdatesRequest request, CancellationToken token)
            => throw new NotSupportedException();

        public IReadOnlyList<RegistryStackSummary> StackSearchResults { get; init; } = [];

        public RegistryStackDetails? StackDetails { get; init; }

        public Func<string, CancellationToken, Task<RegistryStackDetails?>>? StackDetailsFactory { get; init; }

        public string? StackDownloadSourcePath { get; init; }

        public Func<string, string, CancellationToken, Task>? StackDownloadFactory { get; init; }

        public string? LastStackSearchQuery { get; private set; }

        public string? LastStackDownloadDestination { get; private set; }

        public List<string?> StackSearchQueries { get; } = [];

        public List<RegistrySearchSort> StackSearchSorts { get; } = [];

        public string? LastDownloadedStackId { get; private set; }

        public string? LastPublishToken { get; private set; }

        public string? LastPublishPath { get; private set; }

        public string? LastDeleteStackId { get; private set; }

        public string? LastDeleteToken { get; private set; }

        public string? LastStarStackId { get; private set; }

        public string? LastStarToken { get; private set; }

        public string? LastUnstarStackId { get; private set; }

        public string? LastUnstarToken { get; private set; }

        public RegistryStackManagementOperationResponse DeleteStackResponse { get; init; } = new(true, "Deleted Stack.", []);

        public RegistryStackStarResponse StarStackResponse { get; init; } = new(true, "Starred Stack.", new RegistryStackStats(0, 1, true), []);

        public RegistryStackStarResponse UnstarStackResponse { get; init; } = new(true, "Unstarred Stack.", new RegistryStackStats(0, 0, false), []);

        public IReadOnlyList<RegistryResolveInstallPlanResponse> InstallPlanResponses { get; init; } = [new(true, [], [], [], [], [])];

        public List<RegistryResolveInstallPlanRequest> InstallPlanRequests { get; } = [];

        private int _installPlanResponseIndex;

        public Task<IReadOnlyList<RegistryPackageSummary>> SearchAsync(string? query, int skip, int take, RegistrySearchSort sort = RegistrySearchSort.Downloads, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RegistryPackageSummary>>([]);

        public Task<RegistryPackageDetails?> GetPackageAsync(string packageId, CancellationToken cancellationToken = default)
            => Task.FromResult<RegistryPackageDetails?>(null);

        public Task<RegistryPackageDetails?> GetPackageOverviewAsync(string packageId, string? version, string rid, CancellationToken cancellationToken)
            => GetPackageAsync(packageId, cancellationToken);

        public Task<RegistryPackageVersionDetails?> GetVersionAsync(string packageId, string version, CancellationToken cancellationToken = default)
            => Task.FromResult<RegistryPackageVersionDetails?>(null);

        public Task<IReadOnlyList<RegistryStackSummary>> SearchStacksAsync(string? query, int skip, int take, RegistrySearchSort sort = RegistrySearchSort.Downloads, CancellationToken cancellationToken = default)
        {
            LastStackSearchQuery = query;
            StackSearchQueries.Add(query);
            StackSearchSorts.Add(sort);
            return Task.FromResult<IReadOnlyList<RegistryStackSummary>>(StackSearchResults.Skip(skip).Take(take).ToArray());
        }

        public Task<RegistryStackDetails?> GetStackAsync(string stackId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return StackDetailsFactory is null
                ? Task.FromResult(StackDetails)
                : StackDetailsFactory(stackId, cancellationToken);
        }

        public Task<RegistryStackDetails?> GetStackAsync(string stackId, string bearerToken, CancellationToken cancellationToken = default)
            => GetStackAsync(stackId, cancellationToken);

        public Task<RegistryResolveUpdatesResponse> ResolveUpdatesAsync(RegistryResolveUpdatesRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new RegistryResolveUpdatesResponse([], [], []));

        public Task<RegistryResolveInstallPlanResponse> ResolveInstallPlanAsync(RegistryResolveInstallPlanRequest request, CancellationToken cancellationToken = default)
        {
            InstallPlanRequests.Add(request);
            var response = InstallPlanResponses[Math.Min(_installPlanResponseIndex, InstallPlanResponses.Count - 1)];
            _installPlanResponseIndex++;
            return Task.FromResult(response);
        }

        public async Task DownloadStackAsync(RegistryStackArtifact artifact, string stackId, string destinationPath, CancellationToken cancellationToken = default)
        {
            LastDownloadedStackId = stackId;
            LastStackDownloadDestination = destinationPath;
            if (StackDownloadFactory is not null)
            {
                await StackDownloadFactory(stackId, destinationPath, cancellationToken);
                return;
            }

            if (string.IsNullOrWhiteSpace(StackDownloadSourcePath))
            {
                throw new InvalidOperationException("No Stack download source configured.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            File.Copy(StackDownloadSourcePath, destinationPath, overwrite: true);
        }

        public Task<RegistryPublishStackResponse> PublishStackAsync(string stackPath, string bearerToken, CancellationToken cancellationToken = default)
        {
            LastPublishPath = stackPath;
            LastPublishToken = bearerToken;
            return Task.FromResult(new RegistryPublishStackResponse(true, "team-stack", "Published Stack 'team-stack'.", [], []));
        }

        public Task<RegistryStackManagementOperationResponse> DeleteStackAsync(string stackId, string bearerToken, CancellationToken cancellationToken = default)
        {
            LastDeleteStackId = stackId;
            LastDeleteToken = bearerToken;
            return Task.FromResult(DeleteStackResponse);
        }

        public Task<RegistryStackStarResponse> StarStackAsync(string stackId, string bearerToken, CancellationToken cancellationToken = default)
        {
            LastStarStackId = stackId;
            LastStarToken = bearerToken;
            return Task.FromResult(StarStackResponse);
        }

        public Task<RegistryStackStarResponse> UnstarStackAsync(string stackId, string bearerToken, CancellationToken cancellationToken = default)
        {
            LastUnstarStackId = stackId;
            LastUnstarToken = bearerToken;
            return Task.FromResult(UnstarStackResponse);
        }

        public void Dispose()
        {
        }
    }

    private sealed partial class FakeRuntimeApiClient : IRuntimeStacksClient, TestSupport.IReadyRuntimePrerequisiteTestClient
    {
        private string? _exportPath;
        private IReadOnlyList<PackageUiSnapshotDescriptor> _stagedPackageSources = [];
        private readonly object _importPlanGate = new();
        private readonly HashSet<string> _activeImportPlanIds = new(StringComparer.Ordinal);
        private int _importPreviewCount;
        private int _discardImportPlanCallCount;
        public RuntimeStackExportDiscoveryResponse ExportDiscoveryResponse { get; init; } = new([], [], []);

        public RuntimeStackImportPreviewResponse ImportPreviewResponse { get; init; } = new(true, "plan-1", DateTimeOffset.UtcNow.AddMinutes(15), [], [], [], [], []);

        public RuntimeStackImportResponse ImportResponse { get; init; } = new(RuntimeStackImportOutcome.Completed, [], new Dictionary<string, string>(), [], [], []);

        public Func<RuntimeStackImportRequest, CancellationToken, Task<RuntimeStackImportResponse>>? ImportStackFactory { get; init; }

        public Func<RuntimeStackImportPreviewRequest, CancellationToken, Task<RuntimeStackImportPreviewResponse>>? PreviewStackImportFactory { get; init; }

        public Func<string, CancellationToken, Task>? DiscardStackImportPlanFactory { get; init; }

        public RuntimeRegistryResolveInstallPlanResponse RegistryPlan { get; set; } = new(true, [], [], [], [], []);

        public RuntimeRegistryResolveInstallPlanResponse? RegistryPlanAfterApply { get; init; }

        public PackageOperationResult PackageStoreStageOperationResult { get; init; } = SuccessPackageOperation();

        public IReadOnlyList<ActivePackageDescriptor> ActivePackages { get; init; } = [];

        public IReadOnlyList<SessionPackageDescriptor> SessionPackages { get; init; } = [];

        public IReadOnlyList<InstalledPackageDescriptor> InstalledPackages { get; init; } = [];

        public RuntimeStackExportRequest? LastExportRequest { get; private set; }

        public RuntimeStackImportRequest? LastImportRequest { get; private set; }

        public RuntimeStackImportPreviewRequest? LastPreviewRequest { get; private set; }

        public RuntimeRegistryPackageBatchRequest? LastRegistryPlanRequest { get; private set; }

        public RuntimeRegistryPackageBatchRequest? LastRegistryApplyRequest { get; private set; }

        public PackageStoreStageRequest? LastPackageStoreStageRequest { get; private set; }

        public RuntimeRegistryPublishRequest? LastPublishRequest { get; private set; }

        public List<string> Events { get; } = [];

        public List<string> DiscardedImportPlanIds { get; } = [];

        public bool GenerateUniqueImportPlanIds { get; init; }

        public int MaximumActiveImportPlans { get; init; } = int.MaxValue;

        public int ImportPreviewCount
        {
            get
            {
                lock (_importPlanGate) return _importPreviewCount;
            }
        }

        public int DiscardImportPlanCallCount
        {
            get
            {
                lock (_importPlanGate) return _discardImportPlanCallCount;
            }
        }

        public IReadOnlyList<string> ActiveImportPlanIds
        {
            get
            {
                lock (_importPlanGate) return _activeImportPlanIds.ToArray();
            }
        }

        public bool WriteArchiveOnExport { get; init; }

        public Task<SystemStatusResponse?> GetSystemStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult<SystemStatusResponse?>(null);

        public Task<bool> IsRuntimeHealthyAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<IReadOnlyList<ActivePackageDescriptor>> GetActivePackagesAsync(CancellationToken cancellationToken = default) => Task.FromResult(ActivePackages);

        public Task<IReadOnlyList<SessionPackageDescriptor>> GetSessionPackagesAsync(CancellationToken cancellationToken = default) => Task.FromResult(SessionPackages);

        public Task<IReadOnlyList<PackageUiSnapshotDescriptor>> GetActivePackageUiSnapshotsAsync(string appRid, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<PackageUiSnapshotDescriptor>>([]);

        public Task<IReadOnlyList<PackageUiSnapshotDescriptor>> GetStagedPackageUiSnapshotsAsync(string stageId, string appRid, CancellationToken cancellationToken = default)
            => Task.FromResult(_stagedPackageSources);

        public Task DownloadPackageUiSnapshotAsync(PackageUiSnapshotDescriptor snapshot, Stream destination, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<InstalledPackageDescriptor>> GetInstalledPackagesAsync(CancellationToken cancellationToken = default) => Task.FromResult(InstalledPackages);

        public Task<PackageUninstallPlan> GetPackageUninstallPlanAsync(string packageId, CancellationToken cancellationToken = default)
            => Task.FromResult(new PackageUninstallPlan(
                packageId,
                [new PackageUninstallPlanPackage(packageId, packageId, "1.0.0")],
                [],
                [packageId],
                new PackageLifecycleChangeSet([packageId], [packageId], [packageId], [packageId], false),
                PackageUninstallDataBehavior.Retain,
                [packageId],
                new string('a', 64)));

        public Task<RuntimeRegistryResolveInstallPlanResponse> ResolveRegistryPackagePlanAsync(RuntimeRegistryPackageBatchRequest request, CancellationToken cancellationToken = default)
        {
            LastRegistryPlanRequest = request;
            return Task.FromResult(RegistryPlan);
        }

        public Task<RuntimeRegistryPackageChangeResult> ApplyRegistryPackagePlanAsync(RuntimeRegistryPackageBatchRequest request, CancellationToken cancellationToken = default)
        {
            LastRegistryApplyRequest = request;
            Events.Add("install");
            var result = new RuntimeRegistryPackageChangeResult(
                true,
                RuntimeRegistryErrorCode.None,
                "Installed packages.",
                true,
                false,
                RegistryPlan.Warnings,
                [],
                RegistryPlan.Items.Select(item => item.PackageId).ToArray(),
                RegistryPlan.Items)
            {
                CommittedStamp = new RuntimePackageStamp(Guid.Parse("00000000-0000-0000-0000-000000000001"), 1),
            };
            if (RegistryPlanAfterApply is not null) RegistryPlan = RegistryPlanAfterApply;
            return Task.FromResult(result);
        }

        public Task<RuntimeRegistryPackageChangeResult> InstallRegistryPackageAsync(RuntimeRegistryPackageRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new RuntimeRegistryPackageChangeResult(true, RuntimeRegistryErrorCode.None, "Installed package.", true, false, [], [], [request.PackageId], []));

        public Task<RuntimeRegistryPackageChangeResult> UpdateRegistryPackagesAsync(RuntimeRegistryUpdateRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new RuntimeRegistryPackageChangeResult(true, RuntimeRegistryErrorCode.None, "Updated packages.", true, false, [], [], [], []));

        public Task<RuntimeRegistryPackageChangeResult> AdoptRegistryPackageSourceAsync(RuntimeRegistrySourceAdoptionRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new RuntimeRegistryPackageChangeResult(true, RuntimeRegistryErrorCode.None, "Adopted package source.", true, false, [], [], [request.PackageId], []));

        public Task<RegistryPackageStarResponse> SetRegistryPackageStarAsync(RuntimeRegistryStarRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new RegistryPackageStarResponse(true, "Updated package star.", null, []));

        public Task<RegistryStackStarResponse> SetRegistryStackStarAsync(RuntimeRegistryStarRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new RegistryStackStarResponse(true, "Updated Stack star.", new RegistryStackStats(0, request.Starred ? 1 : 0, request.Starred), []));

        public Task<RegistryPublishStackResponse> PublishRegistryStackAsync(RuntimeRegistryPublishRequest request, CancellationToken cancellationToken = default)
        {
            LastPublishRequest = request;
            return Task.FromResult(new RegistryPublishStackResponse(true, "team-stack", "Published Stack 'team-stack'.", [], []));
        }

        public Task<RegistryStackManagementOperationResponse> SetRegistryStackVisibilityAsync(RuntimeRegistryStackVisibilityRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new RegistryStackManagementOperationResponse(true, "Deleted Stack.", []));

        public Uri CreatePackageAssetUri(string packageId, string assetPath) => new($"file:///packages/{packageId}/{assetPath}");

        public Task<ContentUploadDescriptor> UploadPackageAsync(string packagePath, CancellationToken cancellationToken = default)
            => Task.FromResult(new ContentUploadDescriptor("package-upload", "test-hash", 0, Path.GetFileName(packagePath), "application/vnd.sunder.package"));

        public Task<ContentUploadDescriptor> UploadStackAsync(string stackPath, CancellationToken cancellationToken = default)
            => Task.FromResult(new ContentUploadDescriptor(
                "stack-upload",
                "test-hash",
                new FileInfo(stackPath).Length,
                Path.GetFileName(stackPath),
                "application/vnd.sunder.stack"));

        public Task<ContentUploadDescriptor> UploadStackMediaAsync(string mediaPath, string contentType, CancellationToken cancellationToken = default)
            => Task.FromResult(new ContentUploadDescriptor(
                "media-upload",
                "test-hash",
                new FileInfo(mediaPath).Length,
                Path.GetFileName(mediaPath),
                contentType));

        public Task<PackageStoreStageResult> StagePackageStoreChangesAsync(PackageStoreStageRequest request, CancellationToken cancellationToken = default)
        {
            LastPackageStoreStageRequest = request;
            var impactedPackageIds = request.Mutations.Select(GetMutationPackageId).ToArray();
            _stagedPackageSources = impactedPackageIds
                .Select(packageId => RuntimeContractTestData.Snapshot(packageId, PackageSourceKind.Installed, packageId))
                .ToArray();
            return Task.FromResult(new PackageStoreStageResult(
                "stage-1",
                SuccessPackageOperation() with
                {
                    ImpactedPackageIds = impactedPackageIds,
                },
                impactedPackageIds.Select(packageId => new ActivePackageDescriptor(packageId, packageId, "1.0.0", PackageHostRoles.App | PackageHostRoles.Runtime, null, true, PackageReadinessState.Ready, [])).ToArray()));
        }

        public Task<PackageOperationResult> CommitPackageStoreStageAsync(string stageId, CancellationToken cancellationToken = default)
        {
            Events.Add("install");
            return Task.FromResult(PackageStoreStageOperationResult);
        }

        public Task<RuntimePackageStageStatus> GetPackageStoreStageStatusAsync(
            string stageId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new RuntimePackageStageStatus(
                stageId,
                RuntimePackageStageKind.PackageStore,
                RuntimePackageStageState.Committed,
                DateTimeOffset.UtcNow,
                PackageStoreStageOperationResult.CommittedStamp,
                PackageStoreStageOperationResult.RuntimeSessionApplied,
                PackageStoreStageOperationResult.RuntimeSessionReconciliationPending,
                PackageStoreStageOperationResult.Message));

        public Task DiscardPackageStoreStageAsync(string stageId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<PackageSettingsSchemaDescriptor>> GetPackageSettingsSchemasAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<PackageSettingsSchemaDescriptor>>([]);

        public Task<PackageSettingsValuesResponse?> GetPackageSettingsValuesAsync(string packageId, CancellationToken cancellationToken = default) => Task.FromResult<PackageSettingsValuesResponse?>(null);

        public Task SavePackageSettingsValuesAsync(string packageId, IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<PackageAuthStatusResponse?> GetPackageAuthStatusAsync(string packageId, CancellationToken cancellationToken = default) => Task.FromResult<PackageAuthStatusResponse?>(null);

        public Task<PackageAuthSessionStartResponse?> StartPackageAuthAsync(string packageId, CancellationToken cancellationToken = default) => Task.FromResult<PackageAuthSessionStartResponse?>(null);

        public Task<PackageAuthSessionStatusResponse?> GetPackageAuthSessionStatusAsync(string packageId, string authSessionId, CancellationToken cancellationToken = default) => Task.FromResult<PackageAuthSessionStatusResponse?>(null);

        public Task<PackageAuthStatusResponse?> DisconnectPackageAuthAsync(string packageId, CancellationToken cancellationToken = default) => Task.FromResult<PackageAuthStatusResponse?>(null);

        public Task ShutdownAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<RuntimeStackExportDiscoveryResponse> ListStackExportItemsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ExportDiscoveryResponse);

        public async Task<RuntimeStackExportResponse> ExportStackAsync(RuntimeStackExportRequest request, CancellationToken cancellationToken = default)
        {
            LastExportRequest = request;
            var exportPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sunderstack");
            _exportPath = exportPath;
            if (WriteArchiveOnExport)
            {
                var selectedPackages = (request.SelectedPackages ?? [])
                    .Concat(ExportDiscoveryResponse.Items
                    .Where(item => request.SelectedItems.Any(selected => string.Equals(selected.ContributorId, item.ContributorId, StringComparison.Ordinal)
                                                                && string.Equals(selected.ItemId, item.ItemId, StringComparison.Ordinal)))
                    .Select(item => item.OwnerPackageId))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(packageId => new SunderStackPackageRequirement
                    {
                        PackageId = packageId,
                        InstallTag = "latest",
                        Required = true,
                    })
                    .ToArray();
                await SunderStackArchiveWriter.WriteAsync(new SunderStackManifest
                {
                    SchemaVersion = 1,
                    StackId = request.StackId,
                    Name = request.Name,
                    Summary = request.Summary,
                    ReadmeMarkdown = request.ReadmeMarkdown,
                    CreatedAtUtc = DateTimeOffset.UtcNow,
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                    Packages = selectedPackages,
                    Fragments = [],
                    Media = request.Media?.Select(media => new SunderStackMediaManifest
                    {
                        Path = media.ContentPath,
                        FileName = media.FileName,
                        ContentType = media.ContentType,
                        Size = new FileInfo(media.UploadId).Length,
                        AltText = media.AltText,
                        SortOrder = media.SortOrder,
                    }).ToArray(),
                }, exportPath, request.Media?.ToDictionary(media => media.ContentPath, media => media.UploadId) ?? [], cancellationToken);
            }
            else
            {
                await File.WriteAllBytesAsync(exportPath, [], cancellationToken);
            }

            var info = new FileInfo(exportPath);
            return new RuntimeStackExportResponse(true, new ContentDownloadDescriptor("download", string.Empty, info.Length, info.Name, "application/vnd.sunder.stack", "downloads/download"), [], []);
        }

        public Task DownloadContentAsync(ContentDownloadDescriptor download, string destinationPath, CancellationToken cancellationToken = default)
        {
            if (_shared is not null && download.ContentHash == _shared.Sha256)
                return File.WriteAllBytesAsync(destinationPath, _sharedBytes, cancellationToken);
            File.Copy(_exportPath ?? throw new InvalidOperationException("No Stack export is available."), destinationPath, overwrite: true);
            return Task.CompletedTask;
        }

        public async Task<RuntimeStackImportPreviewResponse> PreviewStackImportAsync(RuntimeStackImportPreviewRequest request, CancellationToken cancellationToken = default)
        {
            LastPreviewRequest = request;
            Events.Add("preview");
            RuntimeStackImportPreviewResponse response;
            lock (_importPlanGate)
            {
                if (_activeImportPlanIds.Count >= MaximumActiveImportPlans)
                {
                    throw new InvalidOperationException("The Runtime Stack import plan capacity was reached.");
                }

                _importPreviewCount++;
                response = GenerateUniqueImportPlanIds
                    ? ImportPreviewResponse with { PlanId = $"plan-{_importPreviewCount}" }
                    : ImportPreviewResponse;
            }

            if (PreviewStackImportFactory is not null)
            {
                response = await PreviewStackImportFactory(request, cancellationToken);
            }

            lock (_importPlanGate)
            {
                if (response.Success && !string.IsNullOrWhiteSpace(response.PlanId))
                {
                    _activeImportPlanIds.Add(response.PlanId);
                }
            }

            return response;
        }

        public async Task<RuntimeStackImportResponse> ImportStackAsync(RuntimeStackImportRequest request, CancellationToken cancellationToken = default)
        {
            LastImportRequest = request;
            Events.Add("import");
            lock (_importPlanGate) _activeImportPlanIds.Remove(request.PlanId);
            return ImportStackFactory is null
                ? ImportResponse
                : await ImportStackFactory(request, cancellationToken);
        }

        public async Task DiscardStackImportPlanAsync(string planId, CancellationToken cancellationToken = default)
        {
            lock (_importPlanGate)
            {
                _discardImportPlanCallCount++;
            }

            if (DiscardStackImportPlanFactory is not null)
            {
                await DiscardStackImportPlanFactory(planId, cancellationToken);
            }

            lock (_importPlanGate)
            {
                DiscardedImportPlanIds.Add(planId);
                _activeImportPlanIds.Remove(planId);
            }
        }

        public void Dispose()
        {
        }

        private static PackageOperationResult Success()
            => SuccessPackageOperation();

        private static string GetMutationPackageId(PackageStoreMutationRequest mutation)
            => !string.IsNullOrWhiteSpace(mutation.PackageId)
                ? mutation.PackageId
                : Path.GetFileName(mutation.UploadId ?? string.Empty).Split('.')[0];
    }

    private static PackageOperationResult SuccessPackageOperation()
        => new(true, "ok", RuntimeSessionApplied: true, RequiresAppRestart: false, [], []);
}
