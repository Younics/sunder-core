using Sunder.App.Models;
using Sunder.App.Services;
using Sunder.App.ViewModels;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Abstractions;
using static Sunder.App.Tests.TestSupport.AsyncAssert;
using Xunit;

namespace Sunder.App.Tests;

[Collection(HeadlessAppCollection.Name)]
public sealed class RuntimeStatusViewModelTests
{
    [Fact]
    public async Task HostNeutralConstructionDoesNotReadAThemeOwnedByAnotherThread()
    {
        await HeadlessAppCollection.Session.Dispatch(async () =>
        {
            var application = Assert.IsType<HeadlessTestApplication>(Avalonia.Application.Current);
            await Task.Run(() =>
            {
                Assert.Same(application, Avalonia.Application.Current);
                Assert.False(application.CheckAccess());
                var viewModel = CreateViewModel(new FakeRuntimeApiClientFactory());
                Assert.Null(viewModel.RuntimeStatusBrush);
            });
            return true;
        }, default);
        Assert.Null(Avalonia.Application.Current);
    }

    [Fact]
    public async Task ApplyRuntimeAddressAsync_WhenAddressIsInvalid_DoesNotUseRuntimeApiClient()
    {
        var runtimeApiClientFactory = new FakeRuntimeApiClientFactory();
        var persistedRuntimeUrls = new List<Uri>();
        var viewModel = CreateViewModel(
            runtimeApiClientFactory,
            initialSystemStatus: new SystemStatusResponse("Runtime", "1.0.0", true, DateTimeOffset.UtcNow),
            persistPreferredRuntimeUrl: persistedRuntimeUrls.Add);

        viewModel.RuntimeAddressText = "not a url";

        await viewModel.ApplyRuntimeAddressAsync();

        Assert.Equal(0, runtimeApiClientFactory.CreateCount);
        Assert.Empty(persistedRuntimeUrls);
        Assert.False(viewModel.IsRuntimeBusy);
        Assert.True(viewModel.IsRuntimeRunning);
        Assert.Equal("Runtime address invalid", viewModel.SystemStatusText);
        Assert.Contains("not a url", viewModel.RuntimeLastError);
        viewModel.RuntimeAddressText = "https://companion.invalid/example#pair-v1.private";
        await viewModel.ApplyRuntimeAddressAsync();
        Assert.Equal(viewModel.ConnectedRuntimeAddress, viewModel.RuntimeAddressText);
        Assert.DoesNotContain("private", viewModel.RuntimeLastError);
        Assert.Equal(0, runtimeApiClientFactory.CreateCount);
        Assert.Empty(persistedRuntimeUrls);
    }

    [Fact]
    public async Task PassiveObservationCoalescesOnlyWhileTheSameRuntimeHasCurrentProof()
    {
        var factory = new FakeRuntimeApiClientFactory(new FakeRuntimeApiClient
        {
            GetSystemStatus = _ => Task.FromResult<SystemStatusResponse?>(new("Runtime", "1.2.3", true, DateTimeOffset.UtcNow)),
        });
        var connection = new RuntimeConnectionState(AppStartupOptions.DefaultRuntimeUrl, _ => null);
        using var manager = new RuntimeAvailabilityManager(new(), connection, tryGetHostStatusAsync: (_, _) => Task.FromResult<Sunder.Host.Contracts.HostRuntimeStatus?>(null));
        var status = new RuntimeStatusViewModel(connection, factory, manager, "", null, [], _ => { });
        for (var i = 0; i < 5; i++) await status.ObserveConnectionAsync(false, default, 1);
        Assert.Equal(1, factory.CreateCount);
        await status.ObserveConnectionAsync(false, default, 1);
        Assert.Equal(2, factory.CreateCount);
        await status.ObserveConnectionAsync(false, default, 2);
        Assert.Equal(3, factory.CreateCount);
        await status.RefreshRuntimeAsync();
        Assert.Equal(4, factory.CreateCount);
        await status.ObserveConnectionAsync(true, default, 2);
        Assert.Equal(5, factory.CreateCount);
        Assert.False(status.IsRuntimeReady);
        await status.ObserveConnectionAsync(false, default);
        await status.ObserveConnectionAsync(false, default);
        Assert.Equal(7, factory.CreateCount);
    }

    [Fact]
    public async Task ReconnectOnlyChecksTheObservedSessionAndWaitsForPolicyReadmission()
    {
        var address = AppStartupOptions.DefaultRuntimeUrl;
        var state = new RuntimeConnectionState(address, _ => null);
        using var manager = new RuntimeAvailabilityManager(new(), state,
            tryGetHostStatusAsync: (_, _) => Task.FromResult<Sunder.Host.Contracts.HostRuntimeStatus?>(null));
        var status = new SystemStatusResponse("Host", "1.2.3", true, DateTimeOffset.UtcNow);
        var reply = new TaskCompletionSource<SystemStatusResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new FakeRuntimeApiClientFactory(new FakeRuntimeApiClient { GetSystemStatus = _ => reply.Task });
        var model = new RuntimeStatusViewModel(state, factory, manager, "", status, [],
            _ => Assert.Fail("Unexpected address change."), (_, _) => throw new InvalidOperationException("Unexpected start."));
        reply.SetResult(status);
        for (var i = 0; i < 3; i++) await model.ObserveConnectionAsync(true, default);
        Assert.True(model.CanReconnect);
        Assert.False(model.IsRuntimeReady);
        model.RuntimeAddressText = "https://another.example/";
        reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var manual = model.ReconnectAsync(default);
        Assert.Equal("Reconnecting…", model.SystemStatusText);
        Assert.False(model.CanReconnect);
        await model.ReconnectAsync(default);
        Assert.Equal(4, factory.CreateCount);
        reply.SetResult(status);
        await manual;
        Assert.False(model.IsRuntimeReady);
        Assert.Equal(address, state.RuntimeUrl);
        Assert.Equal("https://another.example/", model.RuntimeAddressText);
        await model.ObserveConnectionAsync(false, default, 2);
        Assert.True(model.IsRuntimeReady);
        Assert.False(model.CanReconnect);
        await model.ReconnectAsync(default);
        Assert.Equal(5, factory.CreateCount);
    }

    [Fact]
    public async Task DiscoveryFailureAndInterruptedRetryLeaveTheSameHostRetryable()
    {
        var state = new RuntimeConnectionState(AppStartupOptions.DefaultRuntimeUrl, _ => null);
        var discovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = false;
        using var manager = new RuntimeAvailabilityManager(new(), state, tryGetHostStatusAsync: async (_, token) =>
        {
            if (ready) return null;
            if (!token.CanBeCanceled) throw new IOException("private diagnostics");
            discovery.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return null;
        });
        var status = new SystemStatusResponse("Host", "1.2.3", true, DateTimeOffset.UtcNow);
        var factory = new FakeRuntimeApiClientFactory(new FakeRuntimeApiClient
        {
            GetSystemStatus = _ => Task.FromResult<SystemStatusResponse?>(status),
        });
        var model = new RuntimeStatusViewModel(state, factory, manager, "", status, [], _ => Assert.Fail());
        for (var i = 0; i < 3; i++) await model.ObserveConnectionAsync(false, default);
        Assert.True(model.CanReconnect);
        Assert.DoesNotContain("private", model.RuntimeLastError);
        using var stop = new CancellationTokenSource();
        var retry = model.ReconnectAsync(stop.Token);
        await discovery.Task.WaitAsync(TimeSpan.FromSeconds(2));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retry);
        Assert.False(model.IsRuntimeBusy);
        Assert.True(model.CanReconnect);
        Assert.Equal(0, factory.CreateCount);
        ready = true;
        await model.ReconnectAsync(default);
        Assert.True(model.IsRuntimeReady);
        Assert.False(model.CanReconnect);
    }

    [Fact]
    public async Task PassiveObservationCannotMakeAnotherHostReadyOrReuseItsGeneration()
    {
        var first = AppStartupOptions.DefaultRuntimeUrl;
        var state = new RuntimeConnectionState(first, _ => null);
        using var manager = new RuntimeAvailabilityManager(new(), state,
            tryGetHostStatusAsync: (_, _) => Task.FromResult<Sunder.Host.Contracts.HostRuntimeStatus?>(null));
        var pending = new TaskCompletionSource<SystemStatusResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new FakeRuntimeApiClientFactory(new FakeRuntimeApiClient
        {
            GetSystemStatus = _ => pending.Task,
        });
        var persisted = new List<Uri>();
        var status = new RuntimeStatusViewModel(state, factory, manager, "",
            new("Original", "0.9.0", true, DateTimeOffset.UtcNow), [], persisted.Add);

        var observation = status.ObserveConnectionAsync(false, default, 1);
        Assert.Equal(1, factory.CreateCount);
        var refresh = status.RefreshRuntimeAsync();
        var apply = status.ApplyRuntimeAddressAsync();
        var second = new Uri("http://localhost:6000/");
        state.RuntimeUrl = second;
        pending.SetResult(new("Previous", "1.0.0", true, DateTimeOffset.UtcNow));
        await Task.WhenAll(observation, refresh, apply);
        Assert.Equal(second, state.RuntimeUrl);
        Assert.Empty(persisted);
        Assert.Equal(1, factory.CreateCount);
        Assert.False(status.IsRuntimeReady);
        Assert.NotEqual("Previous", status.RuntimeName);

        await status.ObserveConnectionAsync(false, default, 1);
        Assert.Equal(2, factory.CreateCount);
        state.RuntimeUrl = first;
        await status.ObserveConnectionAsync(false, default, 1);
        Assert.Equal(3, factory.CreateCount);
    }

    [Fact]
    public void CompanionOwnerIsAvailableOnlyForTheObservedOnlineLocalHostEvenWithRuntimeStopped()
    {
        var first = AppStartupOptions.DefaultRuntimeUrl;
        var state = new RuntimeConnectionState(first, url => new(url, "test-owner"));
        using var manager = new RuntimeAvailabilityManager(new(), state);
        var status = new RuntimeStatusViewModel(state, new FakeRuntimeApiClientFactory(), manager, "", null, [], _ => { });
        Assert.False(status.ShowRemoteAccessButton);
        status.IsHostOnline = true;
        Assert.True(status.ShowRemoteAccessButton);
        var bound = Assert.IsType<RuntimeConnectionState.LocalHostOperation>(status.BindCompanionOwner());
        status.IsRuntimeBusy = true;
        Assert.Null(status.BindCompanionOwner());
        status.IsRuntimeBusy = false;
        state.RuntimeUrl = new Uri("https://remote.example/office/");
        Assert.False(status.ShowRemoteAccessButton);
        Assert.Null(status.BindCompanionOwner());
        state.RuntimeUrl = first;
        Assert.False(status.ShowRemoteAccessButton);
        Assert.Null(status.BindCompanionOwner());
        Assert.Throws<InvalidOperationException>(bound.EnsureCurrent);
    }

    [Fact]
    public async Task SwitchingAwayAndBackDiscardsBothThePendingStartAndQueuedCommands()
    {
        var first = AppStartupOptions.DefaultRuntimeUrl;
        var state = new RuntimeConnectionState(first, _ => null);
        using var manager = new RuntimeAvailabilityManager(new(), state);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        var factory = new FakeRuntimeApiClientFactory();
        var status = new RuntimeStatusViewModel(state, factory, manager, "", null, [], _ => { }, (_, _) =>
        {
            starts++;
            return pending.Task;
        });

        var start = status.StartRuntimeAsync();
        var queued = status.StartRuntimeAsync();
        state.RuntimeUrl = new Uri("https://remote.example/office/");
        state.RuntimeUrl = first;
        pending.SetException(new InvalidOperationException("Earlier Host failed"));
        await Task.WhenAll(start, queued);

        Assert.Equal(1, starts);
        Assert.Equal(0, factory.CreateCount);
        Assert.False(status.IsRuntimeBusy);
        Assert.Empty(status.RuntimeLastError);
        Assert.True(status.ShowStartHostButton);
    }

    [Fact]
    public async Task RefreshRuntimeAsync_WhenStatusSucceeds_SetsReadyState()
    {
        var runtimeApiClient = new FakeRuntimeApiClient
        {
            GetSystemStatus = _ => Task.FromResult<SystemStatusResponse?>(
                new SystemStatusResponse("Runtime", "1.2.3", true, DateTimeOffset.UtcNow)),
        };
        var viewModel = CreateViewModel(new FakeRuntimeApiClientFactory(runtimeApiClient));

        await viewModel.RefreshRuntimeAsync();

        Assert.True(viewModel.IsRuntimeRunning);
        Assert.True(viewModel.IsRuntimeReady);
        Assert.False(viewModel.IsRuntimeBusy);
        Assert.Equal("Runtime", viewModel.RuntimeName);
        Assert.Equal("1.2.3", viewModel.RuntimeVersion);
        Assert.Equal("Runtime ready", viewModel.RuntimeStatusText);
        Assert.Equal("Runtime ready", viewModel.SystemStatusText);
        Assert.Equal(string.Empty, viewModel.RuntimeLastError);
        Assert.True(runtimeApiClient.IsDisposed);
    }

    [Fact]
    public async Task RefreshRuntimeAsync_WhenStatusAndHealthFail_ClearsBusyStateAndReportsStatusError()
    {
        var runtimeApiClient = new FakeRuntimeApiClient
        {
            GetSystemStatus = _ => Task.FromException<SystemStatusResponse?>(new InvalidOperationException("status failed")),
            IsRuntimeHealthy = _ => Task.FromException<bool>(new InvalidOperationException("health failed")),
        };
        var viewModel = CreateViewModel(new FakeRuntimeApiClientFactory(runtimeApiClient));

        await viewModel.RefreshRuntimeAsync();

        Assert.False(viewModel.IsRuntimeBusy);
        Assert.False(viewModel.IsRuntimeRunning);
        Assert.False(viewModel.IsRuntimeReady);
        Assert.Equal("Runtime unavailable", viewModel.RuntimeStatusText);
        Assert.Equal("Runtime unavailable", viewModel.SystemStatusText);
        Assert.Equal("status failed", viewModel.RuntimeLastError);
        Assert.True(runtimeApiClient.IsDisposed);
    }

    [Fact]
    public async Task RefreshRuntimeAsync_WhenCalledConcurrently_SerializesRuntimeRequests()
    {
        var gatedStatus = new GatedRuntimeStatus();
        var runtimeApiClient = new FakeRuntimeApiClient
        {
            GetSystemStatus = gatedStatus.GetSystemStatusAsync,
        };
        var viewModel = CreateViewModel(new FakeRuntimeApiClientFactory(runtimeApiClient));

        var firstRefresh = viewModel.RefreshRuntimeAsync();
        await WaitForConditionAsync(() => gatedStatus.CallCount == 1);

        var secondRefresh = viewModel.RefreshRuntimeAsync();
        Assert.Equal(1, gatedStatus.CallCount);

        gatedStatus.ReleaseNext();
        await WaitForConditionAsync(() => gatedStatus.CallCount == 2);

        gatedStatus.ReleaseNext();
        await Task.WhenAll(firstRefresh, secondRefresh);
    }

    [Theory]
    [InlineData("start failed")]
    [InlineData("runtime.storage-activation-recovery-required: Package 'test.package' requires explicit storage recovery; backups were preserved.")]
    public async Task StartRuntimeAsync_WhenStartFails_ClearsBusyStateAndReportsError(string diagnostic)
    {
        var runtimeApiClientFactory = new FakeRuntimeApiClientFactory();
        var persistedRuntimeUrls = new List<Uri>();
        var viewModel = CreateViewModel(
            runtimeApiClientFactory,
            persistPreferredRuntimeUrl: persistedRuntimeUrls.Add,
            startRuntimeAsync: (_, _) => throw new InvalidOperationException(diagnostic));
        viewModel.RuntimeAddressText = "http://localhost:6000";

        await viewModel.StartRuntimeAsync();

        Assert.Equal(0, runtimeApiClientFactory.CreateCount);
        Assert.Single(persistedRuntimeUrls);
        Assert.Equal("http://localhost:6000/", persistedRuntimeUrls[0].AbsoluteUri);
        Assert.False(viewModel.IsRuntimeBusy);
        Assert.False(viewModel.IsRuntimeRunning);
        Assert.False(viewModel.IsRuntimeReady);
        Assert.Equal("Runtime unavailable", viewModel.RuntimeStatusText);
        Assert.Equal("Runtime unavailable", viewModel.SystemStatusText);
        Assert.Equal(diagnostic, viewModel.RuntimeLastError);
    }

    private static RuntimeStatusViewModel CreateViewModel(
        IRuntimeApiClientFactory runtimeApiClientFactory,
        SystemStatusResponse? initialSystemStatus = null,
        Action<Uri>? persistPreferredRuntimeUrl = null,
        Func<Uri, CancellationToken, Task>? startRuntimeAsync = null)
        => new(
            new RuntimeConnectionState(AppStartupOptions.DefaultRuntimeUrl),
            runtimeApiClientFactory,
            new RuntimeAvailabilityManager(new AppStartupOptions()),
            "System Ready",
            initialSystemStatus,
            startupErrors: [],
            persistPreferredRuntimeUrl ?? (_ => { }),
            startRuntimeAsync);

    private sealed class FakeRuntimeApiClientFactory : IRuntimeApiClientFactory
    {
        private readonly Func<FakeRuntimeApiClient> _createClient;

        public FakeRuntimeApiClientFactory()
            : this(() => new FakeRuntimeApiClient())
        {
        }

        public FakeRuntimeApiClientFactory(FakeRuntimeApiClient runtimeApiClient)
            : this(() => runtimeApiClient)
        {
        }

        private FakeRuntimeApiClientFactory(Func<FakeRuntimeApiClient> createClient)
        {
            _createClient = createClient;
        }

        public int CreateCount { get; private set; }

        public TClient CreateClient<TClient>() where TClient : class, IRuntimeClient
        {
            CreateCount++;
            return (TClient)(object)_createClient();
        }
    }

    private sealed class FakeRuntimeApiClient : IRuntimeConnectionClient
    {
        public Func<CancellationToken, Task<SystemStatusResponse?>> GetSystemStatus { get; init; }
            = _ => Task.FromResult<SystemStatusResponse?>(null);

        public Func<CancellationToken, Task<bool>> IsRuntimeHealthy { get; init; }
            = _ => Task.FromResult(false);

        public bool IsDisposed { get; private set; }

        public int ShutdownCount { get; private set; }

        public Task<SystemStatusResponse?> GetSystemStatusAsync(CancellationToken cancellationToken = default)
            => GetSystemStatus(cancellationToken);

        public Task<bool> IsRuntimeHealthyAsync(CancellationToken cancellationToken = default)
            => IsRuntimeHealthy(cancellationToken);

        public Task ShutdownAsync(CancellationToken cancellationToken = default)
        {
            ShutdownCount++;
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            IsDisposed = true;
        }
    }

    private sealed class GatedRuntimeStatus
    {
        private readonly object _gate = new();
        private readonly Queue<TaskCompletionSource> _releases = [];
        private int _callCount;

        public int CallCount
        {
            get
            {
                lock (_gate)
                {
                    return _callCount;
                }
            }
        }

        public async Task<SystemStatusResponse?> GetSystemStatusAsync(CancellationToken cancellationToken)
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                _callCount++;
                _releases.Enqueue(release);
            }

            await release.Task.WaitAsync(cancellationToken);
            return new SystemStatusResponse("Runtime", "1.0.0", true, DateTimeOffset.UtcNow);
        }

        public void ReleaseNext()
        {
            TaskCompletionSource release;
            lock (_gate)
            {
                release = _releases.Dequeue();
            }

            release.SetResult();
        }
    }
}
