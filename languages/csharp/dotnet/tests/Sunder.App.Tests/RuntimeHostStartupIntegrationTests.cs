using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sunder.App.Models;
using Sunder.App.Services;
using Sunder.App.Tests.TestSupport;
using Sunder.App.ViewModels;
using Sunder.App.Views;
using Sunder.App.Views.Controls;
using Sunder.Companions;
using Sunder.Core.TestSupport;
using Sunder.Host.Client;
using Sunder.Host.Contracts;
using Sunder.Runtime.Client;
using Sunder.Runtime.LocalState;
using Sunder.Sdk.Avalonia.Theming;
using Xunit;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;

namespace Sunder.App.Tests;

[Collection(HeadlessAppCollection.Name)]
public sealed class RuntimeHostStartupIntegrationTests
{
    [Fact]
    [Trait("Capability", "Process")]
    public Task DisconnectedFlyoutStartsHostAndPreservesStoppedRuntime() => HeadlessAppCollection.DispatchAsync(async () =>
    {
        using var root = TemporaryDirectoryScope.Create("sfly");
        var hostRoot = root.GetPath("host");
        var runtimeRoot = root.GetPath("runtime");
        var discovery = Path.Combine(hostRoot, "connection", "host.json");
        var url = new Uri($"http://127.0.0.1:{ReservePort()}/");
        var options = new AppStartupOptions
        {
            Login = LoginMode.Background,
            RuntimeUrl = url,
            RuntimeHostPath = Path.Combine(TestPaths.GetSunderAppOutputDirectory(), "RuntimeHost"),
        };
        var connection = new RuntimeConnectionState(url, address => HostConnectionInfoStore.LoadPreferredFor(
            address, discovery, Path.Combine(runtimeRoot, RuntimeStateDescriptor.ConnectionFile)));
        // This collection runs without other tests. Observe the default proxy
        // before any transport can cache it, including on the second startup.
        using var proxy = new ProxyCheck(url);
        using var transport = new RuntimeClientTransport(connection.GetConnectionInfo);
        // Own just these two processes. The flyout still uses the real launch arguments,
        // discovery, authenticated Host API and durable lifecycle state.
        using var launcher = new DirectRuntimeLauncher();
        var service = new EnvironmentInjectingHostServiceManager(launcher, hostRoot, runtimeRoot);
        using var manager = new RuntimeAvailabilityManager(options, connection, connectionInfoPath: discovery,
            runtimeTransport: transport, hostServiceManager: service,
            isRuntimeLeaseAvailable: () => RuntimeLocalState.IsLeaseAvailable(runtimeRoot),
            runtimeResourcePolicyFilePath: root.GetPath("resource-policy.json"));
        using var state = new ShellStateService(root.GetPath("shell-state.json"));
        var windows = new TestWindowLauncher();
        using var model = new MainWindowViewModel(windows, state, new([], new(), [], [], "", ""),
            PackageViewHostService.Empty, connection, new RuntimeApiClientFactory(transport), manager, null,
            new NotificationCenterService(root.GetPath("notifications.json")));
        var window = new MainWindow { DataContext = model };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        try
        {
            Assert.True(await manager.ConnectForStartupAsync(url, token));
            using var host = new HostManagementClient(connection.GetConnectionInfo);
            var original = await host.GetHandshakeAsync(token);
            Assert.True(await manager.ConnectForStartupAsync(url, token));
            Assert.Equal(original.SupervisorInstanceId, (await host.GetHandshakeAsync(token)).SupervisorInstanceId);
            Assert.Equal((await host.GetStatusAsync(token)).RuntimeInstanceId,
                (await transport.ProbeHandshakeAsync(token)).RuntimeInstanceId);
            Assert.Equal(0, proxy.Lookups);
            await manager.StopAsync(url, token);
            Assert.False(await manager.ConnectForStartupAsync(url, token));
            await host.ShutdownHostAsync(token);
            await WaitForHostExitAsync();
            Assert.False(File.Exists(discovery));

            window.Show();
            await model.ObserveConnectionAsync(false, token);
            await model.ObserveConnectionAsync(false, token);
            var statusBar = Assert.Single(window.GetVisualDescendants().OfType<ShellStatusBar>());
            var message = Assert.Single(statusBar.GetVisualDescendants().OfType<TextBlock>(),
                text => text.IsEffectivelyVisible && text.Text == "Reconnecting…");
            var dot = Assert.Single(Assert.IsType<StackPanel>(message.GetVisualParent()).Children.OfType<Ellipse>());
            Assert.NotNull(dot.Fill);
            Assert.Same(Application.Current!.Resources[SunderThemeKeys.WarningBrush], dot.Fill);
            window.UpdateLayout();
            var label = message.TranslatePoint(default, statusBar)!.Value;
            await model.ObserveConnectionAsync(false, token);
            window.UpdateLayout();
            var reconnect = Assert.Single(statusBar.GetVisualDescendants().OfType<Button>(),
                button => button.IsEffectivelyVisible && Equals(button.Content, "Reconnect"));
            Assert.False(message.IsEffectivelyVisible);
            Assert.Same(model.ReconnectCommand, reconnect.Command);
            Assert.Equal(label.X, reconnect.TranslatePoint(default, statusBar)!.Value.X);
            Assert.Equal(22, reconnect.Bounds.Height);
            ManagementWindowAssert.Click(window, reconnect);
            await model.ReconnectCommand.ExecutionTask!.WaitAsync(token);
            Assert.True(message.IsEffectivelyVisible);
            Assert.Equal("Reconnecting…", message.Text);
            Assert.False(reconnect.IsEffectivelyVisible);
            Assert.False(File.Exists(discovery));
            var selector = Assert.Single(window.GetVisualDescendants().OfType<RuntimeStatusButton>());
            selector.Connections = new CompanionConnections(new NativeCompanionProfiles(root.GetPath("app")));
            var trigger = Assert.IsType<Button>(selector.Content);
            var flyout = Assert.IsType<Flyout>(trigger.Flyout);
            flyout.ShowAt(trigger);
            var picker = Assert.IsType<DevicePicker>(flyout.Content);
            await Dispatcher.UIThread.InvokeAsync(picker.UpdateLayout, DispatcherPriority.Background);
            var devices = Assert.IsType<DevicePickerViewModel>(picker.DataContext);
            var local = Assert.Single(devices.Rows);
            Assert.True(local.Local && local.ThisDevice && local.Selected);
            Assert.False(local.Ready || devices.RemoteAccess);
            var details = Assert.Single(picker.GetVisualDescendants().OfType<Button>(), button => button.Command == devices.InspectCommand);
            ControlAutomationPeer.CreatePeerForElement(details)!.GetProvider<IInvokeProvider>()!.Invoke();
            while (!devices.LocalDetails) await Task.Delay(25, token);
            await Dispatcher.UIThread.InvokeAsync(picker.UpdateLayout, DispatcherPriority.Background);
            var controls = picker.GetVisualDescendants().OfType<Button>().ToList();
            var start = controls.Single(button => Equals(button.Content, "Start Host"));
            Assert.True(start.IsEffectivelyVisible && start.IsEffectivelyEnabled);
            Assert.Same(model.StartHostCommand, start.Command);
            ControlAutomationPeer.CreatePeerForElement(start)!.GetProvider<IInvokeProvider>()!.Invoke();
            while (model.StartHostCommand.ExecutionTask is null) await Task.Delay(25, token);
            await model.StartHostCommand.ExecutionTask.WaitAsync(token);

            Assert.Equal(string.Empty, model.RuntimeLastError);
            Assert.Equal("Online", model.HostStatusText);
            Assert.True(devices.RemoteAccess);
            Assert.Equal(model.RuntimeStatusText, local.Availability);
            Assert.False(local.Ready);
            Assert.False(start.IsEffectivelyVisible);
            var startRuntime = Assert.Single(controls, button => button.IsEffectivelyVisible && Equals(button.Content, "Start Runtime"));
            Assert.Same(model.StartRuntimeCommand, startRuntime.Command);
            var replacement = await host.GetHandshakeAsync(token);
            Assert.Equal(original.HostId, replacement.HostId);
            Assert.NotEqual(original.SupervisorInstanceId, replacement.SupervisorInstanceId);
            Assert.Equal(replacement.SupervisorInstanceId, connection.ConnectionInfo!.AppManagedSupervisorInstanceId);
            var status = await host.GetStatusAsync(token);
            Assert.Equal(HostRuntimeDesiredState.Stopped, status.DesiredState);
            Assert.Equal(HostRuntimeState.Stopped, status.State);
            Assert.Null(status.RuntimeInstanceId);
            Assert.True(reconnect.IsEffectivelyVisible);
            Assert.False(message.IsEffectivelyVisible);
            Assert.DoesNotContain(statusBar.GetVisualDescendants().OfType<Button>(),
                button => button.IsEffectivelyVisible && button.Content is "Start Runtime" or "Stop Runtime");
            await model.ReconnectCommand.ExecuteAsync(null).WaitAsync(token);
            Assert.True(reconnect.IsEffectivelyVisible);
            Assert.Equal(status.DeploymentGeneration, (await host.GetStatusAsync(token)).DeploymentGeneration);
            await devices.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(model.RuntimeStatusText, local.Availability);
            await devices.ActionCommand.ExecuteAsync("back");
            Assert.True(devices.Listing && devices.RemoteAccess);
            flyout.Hide();
            // A request from the installed shell should surface the same
            // device picker and native consent UI without starting anything.
            await window.ShowDesktopPanelAsync(HostDesktopWindow.Devices);
            Assert.True(flyout.IsOpen);
            Assert.NotSame(devices, picker.DataContext);
            flyout.Hide();
            var showing = window.ShowDesktopPanelAsync(HostDesktopWindow.RemoteAccess);
            var dialog = Assert.Single(window.OwnedWindows.OfType<CompanionAccessWindow>());
            try
            {
                var access = Assert.IsType<CompanionAccessViewModel>(dialog.DataContext);
                while (!access.ShowSetup) await Task.Delay(25, token);
                Assert.False(access.Confirmed || access.IsOpen || access.HasInvitation);
            }
            finally { dialog.Close(); }
            await showing.WaitAsync(token);
            await window.ShowDesktopPanelAsync(HostDesktopWindow.Packages);
            Assert.Equal(0, windows.PackagesOpened);
            var requests = 0;
            var native = new TaskCompletionSource<DesktopEntry.ForwardLaunch?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entry = new DesktopEntry(() => { requests++; return native.Task; }) { Connections = selector.Connections };
            try
            {
                var owner = connection.BindLocalOperation(url)!;
                var opening = entry.RequestAsync(owner, HostDesktopWindow.Devices, token, token);
                Assert.Null(entry.Active);
                entry.Ready(owner);
                while (entry.Active is null) await Task.Delay(10, token);
                var chooser = Assert.IsType<DesktopDevicesWindow>(entry.Active);
                var list = Assert.IsType<DevicePickerViewModel>(chooser.DataContext);
                Assert.True(chooser.IsVisible && list.NativeWorkspace && list.RemoteAccess);
                Assert.False(list.CanOpenBrowser);
                var here = Assert.Single(list.Rows, row => row.Selected);
                while (here.Availability == "Checking…") await Task.Delay(10, token);
                Assert.Equal("Runtime stopped", here.Availability);
                list.InspectCommand.Execute(here);
                Assert.True(list.LocalDetails);
                list.SetLocalStatus("Connected");
                await list.RefreshCommand.ExecuteAsync(null).WaitAsync(token);
                Assert.Equal("Runtime stopped", here.Availability);
                Assert.False(here.Ready);
                await list.ActionCommand.ExecuteAsync("back");
                list.SetLocalStatus("Connected");
                await list.RefreshCommand.ExecuteAsync(null).WaitAsync(token);
                Assert.Equal("Runtime stopped", Assert.Single(list.Rows, row => row.Selected).Availability);
                await entry.ForwardAsync(new(AppLaunchRequestKind.None), token);
                Assert.Same(chooser, entry.Active);
                await list.ActionCommand.ExecuteAsync("close");
                Assert.Null(await opening.WaitAsync(token));
                var pairing = entry.RequestAsync(owner, HostDesktopWindow.RemoteAccess, token, token);
                var accessWindow = Assert.IsType<CompanionAccessWindow>(entry.Active);
                var access = Assert.IsType<CompanionAccessViewModel>(accessWindow.DataContext);
                while (!access.ShowSetup) await Task.Delay(10, token);
                Assert.False(access.CanOpenBrowser || access.Confirmed || access.IsOpen);
                accessWindow.Close();
                Assert.Null(await pairing.WaitAsync(token));
                Assert.Null(await entry.RequestAsync(connection.BindLocalOperation(url)!, HostDesktopWindow.Packages, token, token));
                Assert.Null(await entry.RequestAsync(owner, HostDesktopWindow.Packages, new(canceled: true), token));
                Assert.Equal(0, requests);
                using var browser = new CancellationTokenSource();
                var manage = entry.RequestAsync(owner, HostDesktopWindow.Packages, browser.Token, token);
                var repeated = entry.RequestAsync(owner, HostDesktopWindow.Packages, browser.Token, token);
                var queued = entry.RequestAsync(owner, HostDesktopWindow.RemoteAccess, browser.Token, token);
                Assert.Equal(1, requests);
                browser.Cancel();
                native.SetResult((_, _) => throw new InvalidOperationException("Unexpected launch request."));
                Assert.Equal(token, await manage.WaitAsync(token));
                Assert.Null(await repeated.WaitAsync(token));
                Assert.Null(await queued.WaitAsync(token));
            }
            finally { entry.Close(); }
            Assert.Equal(HostRuntimeState.Stopped, (await host.GetStatusAsync(token)).State);
            await model.StartRuntimeCommand.ExecuteAsync(null).WaitAsync(token);
            Assert.True(model.IsRuntimeReady, model.RuntimeLastError);
            Assert.False(reconnect.IsEffectivelyVisible);
            Assert.True(message.IsEffectivelyVisible);
            Assert.Equal("Runtime ready", message.Text);
            await window.ShowDesktopPanelAsync(HostDesktopWindow.Packages);
            Assert.Equal(1, windows.PackagesOpened);
            await host.ShutdownHostAsync(token);
            await WaitForHostExitAsync();
            Assert.Equal(0, proxy.Lookups);
        }
        finally
        {
            window.CloseForShutdown();
            if (service.LastReceipt is { } receipt) await launcher.TryStopAsync(receipt, CancellationToken.None);
        }

        Task WaitForHostExitAsync() => Eventually.ObserveAsync(
            ct => new ValueTask<HostServiceObservation>(launcher.ObserveAsync(service.LastReceipt!, ct)),
            observation => observation.State == HostServiceState.Stopped, TimeSpan.FromSeconds(15), cancellationToken: token);
    });

    [MacOsFact]
    [SupportedOSPlatform("macos")]
    public async Task ManagedHost_RealLaunchdStartupPublishesMatchingDeploymentIdentity()
    {
        var root = Path.Combine(Path.GetTempPath(), "sunder-host-startup-integration", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var source = Path.Combine(TestPaths.GetSunderAppOutputDirectory(), "RuntimeHost");
        var payloadRoot = Path.Combine(root, "payloads");
        var connectionPath = Path.Combine(root, "connection", "host.json");
        var hostStateRoot = Path.Combine(root, "host-state");
        var runtimeStateRoot = Path.Combine(root, "runtime-state");
        var runtimeUrl = new Uri($"http://127.0.0.1:{ReservePort()}/");
        var label = $"dev.sunder.host.tests.{Guid.NewGuid():N}";
        var launchd = new MacOsSessionRuntimeLauncher(
            launchAgentPath: Path.Combine(root, "launchd", $"{label}.plist"),
            label: label);
        var serviceManager = new EnvironmentInjectingHostServiceManager(
            launchd,
            hostStateRoot,
            runtimeStateRoot);
        var store = new UserHostPayloadStore(source, payloadRoot, "integration");
        var expectedPayload = store.Prepare();
        var expectedIdentity = expectedPayload.DeploymentIdentity;
        expectedPayload.Dispose();
        using var manager = new RuntimeAvailabilityManager(
            new AppStartupOptions { RuntimeUrl = runtimeUrl },
            new RuntimeConnectionState(runtimeUrl),
            connectionInfoPath: connectionPath,
            isRuntimeLeaseAvailable: () => RuntimeLocalState.IsLeaseAvailable(runtimeStateRoot),
            userHostPayloadStore: store,
            isHostInstanceLockAvailable: static () => true,
            hostServiceManager: serviceManager);
        var commandRunner = new HostServiceCommandRunner();

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await manager.EnsureStartedAsync(runtimeUrl, timeout.Token);
            var connection = RuntimeConnectionInfoStore.Load(connectionPath);
            Assert.NotNull(connection);
            using var client = new HostManagementClient(() => connection);

            var handshake = await client.GetHandshakeAsync(timeout.Token);

            Assert.Equal(expectedIdentity, handshake.DeploymentIdentity);
            Assert.NotNull(await manager.CheckSupervisorPermissionAsync("Accessibility", timeout.Token));
            Assert.Null(await manager.CheckSupervisorPermissionAsync("AppManagement", timeout.Token));
            using var probe = new RuntimeHealthProbe(new RuntimeConnectionState(runtimeUrl, _ => connection));
            await Assert.ThrowsAsync<InvalidOperationException>(() => probe.CheckSupervisorPermissionAsync(
                runtimeUrl, HostDeploymentIdentity.FromSha256(new string('0', 64)), "Accessibility", timeout.Token));
            var reads = 0;
            var replaced = connection with { AppManagedSupervisorInstanceId = Guid.NewGuid() };
            var rotating = new RuntimeConnectionState(runtimeUrl, _ => ++reads > 2 ? replaced : connection);
            using var stale = new RuntimeHealthProbe(rotating);
            await Assert.ThrowsAsync<InvalidOperationException>(() => stale.CheckSupervisorPermissionAsync(
                runtimeUrl, expectedIdentity, "Accessibility", timeout.Token));
            using var gateway = new RuntimeClientTransport(() => connection);
            using var direct = new AppRuntimeProcessTransport(gateway);
            var directHandshake = await direct.HandshakeAsync(timeout.Token);
            Assert.Equal((await gateway.ProbeHandshakeAsync(timeout.Token)).RuntimeInstanceId, directHandshake.RuntimeInstanceId);
            var privateConnection = HostConnectionInfoStore.LoadLocalRuntimeWorkerFor(connection);
            Assert.NotNull(privateConnection?.IpcEndpoint);
            Assert.NotEqual(connection.BearerToken, privateConnection.BearerToken);
            await client.ShutdownHostAsync(timeout.Token);
            await WaitForFileDeletionAsync(connectionPath, timeout.Token);
        }
        finally
        {
            await commandRunner.RunAsync(
                "/bin/launchctl",
                ["bootout", launchd.ServiceTarget],
                TimeSpan.FromSeconds(15));
            TryDeleteDirectory(root);
        }
    }

    private static async Task WaitForFileDeletionAsync(string path, CancellationToken cancellationToken)
    {
        while (File.Exists(path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(50, cancellationToken);
        }
    }

    private sealed class ProxyCheck : IWebProxy, IDisposable
    {
        private readonly IWebProxy _previous = HttpClient.DefaultProxy;
        private readonly Uri _url;
        private int _lookups;

        internal ProxyCheck(Uri url)
        {
            _url = url;
            HttpClient.DefaultProxy = this;
        }

        internal int Lookups => Volatile.Read(ref _lookups);
        public ICredentials? Credentials { get; set; }

        public bool IsBypassed(Uri host)
        {
            if (host.Authority == _url.Authority) Interlocked.Increment(ref _lookups);
            return true;
        }

        public Uri GetProxy(Uri destination)
        {
            IsBypassed(destination);
            return destination;
        }

        public void Dispose() => HttpClient.DefaultProxy = _previous;
    }

    private static int ReservePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    private sealed class EnvironmentInjectingHostServiceManager(
        IHostServiceManager inner,
        string hostStateRoot,
        string runtimeStateRoot) : IHostServiceManager
    {
        internal HostServiceLaunchReceipt? LastReceipt { get; private set; }

        public async Task<HostServiceLaunchReceipt> ReconcileAndLaunchAsync(
            ProcessStartInfo startInfo,
            bool replaceExisting,
            CancellationToken cancellationToken)
        {
            startInfo.Environment["SUNDER_HOST_STATE_ROOT"] = hostStateRoot;
            startInfo.Environment["SUNDER_RUNTIME_STATE_ROOT"] = runtimeStateRoot;
            return LastReceipt = await inner.ReconcileAndLaunchAsync(startInfo, replaceExisting, cancellationToken);
        }

        public Task<HostServiceObservation> ObserveAsync(
            HostServiceLaunchReceipt receipt,
            CancellationToken cancellationToken)
            => inner.ObserveAsync(receipt, cancellationToken);

        public Task<bool> TryStopAsync(
            HostServiceLaunchReceipt receipt,
            CancellationToken cancellationToken)
            => inner.TryStopAsync(receipt, cancellationToken);
    }
}
