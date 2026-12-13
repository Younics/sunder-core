using Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using Sunder.App.Bridge;
using Sunder.App.Services;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Avalonia;
using Sunder.Sdk.Avalonia.Hosting;
using Xunit;

namespace Sunder.App.Tests;

[Collection(HeadlessAppCollection.Name)]
public sealed class GeneratedViewLifetimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RetirementJoinsEvictedViewsAndRetainsTheirCleanupOutcome(bool fail)
        => RunAsync(async (module, registry, activation) =>
        {
            var thread = Environment.CurrentManagedThreadId;
            var view = Assert.IsType<View>(registry.GetOrCreateView("example.view", _ => false, Unexpected));
            var parent = new ContentControl { Content = view };
            view.DataContext = module.Dependency;
            view.Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
            view.Fail = fail;
            var eviction = registry.RemoveCachedViewAndDrainAsync("example.view");
            Assert.Null(parent.Content);
            Assert.False(eviction.IsCompleted);
            Assert.Empty(view.Model.Disposals);

            var replacement = Assert.IsType<View>(registry.GetOrCreateView("example.view", _ => false, Unexpected));
            Assert.NotSame(view.Model, replacement.Model);
            var retirement = Task.Run(() => registry.UnregisterPackageWithOutcomeAsync("example", default));
            await replacement.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(retirement.IsCompleted);
            view.Block.SetResult();
            Assert.True(await eviction);
            Assert.Equal(!fail, (await retirement).CleanupProven);
            Assert.Equal(!fail, (await registry.UnregisterPackageWithOutcomeAsync("example", default)).CleanupProven);
            Assert.Equal(0, module.Dependency.Disposals);
            await Task.Run(async () => await activation.DisposeAsync());
            Assert.Equal(1, module.Dependency.Disposals);
            foreach (var released in new[] { view, replacement })
            {
                Assert.Equal(thread, Assert.Single(released.Disposals));
                Assert.Equal(thread, Assert.Single(released.Model.Disposals));
            }
        });

    [Fact]
    public Task ViewWithoutDeclaredModelDoesNotOwnItsInjectedDataContext()
        => RunAsync(async (module, registry, activation) =>
        {
            var view = Assert.IsType<PanelView>(registry.GetOrCreateView("example.panel", _ => false, Unexpected));
            Assert.Same(module.Dependency, view.DataContext);
            var retirement = registry.UnregisterPackageWithOutcomeAsync("example", default);
            Assert.False(retirement.IsCompleted);
            view.Release.SetResult();
            Assert.True((await retirement).CleanupProven);
            Assert.Equal(0, module.Dependency.Disposals);
            await activation.DisposeAsync();
            Assert.Equal(1, view.Disposals);
            Assert.Equal(1, module.Dependency.Disposals);
        });

    [Fact]
    public Task RetirementStartedInsideDisposalWaitsForTheWholeRelease()
        => RunAsync(async (_, registry, _) =>
        {
            var view = Assert.IsType<View>(registry.GetOrCreateView("example.view", _ => false, Unexpected));
            Task<AppPackageViewUnregistrationResult>? retirement = null;
            view.OnRelease = () => retirement = registry.UnregisterPackageWithOutcomeAsync("example", default);
            view.Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
            view.Fail = true;
            var eviction = registry.RemoveCachedViewAndDrainAsync("example.view");
            Assert.NotNull(retirement);
            Assert.False(retirement.IsCompleted);
            view.Block.SetResult();
            Assert.False((await retirement).CleanupProven);
            Assert.True(await eviction);
            Assert.Single(view.Model.Disposals);
        });

    [Fact]
    public Task RetirementReleasesDisplacedAndUnpromotedSettingsExactlyOnce()
        => RunAsync(async (_, registry, _) =>
        {
            var original = Assert.IsType<View>(registry.GetOrCreateSettingsView("example", _ => false, Unexpected));
            var current = Candidate();
            Assert.True(current.Promote());
            var staged = Candidate();
            var result = await registry.UnregisterPackageWithOutcomeAsync("example", default);
            Assert.True(result.CleanupProven);
            Assert.False(staged.Promote());
            await current.DisposeAsync();
            await staged.DisposeAsync();
            foreach (var view in new[] { original, (View)current.View, (View)staged.View })
            {
                Assert.Single(view.Disposals);
                Assert.Single(view.Model.Disposals);
            }

            AppPackageSettingsViewCandidate Candidate() =>
                registry.GetSettingsViewForNavigation("example", true, _ => false, Unexpected)!.Candidate!;
        });

    [Fact]
    public Task FailedConstructionRollsBackTheModelBeforeDisposingServices()
        => RunAsync(async (module, registry, activation) =>
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            module.FailConstruction = release.Task;
            var error = Assert.Throws<InvalidOperationException>(() =>
                registry.GetOrCreateView("example.view", _ => false, (_, _, _) => false));
            Assert.Equal("Construction failed.", error.Message);
            var model = Assert.Single(module.Models);
            Assert.Equal(Environment.CurrentManagedThreadId, Assert.Single(model.Disposals));
            var cleanup = activation.DisposeAsync().AsTask();
            Assert.False(cleanup.IsCompleted);
            Assert.Equal(0, module.Dependency.Disposals);
            release.SetException(new IOException("Model rollback failed."));
            await Assert.ThrowsAsync<IOException>(() => cleanup);
            Assert.Single(model.Disposals);
            Assert.Equal(1, module.Dependency.Disposals);
        });

    [Fact]
    public Task ProviderFailureCannotHideAFatalFactoryRollback()
        => RunAsync(async (module, registry, activation) =>
        {
            var fatal = new OutOfMemoryException("Fatal model cleanup.");
            var rollback = new IOException("Another model failed.");
            var provider = new InvalidOperationException("Service cleanup failed.");
            module.Dependency.DisposalFailure = provider;
            foreach (var failure in new Exception[] { rollback, fatal })
            {
                module.FailConstruction = Task.FromException(failure);
                Assert.Throws<InvalidOperationException>(() =>
                    registry.GetOrCreateView("example.view", _ => false, (_, _, _) => false));
            }

            var error = await Assert.ThrowsAsync<AggregateException>(() => activation.DisposeAsync().AsTask());
            Assert.False(AppPackageUiFaultPolicy.IsRecoverable(error));
            var failures = error.Flatten().InnerExceptions;
            Assert.Contains(fatal, failures);
            Assert.Contains(rollback, failures);
            Assert.Contains(provider, failures);
            Assert.Equal(1, module.Dependency.Disposals);
        });

    private static Task RunAsync(Func<Module, AppPackageViewRegistry, IAppPackageActivationV1, Task> test)
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            await using var context = await AppPackageContext.CreateAsync("example", "1.0.0", AppContext.BaseDirectory, null, new(), default);
            await using var services = new ServiceCollection().BuildServiceProvider();
            await using var bridge = new AppPackageBridgeHost(services, context, UnavailableManagedAppRpcClient.Instance);
            var registry = new AppPackageViewRegistry();
            var module = new Module();
            var activation = await AppPackageRuntime.CreateAsync(module, bridge, new AppPackageContributionRegistry(registry, "example"));
            try { await test(module, registry, activation); }
            finally
            {
                if (module.Dependency.Disposals == 0) await activation.DisposeAsync();
            }
        });

    private static void Unexpected(string packageId, string message, Exception error) => throw new InvalidOperationException(message, error);

    private sealed class Module : ISunderAppPackageModule
    {
        public Dependency Dependency { get; } = new();
        public List<Model> Models { get; } = [];
        public Task? FailConstruction { get; set; }

        public void ConfigureAppServices(IServiceCollection services, IPackageContext context)
        {
            services.AddSingleton(_ => Dependency);
            GeneratedAppView.Register<PanelView>(services, provider => new PanelView { DataContext = provider.GetRequiredService<Dependency>() });
            GeneratedAppView.Register<View, Model>(services, provider =>
            {
                var model = new Model(provider.GetRequiredService<Dependency>(), FailConstruction);
                Models.Add(model);
                return model;
            }, (_, model) => FailConstruction is null ? new View(model) : throw new InvalidOperationException("Construction failed."));
        }

        public void RegisterAppContributions(ISunderAppContributionRegistry registry, IServiceProvider services)
        {
            registry.RegisterPackageView<View>("example.view");
            registry.RegisterPackageView<PanelView>("example.panel");
            registry.RegisterSettingsView<View>();
        }
    }

    private sealed class Dependency : IDisposable
    {
        public int Disposals { get; private set; }
        public Exception? DisposalFailure { get; set; }
        public void Dispose()
        {
            Disposals++;
            if (DisposalFailure is not null) throw DisposalFailure;
        }
    }

    private sealed class PanelView : Control, IAsyncDisposable
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Disposals { get; private set; }
        public async ValueTask DisposeAsync()
        {
            await Release.Task;
            Disposals++;
        }
    }

    private sealed class Model(Dependency dependency, Task? rollback) : IAsyncDisposable
    {
        public List<int> Disposals { get; } = [];
        public async ValueTask DisposeAsync()
        {
            Disposals.Add(Environment.CurrentManagedThreadId);
            if (rollback is not null) await rollback;
            Assert.Equal(0, dependency.Disposals);
        }
    }

    private sealed class View(Model model) : Control, IAsyncDisposable, IDisposable
    {
        public Model Model => model;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? Block { get; set; }
        public Action? OnRelease { get; set; }
        public bool Fail { get; set; }
        public List<int> Disposals { get; } = [];
        public void Dispose() => throw new InvalidOperationException("Use asynchronous cleanup.");
        public async ValueTask DisposeAsync()
        {
            Started.TrySetResult();
            OnRelease?.Invoke();
            if (Block is not null) await Block.Task;
            Disposals.Add(Environment.CurrentManagedThreadId);
            if (Fail) throw new IOException("View release failed.");
        }
    }
}
