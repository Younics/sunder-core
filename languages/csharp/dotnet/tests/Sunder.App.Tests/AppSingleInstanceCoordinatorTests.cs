using Sunder.App.Services;
using Xunit;

namespace Sunder.App.Tests;

public sealed class AppSingleInstanceCoordinatorTests
{
    [Fact]
    public void ExplicitAppProfilesHaveSeparateNormalizedLaunchScopesWithoutChangingDefaultScope()
    {
        var normal = AppSingleInstanceCoordinator.BuildCurrentUserScope(null);
        Assert.Equal(string.Join('\n', Environment.UserName,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, OperatingSystem.IsLinux()
                ? Environment.SpecialFolderOption.DoNotVerify : Environment.SpecialFolderOption.None)), normal);
        Assert.Equal(normal, AppSingleInstanceCoordinator.BuildCurrentUserScope(" "));
        Assert.Equal(normal, AppSingleInstanceCoordinator.BuildCurrentUserScope(AppLocalState.ResolveRootPath(null)));
        var first = Path.Combine(Path.GetTempPath(), "sunder-profile-one");
        var second = Path.Combine(Path.GetTempPath(), "sunder-profile-two");
        var scope = AppSingleInstanceCoordinator.BuildCurrentUserScope(first);
        Assert.NotEqual(normal, scope);
        Assert.NotEqual(scope, AppSingleInstanceCoordinator.BuildCurrentUserScope(second));
        Assert.Equal(scope, AppSingleInstanceCoordinator.BuildCurrentUserScope(first + Path.DirectorySeparatorChar));
        Assert.Equal(scope, AppSingleInstanceCoordinator.BuildCurrentUserScope(Path.Combine(first, ".")));
        if (OperatingSystem.IsWindows())
            Assert.Equal(scope, AppSingleInstanceCoordinator.BuildCurrentUserScope(first.ToUpperInvariant()));
    }

    [Fact]
    public async Task EarlyProtocolActivation_ReachesTheShellWhenItIsReady()
    {
        using var primary = AppSingleInstanceCoordinator.Create($"Sunder.App.Tests.{Guid.NewGuid():N}");
        var request = AppLaunchRequestParser.Parse("sunder://packages/demo/install?version=1.0.0&registry=https://hub.example/");
        primary.DispatchLaunchRequest(request);
        var received = new TaskCompletionSource<AppLaunchRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        primary.SetLaunchRequestHandler((pending, _) =>
        {
            received.SetResult(pending);
            return Task.CompletedTask;
        });
        Assert.Equal(request, await received.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryForwardLaunchArgumentsAsync_WhenPrimaryIsListening_ForwardsParsedRequest(bool longTemp)
    {
        var scope = $"Sunder.App.Tests.{Guid.NewGuid():N}";
        // The first path fits in characters but exceeds the Unix socket byte limit.
        // Avoid changing the test process's temporary directory or pipe defaults.
        var directory = longTemp ? "/tmp/" + new string('界', 24) : null;
        using var primary = AppSingleInstanceCoordinator.Create(scope, directory);
        Assert.True(primary.IsPrimary);
        if (longTemp)
        {
            Assert.Matches(OperatingSystem.IsWindows()
                ? "^sunder-app-[0-9a-f]{24}$"
                : "^/tmp/CoreFxPipe_sunder-app-[0-9a-f]{24}$", primary.PipeName);
            using var other = AppSingleInstanceCoordinator.Create(scope + ".other", directory);
            Assert.True(other.IsPrimary);
            Assert.NotEqual(primary.PipeName, other.PipeName);
            using var otherDirectory = AppSingleInstanceCoordinator.Create(scope, "/tmp/" + new string('x', 160));
            if (OperatingSystem.IsWindows())
                Assert.Equal(primary.PipeName, otherDirectory.PipeName);
            else
                Assert.NotEqual(primary.PipeName, otherDirectory.PipeName);
        }

        var received = new TaskCompletionSource<AppLaunchRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        primary.SetLaunchRequestHandler((request, _) =>
        {
            received.TrySetResult(request);
            return Task.CompletedTask;
        });
        primary.StartListening();

        using var secondary = AppSingleInstanceCoordinator.Create(scope, longTemp ? directory + "/" : null);
        Assert.False(secondary.IsPrimary);
        Assert.Equal(primary.PipeName, secondary.PipeName);

        var forwarded = await secondary.TryForwardLaunchArgumentsAsync(
            ["sunder://stacks/sunder.stack.demo"],
            TimeSpan.FromSeconds(5));

        Assert.True(forwarded);
        var request = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(AppLaunchRequestKind.StackDetails, request.Kind);
        Assert.Equal("sunder.stack.demo", request.StackId);

        // A secondary still finishing its handoff must not prevent a restart.
        await Task.Run(primary.Dispose);
        if (!OperatingSystem.IsWindows()) Assert.False(File.Exists(primary.PipeName));
        using var restarted = AppSingleInstanceCoordinator.Create(scope, directory);
        Assert.True(restarted.IsPrimary);
        Assert.Equal(primary.PipeName, restarted.PipeName);
    }

    [Fact]
    public void ShortTemporaryDirectoryKeepsTheExistingProfilePipeLocation()
    {
        using var coordinator = AppSingleInstanceCoordinator.Create($"Sunder.App.Tests.{Guid.NewGuid():N}", "/tmp/short-profile/");
        Assert.Matches(OperatingSystem.IsWindows()
            ? "^sunder-app-[0-9a-f]{24}$"
            : "^/tmp/short-profile/CoreFxPipe_sunder-app-[0-9a-f]{24}$", coordinator.PipeName);
    }

    [UnixFact]
    public void TemporaryDirectoryAliasesShareTheFallbackForTheSamePrimary()
    {
        using var temp = Sunder.Core.TestSupport.TemporaryDirectoryScope.Create("sunder-launch");
        var scope = $"Sunder.App.Tests.{Guid.NewGuid():N}";
        var physical = Directory.CreateDirectory(Path.Combine(temp.RootPath, new string('a', 120)));
        var alias = Directory.CreateSymbolicLink(Path.Combine(temp.RootPath, "alias"), physical.FullName);
        using var primary = AppSingleInstanceCoordinator.Create(scope, physical.FullName);
        using var secondary = AppSingleInstanceCoordinator.Create(scope, alias.FullName);
        Assert.True(primary.IsPrimary);
        Assert.False(secondary.IsPrimary);
        Assert.Equal(primary.PipeName, secondary.PipeName);
    }

    [Fact]
    public async Task TryForwardLaunchArgumentsAsync_RejectsOversizedPayloadBeforeConnecting()
    {
        var scope = $"Sunder.App.Tests.{Guid.NewGuid():N}";
        using var primary = AppSingleInstanceCoordinator.Create(scope);
        using var secondary = AppSingleInstanceCoordinator.Create(scope);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            secondary.TryForwardLaunchArgumentsAsync([new string('x', AppSingleInstanceCoordinator.MaxLaunchPayloadCharacters)]));

        Assert.Contains("payload limit", exception.Message, StringComparison.OrdinalIgnoreCase);
    }
}
