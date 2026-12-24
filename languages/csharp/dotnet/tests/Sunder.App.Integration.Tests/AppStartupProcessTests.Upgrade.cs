using System.Diagnostics;
using System.Runtime.InteropServices;
using Sunder.Core.TestSupport;
using Sunder.Host.Client;
using Sunder.Host.Contracts;
using Sunder.Package.Format;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.LocalState;
using Xunit;

namespace Sunder.App.Integration.Tests;

public sealed partial class AppStartupProcessTests
{
    [Fact]
    [Trait("Capability", "Process")]
    [Trait("Capability", "NativeUI")]
    public async Task App123ProfileRetainsInstalledViewLayoutAndStoppedIntentAcrossDesktopUpgrade()
    {
        using var temporary = TemporaryDirectoryScope.Create("s123");
        var baseline = await PrepareApp123Async(temporary);
        var candidate = Path.GetDirectoryName((await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "sunder-policy-app-target-path.txt"))).Trim())!;
        var paths = new RuntimePackagePaths(temporary.GetPath("runtime"));
        var hostRoot = temporary.GetPath("host-state");
        var connectionPath = Path.Combine(hostRoot, "connection", "host.json");
        var package = await WriteStartupWebPackageAsync(temporary, "rightTop");
        var archive = temporary.GetPath("web.sunderpkg");
        await SunderArchive.WriteDeterministicAsync(package, archive);
        var timeout = TimeSpan.FromSeconds(90);
        var home = temporary.CreateDirectory("home");
        var dataHome = temporary.CreateDirectory("home", ".local", "share");
        var port = 0;
        Guid hostId;
        try
        {
            await using (var previous = StartHost(baseline, appManaged: false))
            {
                var connection = await WaitForDiscoveryAsync(previous);
                port = connection.RuntimeUrl.Port;
                using var host = new HostManagementClient(() => connection);
                hostId = (await host.GetHandshakeAsync()).HostId;
                await Eventually.ObserveAsync(token => new ValueTask<HostRuntimeStatus>(host.GetStatusAsync(token)),
                    status => status.State == HostRuntimeState.Ready, timeout, describe: (_, _) => previous.Diagnostics);
                using var client = new RuntimeManagementClient(() => connection);
                var upload = await client.UploadPackageAsync(archive);
                await CommitAsync(client, new(PackageStoreMutationKind.Install, UploadId: upload.UploadId));
                await RunDesktopAsync(baseline, connection, "upgrade-before");
                var generation = (await host.GetStatusAsync()).DeploymentGeneration;
                var stop = await host.SubmitStopRuntimeAsync(new(Guid.NewGuid(), generation));
                Assert.Equal(HostOperationState.Succeeded, (await host.WaitForOperationAsync(stop.Operation)).State);
                await host.ShutdownHostAsync();
                await previous.EnsureSuccessAsync(timeout);
            }

            // Use the same user profile, installed catalog, Host identity and address.
            // The test owns the Supervisor processes so it never touches a login service.
            Assert.False(File.Exists(connectionPath));
            await using var current = StartHost(candidate, appManaged: true);
            var upgraded = await WaitForDiscoveryAsync(current);
            using var upgradedHost = new HostManagementClient(() => upgraded);
            Assert.Equal(hostId, (await upgradedHost.GetHandshakeAsync()).HostId);
            Assert.Equal(HostRuntimeDesiredState.Stopped, (await upgradedHost.GetStatusAsync()).DesiredState);
            var image = OperatingSystem.IsMacOS() ? candidate : CopyAppWithoutInstallers(temporary, candidate);
            await RunDesktopAsync(image, upgraded, "upgrade-keep");
            Assert.Equal(HostRuntimeState.Ready, (await upgradedHost.GetStatusAsync()).State);
            await RunDesktopAsync(image, upgraded, "upgrade-quit");
            Assert.Equal(HostRuntimeState.Ready, (await upgradedHost.GetStatusAsync()).State);
            Assert.Equal(upgraded.AppManagedSupervisorInstanceId, (await upgradedHost.GetHandshakeAsync()).SupervisorInstanceId);
            await upgradedHost.ShutdownHostAsync();
            await current.EnsureSuccessAsync(timeout);
            Assert.False(File.Exists(connectionPath));
        }
        finally
        {
            await WriteStartupSessionLogsAsync(temporary.GetPath("app-state"));
        }

        CapturedProcess StartHost(string image, bool appManaged)
        {
            var folder = Path.Combine(image, "RuntimeHost");
            var executable = OperatingSystem.IsWindows() ? "Sunder.Host.Supervisor.exe" : "Sunder.Host.Supervisor";
            var start = new ProcessStartInfo(Path.Combine(folder, executable)) { WorkingDirectory = folder, UseShellExecute = false };
            foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("SUNDER_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);
            foreach (var argument in new[] { "--urls", $"http://127.0.0.1:{port}", "--host-state-root", hostRoot, "--runtime-state-root", paths.RootPath })
                start.ArgumentList.Add(argument);
            if (appManaged) start.ArgumentList.Add("--app-managed=true");
            start.Environment["HOME"] = home;
            start.Environment["XDG_DATA_HOME"] = dataHome;
            return CapturedProcess.Start(start);
        }

        async Task<RuntimeConnectionInfo> WaitForDiscoveryAsync(CapturedProcess process)
        {
            await FileSignal.WaitForAsync(connectionPath, timeout, () => process.Diagnostics);
            return Assert.IsType<RuntimeConnectionInfo>(RuntimeConnectionInfoStore.Load(connectionPath));
        }

        async Task RunDesktopAsync(string image, RuntimeConnectionInfo connection, string mode)
        {
            var start = CreateDesktopStartInfo(temporary, paths, image, connection, mode);
            if (mode == "upgrade-before")
                start.Environment["DOTNET_STARTUP_HOOKS"] = temporary.GetPath("baseline", "observer", "Sunder.App.Tests.dll");
            start.Environment["HOME"] = home;
            start.Environment["XDG_DATA_HOME"] = dataHome;
            await using var process = CapturedProcess.Start(start, 256 * 1024);
            var result = await process.EnsureSuccessAsync(TimeSpan.FromSeconds(120));
            Assert.Contains(mode + ": passed", result.StandardOutput);
        }
    }

    private static async Task<string> PrepareApp123Async(TemporaryDirectoryScope temporary)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Sunder.Core.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var stage = temporary.GetPath("baseline");
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "python" : "python3") { UseShellExecute = false };
        foreach (var argument in new[] { "-B", Path.Combine(root.FullName, "scripts/ci/app-upgrade-baseline.py"), stage, RuntimeInformation.RuntimeIdentifier })
            start.ArgumentList.Add(argument);
        await using var prepare = CapturedProcess.Start(start);
        Console.WriteLine((await prepare.EnsureSuccessAsync(TimeSpan.FromMinutes(8))).StandardOutput);
        return (await File.ReadAllTextAsync(Path.Combine(stage, "app-path.txt"))).Trim();
    }
}
