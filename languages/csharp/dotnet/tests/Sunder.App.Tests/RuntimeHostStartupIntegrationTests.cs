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
        using var model = new MainWindowViewModel(new TestWindowLauncher(), state, new([], new(), [], [], "", ""),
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
                text => text.IsEffectivelyVisible && text.Text == "Runtime reconnecting...");
            var dot = Assert.Single(Assert.IsType<StackPanel>(message.GetVisualParent()).Children.OfType<Ellipse>());
            Assert.NotNull(dot.Fill);
            Assert.Same(Application.Current!.Resources[SunderThemeKeys.WarningBrush], dot.Fill);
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
            Assert.True(controls.Single(button => Equals(button.Content, "Start Runtime")).IsEffectivelyVisible);
            var replacement = await host.GetHandshakeAsync(token);
            Assert.Equal(original.HostId, replacement.HostId);
            Assert.NotEqual(original.SupervisorInstanceId, replacement.SupervisorInstanceId);
            Assert.Equal(replacement.SupervisorInstanceId, connection.ConnectionInfo!.AppManagedSupervisorInstanceId);
            var status = await host.GetStatusAsync(token);
            Assert.Equal(HostRuntimeDesiredState.Stopped, status.DesiredState);
            Assert.Equal(HostRuntimeState.Stopped, status.State);
            Assert.Null(status.RuntimeInstanceId);
            await devices.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(model.RuntimeStatusText, local.Availability);
            await devices.ActionCommand.ExecuteAsync("back");
            Assert.True(devices.Listing && devices.RemoteAccess);
            flyout.Hide();
            await host.ShutdownHostAsync(token);
            await WaitForHostExitAsync();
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
