using Avalonia.Controls;
using System.Runtime.ExceptionServices;
using System.Runtime.Loader;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sunder.App.Bridge;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Notifications;
using Sunder.Sdk.Rpc;

namespace Sunder.Sdk.Avalonia.Hosting;

/// <summary>SDK-owned composition used by the generated managed App entry point.</summary>
public static class AppPackageRuntime
{
    internal static Control AttachViewCallbacks(Control view)
    {
        if (AppViewCallbacksV1.Get(view) is null) AppViewCallbacksV1.Attach(view, new ViewCallbacks(view));
        return view;
    }

    /// <summary>Creates package-local adapters and a service provider over App V1 authority.</summary>
    public static async ValueTask<IAppPackageActivationV1> CreateAsync(ISunderAppPackageModule module, IAppPackageHostV1 host, IAppContributionSinkV1 contributions)
    {
        using var resolution = AssemblyLoadContext.EnterContextualReflection(module.GetType().Assembly);
        var channel = new AppChannel(host);
        var context = new AppContextAdapter(host, channel);
        var services = new ServiceCollection();
        module.ConfigureAppServices(services, context);
        // Package composition cannot replace activation-owned capabilities.
        var reserved = new[] { typeof(IPackageContext), typeof(IPackageCallbackClient), typeof(ILoggerFactory), typeof(ILogger<>),
            typeof(ISunderRpcClient), typeof(IPackageShellViewService), typeof(IPackageSettingsNavigationService),
            typeof(IPackageDevelopmentService), typeof(IPackageLogNavigationService), typeof(IPackageAppStateUpdates),
            typeof(IPackageWorkerExecutionObservations), typeof(IBackgroundTaskQueue), typeof(IPackageNotificationService),
            typeof(IPackageNativeBrowser), typeof(IPackageSystemPermissions) };
        if (services.FirstOrDefault(service => reserved.Contains(service.ServiceType)
                || service.ServiceType.IsConstructedGenericType && reserved.Contains(service.ServiceType.GetGenericTypeDefinition())) is { } replacement)
            throw new InvalidOperationException($"Package composition cannot replace App-owned capability '{replacement.ServiceType.FullName}'.");
        services.AddSingleton<IPackageContext>(context);
        services.AddSingleton(context.Callbacks);
        services.AddSingleton(context.Logging.LoggerFactory);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton<ISunderRpcClient>(new AppRpcClient(channel));
        services.AddSingleton<IPackageShellViewService>(new AppShellAdapter(channel));
        services.AddSingleton<IPackageSettingsNavigationService>(new AppSettingsNavigationAdapter(channel));
        services.AddSingleton<IPackageDevelopmentService>(new AppDevelopmentAdapter(channel));
        services.AddSingleton<IPackageLogNavigationService>(new AppLogNavigationAdapter(channel));
        services.AddSingleton<IPackageAppStateUpdates>(new AppStateUpdatesAdapter(host));
        services.AddSingleton<IPackageWorkerExecutionObservations>(new AppWorkerObservationsAdapter(channel));
        services.AddSingleton<IBackgroundTaskQueue>(_ => new AppBackgroundTasksAdapter(host, channel));
        services.AddSingleton<IPackageNotificationService>(new AppNotificationsAdapter(channel));
        services.AddSingleton<IPackageSystemPermissions>(new AppSystemPermissionsAdapter(channel));
        // Earlier V1 bridges lack the optional tab interfaces. Keep references
        // to those types out of the JIT path for ordinary packages on older Apps.
        if (typeof(IAppPackageHostV1).Assembly.GetType("Sunder.App.Bridge.IAppNativeBrowserV1") is not null)
            AddNativeBrowser(services, host);
        var provider = services.BuildServiceProvider();
        var registry = new Contributions(provider, contributions, channel);
        try
        {
            module.RegisterAppContributions(registry, provider);
            return new Activation(module, provider, registry);
        }
        catch
        {
            await registry.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void AddNativeBrowser(IServiceCollection services, IAppPackageHostV1 host)
    {
        if (host is IAppNativeBrowserV1 { IsAvailable: true } browser)
            services.AddSingleton<IPackageNativeBrowser>(new NativeBrowserAdapter(browser));
    }

    private sealed class Activation(ISunderAppPackageModule module, ServiceProvider provider, Contributions registry) : IAppPackageActivationV1
    {
        public void Start(CancellationToken token)
        {
            using var resolution = AssemblyLoadContext.EnterContextualReflection(module.GetType().Assembly);
            module.StartAppServices(provider, token);
        }
        public async ValueTask DisposeAsync()
        {
            using var resolution = AssemblyLoadContext.EnterContextualReflection(module.GetType().Assembly);
            await registry.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class Contributions(ServiceProvider services, IAppContributionSinkV1 sink, AppChannel channel)
        : IAvaloniaPackageContributionRegistry, IAsyncDisposable
    {
        private readonly List<Task> _rollbacks = [];
        private bool? _supportsLifetime;

        public void RegisterPackageView<TView>(PackageViewRegistration registration) where TView : Control
            => sink.RegisterView(new(registration.Id, registration.Name, registration.IconAssetPath,
                (int)registration.DefaultPlacement, registration.ShowInHotbarByDefault), Create<TView>);
        public void RegisterSettingsView<TView>() where TView : Control => sink.RegisterSettingsView(Create<TView>);
        private Control Create<TView>() where TView : Control
        {
            using var resolution = AssemblyLoadContext.EnterContextualReflection(typeof(TView).Assembly);
            if (services.GetService<AppViewFactory<TView>>() is { } factory && (_supportsLifetime ??= SupportsLifetime()))
            {
                var lifetime = new AppViewLifetime();
                try
                {
                    var created = lifetime.View = factory.Create(services, lifetime);
                    if (lifetime.Model is { } model) created.DataContext = model;
                    AppViewCallbacksV1.Attach(created, new OwnedViewCallbacks(created, lifetime));
                    return created;
                }
                catch
                {
                    // A synchronous V1 factory cannot await. Begin rollback here
                    // on the UI thread and join it before releasing any services.
                    var rollback = lifetime.DisposeAsync();
                    if (!rollback.IsCompletedSuccessfully) _rollbacks.Add(rollback.AsTask());
                    throw;
                }
            }
            var view = services.GetService<TView>() ?? ActivatorUtilities.CreateInstance<TView>(services);
            return AttachViewCallbacks(view);
        }

        private bool SupportsLifetime()
        {
            try { return channel.Get<bool>("views.owned-lifetime.v1"); }
            catch (NotSupportedException) { return false; } // Older V1 App owns legacy cleanup.
        }

        public async ValueTask DisposeAsync()
        {
            // Rollbacks already started on the dispatcher. Preserve every failure
            // so a later provider error cannot mask a fatal view or model fault.
            List<Exception>? failures = null;
            foreach (var rollback in _rollbacks)
            {
                try { await rollback.ConfigureAwait(false); }
                catch (Exception error) { (failures ??= []).Add(error); }
            }
            try { await services.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) when (failures is not null) { failures.Add(error); }

            if (failures is [var single]) ExceptionDispatchInfo.Capture(single).Throw();
            if (failures is not null) throw new AggregateException(failures);
        }
    }

    private sealed class OwnedViewCallbacks(Control view, AppViewLifetime lifetime) : ViewCallbacks(view), IAsyncDisposable
    {
        public ValueTask DisposeAsync() => lifetime.DisposeAsync();
    }

    private class ViewCallbacks(Control view) : IAppViewCallbacksV1
    {
        private T? Target<T>() where T : class => view as T ?? view.DataContext as T;
        private static PackageViewNavigationContext Context(string id, IReadOnlyDictionary<string, string?> parameters) => new(id, parameters);
        public async ValueTask WarmupAsync(CancellationToken token)
        {
            using var resolution = AssemblyLoadContext.EnterContextualReflection(view.GetType().Assembly);
            if (Target<IPackageViewWarmupTarget>() is { } target) await target.WarmupAsync(token);
        }
        public async ValueTask NavigateAsync(string id, IReadOnlyDictionary<string, string?> parameters, CancellationToken token)
        {
            using var resolution = AssemblyLoadContext.EnterContextualReflection(view.GetType().Assembly);
            if (Target<IPackageViewNavigationTarget>() is { } target) await target.OnNavigatedToAsync(Context(id, parameters), token);
        }
        public bool SupportsPreparation => Target<IPackageViewNavigationPreparationTarget>() is not null;
        public async ValueTask<bool> PrepareAsync(string id, IReadOnlyDictionary<string, string?> parameters, CancellationToken token)
        {
            using var resolution = AssemblyLoadContext.EnterContextualReflection(view.GetType().Assembly);
            return Target<IPackageViewNavigationPreparationTarget>() is { } target && await target.PrepareNavigationAsync(Context(id, parameters), token);
        }
        public async ValueTask PresentedAsync(string id, IReadOnlyDictionary<string, string?> parameters, CancellationToken token)
        {
            using var resolution = AssemblyLoadContext.EnterContextualReflection(view.GetType().Assembly);
            if (Target<IPackageViewNavigationPreparationTarget>() is { } target) await target.OnNavigationPresentedAsync(Context(id, parameters), token);
        }
    }
}
