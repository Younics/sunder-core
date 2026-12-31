using Avalonia;
using Microsoft.Extensions.DependencyInjection;
using Sunder.App.Composition;
using Sunder.App.Models;
using Sunder.App.Services;
using Sunder.Host.Contracts;
using Sunder.Runtime.Client;
using Xunit;

namespace Sunder.App.Tests;

public sealed class SunderAppCompositionTests
{
    [Fact]
    public void StartupServices_ValidateWithoutAnExistingShellSession()
    {
        // Validate the real registration graph before any session-owned objects
        // exist. Factory delegates stay lazy, so this touches no user state or Runtime.
        var services = SunderAppComposition.CreateServices(
            new Application(), new AppStartupOptions(), new AppPackageResourceAssemblyRegistry());

        Assert.Contains(services, service => service.ServiceType == typeof(AppProcessPolicyLifetime));
        Assert.DoesNotContain(services, service => service.ServiceType == typeof(AppProcessPolicySupervisor)
            || service.ServiceType == typeof(AppRuntimeProcessTransport));
        Assert.False(typeof(IDisposable).IsAssignableFrom(typeof(AppProcessPolicyLifetime)));
        Assert.False(typeof(IAsyncDisposable).IsAssignableFrom(typeof(AppProcessPolicyLifetime)));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true,
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DesktopStartupDrainsBeforeDisposingServicesEvenIfFrameworkInitializationFails(bool attach, bool claim)
    {
        var options = new AppStartupOptions { RuntimeUrl = new("http://127.0.0.1:6100/") };
        var started = new TaskCompletionSource<ServiceProvider>(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource<AppStartupOptions>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var preparation = new DesktopPreparation(options, async (services, _, token) =>
        {
            started.SetResult(services);
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { drained.SetResult(services.GetRequiredService<AppStartupOptions>()); }
            return null;
        });
        var provider = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<Application>());
        var app = new App(preparation);
        if (attach)
        {
            Assert.Same(provider, preparation.Attach(app));
            Assert.Same(app, provider.GetRequiredService<Application>());
            Assert.Same(preparation.Windows, app.DesktopWindows);
            Assert.Same(preparation.Resources, provider.GetRequiredService<AppPackageResourceAssemblyRegistry>());
        }
        if (claim)
        {
            using var tasks = new OwnedTaskObserver("startup");
            preparation.Claim(tasks);
            Assert.Throws<InvalidOperationException>(() => preparation.Claim(tasks));
            await tasks.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(preparation.Opening.IsCompletedSuccessfully);
            preparation.Dispose();
            Assert.Same(options, provider.GetRequiredService<AppStartupOptions>());
            await app.DesktopWindows.DisposeAsync();
            await provider.DisposeAsync();
        }
        else preparation.Dispose();
        Assert.True(preparation.Opening.IsCompletedSuccessfully);
        Assert.Same(options, await drained.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Throws<ObjectDisposedException>(() => provider.GetRequiredService<AppStartupOptions>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EarlyDesktopRequestsAreBoundedAndExpireWithTheIssuingBrowser(bool retired)
    {
        var url = new Uri("http://127.0.0.1:6100/");
        var connection = new RuntimeConnectionInfo(url, "test");
        var owner = new RuntimeConnectionState(url, _ => connection).BindLocalOperation(url)!;
        using var lifetime = new CancellationTokenSource();
        await using var windows = new DesktopBrowserWindows();
        var received = new List<HostDesktopWindow>();
        windows.RequestPanel(owner, HostDesktopWindow.Packages, lifetime.Token);
        windows.RequestPanel(owner, HostDesktopWindow.Devices, lifetime.Token);
        if (retired) lifetime.Cancel();
        windows.BindPanels((source, panel, token) =>
        {
            Assert.Same(owner, source);
            Assert.Equal(lifetime.Token, token);
            received.Add(panel);
        });
        if (retired) Assert.Empty(received);
        else Assert.Equal(HostDesktopWindow.Packages, Assert.Single(received));
        await windows.DisposeAsync();
        windows.RequestPanel(owner, HostDesktopWindow.RemoteAccess, lifetime.Token);
        Assert.DoesNotContain(HostDesktopWindow.RemoteAccess, received);
    }
}
