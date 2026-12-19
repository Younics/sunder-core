using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Notifications;
using Sunder.Sdk.Rpc;

namespace Sunder.App.Services;

internal sealed class AppPackageServiceProviderFactory(
    IPackageShellViewService? shellViewService,
    IPackageSettingsNavigationService? settingsNavigationService,
    NotificationCenterService? notificationCenter,
    BackgroundTaskQueueService backgroundTaskQueue,
    AppPackageGenerationPublication publication,
    Guid ownerId,
    IAppPackageDevelopmentBackend? developerServices = null,
    IAppWebViewFactory? webViewFactory = null,
    IUiDispatcher? uiDispatcher = null)
{
    internal AppPackageGenerationPublication Publication => publication;

    public ServiceProvider Create(
        ActivePackageDescriptor package,
        AppPackageContext packageContext,
        ISunderRpcClient rpcClient,
        bool useNativeBrowser = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton<AppPackageBridgeLifetime>();
        if (useNativeBrowser)
        {
            services.AddSingleton(_ => new AppNativeBrowserService(
                webViewFactory ?? new AppNativeWebViewFactory(uiDispatcher), uiDispatcher ?? AvaloniaUiDispatcher.Instance, publication));
        }
        services.AddSingleton<IPackageContext>(_ => packageContext);
        services.AddSingleton<IPackageCallbackClient>(packageContext.Callbacks);
        services.AddSingleton<ILoggerFactory>(packageContext.Logging.LoggerFactory);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton(rpcClient);
        services.AddSingleton<IPackageShellViewService>(shellViewService ?? DisabledPackageShellViewService.Instance);
        services.AddSingleton<IPackageSettingsNavigationService>(settingsNavigationService ?? NullPackageSettingsNavigationService.Instance);
        services.AddSingleton(_ => new AppPackageDevelopmentService(developerServices, publication, ownerId));
        services.AddSingleton<IPackageDevelopmentService>(provider => provider.GetRequiredService<AppPackageDevelopmentService>());
        services.AddSingleton<IPackageLogNavigationService>(provider => provider.GetRequiredService<AppPackageDevelopmentService>());
        services.AddSingleton<IPackageAppStateUpdates>(new AppPackageStateUpdates(publication));
        services.AddSingleton<IPackageWorkerExecutionObservations>(new AppPackageWorkerExecutionObservations(rpcClient, publication));
        services.AddSingleton<IBackgroundTaskQueue>(_ =>
        {
            var packageBackgroundTaskQueue = new AppPackageBackgroundTaskQueue(
                new PackageScopedBackgroundTaskQueue(
                    package.PackageId,
                    package.DisplayName,
                    backgroundTaskQueue,
                    ownerId),
                publication);
            packageBackgroundTaskQueue.Start();
            return packageBackgroundTaskQueue;
        });
        services.AddSingleton<IPackageNotificationService>(notificationCenter is null
            ? NullPackageNotificationService.Instance
            : new AppPackageNotificationService(notificationCenter, package.PackageId, package.DisplayName, publication));
        var provider = services.BuildServiceProvider();
        _ = provider.GetRequiredService<IPackageContext>();
        // Register disposal before the package bridge lifetime, so the package
        // can settle its own commands before the native session owner retires.
        if (useNativeBrowser) _ = provider.GetRequiredService<AppNativeBrowserService>();
        return provider;
    }
}
