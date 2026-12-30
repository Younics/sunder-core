using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Sunder.App.Models;
using Sunder.App.Services;
using Sunder.Core.TestSupport;
using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host;
using Sunder.Runtime.Host.Endpoints;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.Host.TestSupport;
using Sunder.Runtime.LocalState;
using Xunit;

namespace Sunder.App.Integration.Tests;

[Collection("App/Runtime integration")]
public sealed partial class AppStartupProcessTests
{
    [Fact]
    public void ExecutableEntryPointIsSynchronousStaNotAnAsyncMainWrapper()
    {
        // Inspect the executable entry point, not the authored method: [STAThread]
        // on Task Main is not applied to the compiler-generated CLR entry point.
        var entry = typeof(Program).Assembly.EntryPoint;
        Assert.NotNull(entry);
        Assert.NotNull(entry.GetCustomAttribute<STAThreadAttribute>());
        Assert.Null(entry.GetCustomAttribute<AsyncStateMachineAttribute>());
        Assert.Contains(entry.ReturnType, new[] { typeof(void), typeof(int) });
    }

    [Fact]
    [Trait("Capability", "Process")]
    public async Task BackgroundLoginExitsWithoutDesktopOrLocalDeploymentForRemotePreferences()
    {
        using var root = TemporaryDirectoryScope.Create("login");
        var appState = root.GetPath("app-state");
        AppLocalState.EnsureInitialized(appState);
        using var settings = new ShellStateService(Path.Combine(appState, "shell-state.json"));
        settings.Save(new ShellState { PreferredRuntimeUrl = "https://remote.invalid/" });
        var image = Path.GetDirectoryName(File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "sunder-policy-app-target-path.txt")).Trim())!;
        var start = new ProcessStartInfo(Path.Combine(image, AppExecutable)) { UseShellExecute = false, WorkingDirectory = image };
        foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("SUNDER_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.ArgumentList.Add(LoginStartup.BackgroundArgument);
        start.Environment[AppLocalState.StateRootEnvironmentVariable] = appState;
        start.Environment[RuntimeLocalState.StateRootEnvironmentVariable] = root.GetPath("runtime-state");
        start.Environment["SUNDER_HOST_STATE_ROOT"] = root.GetPath("host-state");
        start.Environment["SUNDER_HOST_PAYLOAD_ROOT"] = root.GetPath("payloads");
        start.Environment["HOME"] = root.CreateDirectory("home");
        await using var process = CapturedProcess.Start(start);
        await process.EnsureSuccessAsync(TimeSpan.FromSeconds(30));
        Assert.False(Directory.Exists(root.GetPath("payloads")));
        Assert.False(Directory.Exists(root.GetPath("host-state")));
        Assert.Contains(Directory.EnumerateFiles(Path.Combine(appState, "logs"), "*.log"),
            file => File.ReadAllText(file).Contains("Skipped background startup for an external runtime address.", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Capability", "NativeUI")]
    [Trait("Capability", "Process")]
    public async Task RemoteDesktopStaysInTheWorkspaceWhenAnotherLaunchRequestsALocalPackage()
    {
        using var root = TemporaryDirectoryScope.Create("remote-app");
        var appState = root.GetPath("app-state");
        AppLocalState.EnsureInitialized(appState);
        var output = Path.GetDirectoryName(File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "sunder-policy-app-target-path.txt")).Trim())!;
        var image = OperatingSystem.IsMacOS() ? output : CopyAppWithoutInstallers(root, output);
        var start = new ProcessStartInfo(Path.Combine(image, AppExecutable)) { UseShellExecute = false, WorkingDirectory = image };
        foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("SUNDER_", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("DOTNET_STARTUP_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment[AppLocalState.StateRootEnvironmentVariable] = appState;
        start.Environment[RuntimeLocalState.StateRootEnvironmentVariable] = root.GetPath("runtime-state");
        start.Environment["SUNDER_HOST_STATE_ROOT"] = root.GetPath("host-state");
        start.Environment["SUNDER_HOST_PAYLOAD_ROOT"] = root.GetPath("payloads");
        start.Environment["SUNDER_RUNTIME_HOST_PATH"] = root.GetPath("inherited-host");
        start.Environment["SUNDER_RUNTIME_URL"] = "http://127.0.0.1:1/";
        start.Environment["HOME"] = root.CreateDirectory("home");
        if (OperatingSystem.IsLinux())
        {
            start.Environment["XDG_CONFIG_HOME"] = root.GetPath("home", "config");
            start.Environment["XDG_DATA_HOME"] = root.GetPath("home", "data");
        }
        start.Environment["DOTNET_STARTUP_HOOKS"] = Path.Combine(AppContext.BaseDirectory, "startup-webview-observer", "Sunder.App.Tests.dll");
        start.Environment["SUNDER_TEST_STARTUP_WEBVIEW"] = "remote";
        start.ArgumentList.Add("--remote");
        await using var primary = CapturedProcess.Start(start);
        await primary.WaitForOutputAsync(output => output.Contains("startup: remote workspace ready"), TimeSpan.FromSeconds(45));
        if (OperatingSystem.IsLinux())
        {
            // The secondary must still find the same primary after first use.
            root.CreateDirectory("home", "config");
            root.CreateDirectory("home", "data");
        }
        start.Environment.Remove("DOTNET_STARTUP_HOOKS");
        start.Environment.Remove("SUNDER_TEST_STARTUP_WEBVIEW");
        start.ArgumentList.Clear();
        start.ArgumentList.Add("sunder://packages/test.remote.install/install");
        await using var forwarded = CapturedProcess.Start(start);
        await forwarded.EnsureSuccessAsync(TimeSpan.FromSeconds(20));
        var result = await primary.EnsureSuccessAsync(TimeSpan.FromSeconds(45));
        Assert.Contains("startup: local activation refused", result.StandardOutput);
        Assert.DoesNotContain("Cleanup exceeded", result.CombinedOutput);
        foreach (var path in new[] { "payloads", "host-state", "runtime-state" })
            Assert.False(Directory.Exists(root.GetPath(path)), path);
        Assert.False(File.Exists(Path.Combine(appState, "shell-state.json")));
        Assert.False(File.Exists(Path.Combine(appState, "companions", "profiles.v1")));
    }

    [WindowsFact]
    [Trait("Capability", "NativeUI")]
    [Trait("Capability", "Process")]
    public Task NormalEntryPointOpensInteractsWithAndReopensSupervisedDevelopmentWebView()
        => TemporaryDirectoryScope.RunAsync("sunder-app", temporary => RunNormalStartupAsync(temporary, installed: false));

    [MacOsFact]
    [Trait("Capability", "NativeUI")]
    [Trait("Capability", "Process")]
    public Task OfflineColdStartRestoresSavedPaneAndItsSubscriptionSurvivesUnrelatedInstallAndRemoval()
        => TemporaryDirectoryScope.RunAsync("sunder-app-offline", temporary => RunNormalStartupAsync(temporary, installed: true));

    private static async Task<string> WriteStartupWebPackageAsync(TemporaryDirectoryScope temporary, string placement = "middle")
    {
        const string id = "test.startup.webview";
        var package = CanonicalPackageTestBuilder.WriteExplodedPackage(temporary.GetPath("web-package"),
            id, "1.0.0", typeof(AppStartupProcessTests).Assembly.Location,
            roles: ["app"], appTargetKind: "web", appEntryPoint: "index.html",
            appViews: [new() { ViewId = id + ".view", DisplayName = "Startup web view", Route = "/", DefaultPlacement = placement, ShowInHotbar = true }]);
        await File.WriteAllTextAsync(Path.Combine(package, "payload/shared/index.html"),
            "<!doctype html><html><body><button id='press'>0</button><script src='script.js'></script></body></html>");
        await File.WriteAllTextAsync(Path.Combine(package, "payload/shared/script.js"),
            "const button = document.getElementById('press'); button.addEventListener('click', () => button.textContent = Number(button.textContent) + 1); globalThis.startupReady = true;");
        CanonicalPackageTestBuilder.WriteContentIndex(package);
        return package;
    }

    private static async Task RunNormalStartupAsync(TemporaryDirectoryScope temporary, bool installed, PublishedStarter? starter = null)
    {
        const string id = "test.startup.webview";
        using var policy = installed ? new ActivePolicyTestContext() : null;
        var paths = policy?.Paths ?? new RuntimePackagePaths(temporary.GetPath("runtime"));
        RuntimeLocalState.EnsureInitialized(paths.RootPath);
        var package = starter?.Package ?? await WriteStartupWebPackageAsync(temporary);
        var validation = await SunderPackageArchiveInspector.ValidateExtractedPackageAsync(package);
        Assert.True(validation.Success, string.Join(" | ", validation.Errors));

        const string receiver = "example.generated";
        const string receiverVersion = "7.6.5";
        const string receiverView = receiver + ".replies";
        var rpcClock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var registryRequests = 0;
        if (policy is not null)
        {
            var generated = (await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "sunder-policy-package-path.txt"))).Trim();
            var receiverArchive = temporary.GetPath("receiver.sunderpkg");
            await SunderArchive.WriteDeterministicAsync(generated, receiverArchive);
            var installedPath = paths.GetInstalledPackagePath(receiver, receiverVersion);
            ZipFile.ExtractToDirectory(receiverArchive, installedPath);
            var enabled = CanonicalPackageTestBuilder.CreateInstalledRecord(installedPath, receiver, receiverVersion);
            enabled = enabled with { Provenance = new(InstalledPackageSourceKind.Registry, InstalledPackageVersionPolicy.ExplicitVersion,
                ActivePolicyTestContext.Origin + "/", receiver, RequestedVersion: receiverVersion, SourceIdentity: enabled.ContentIdentity) };
            var disabled = CanonicalPackageTestBuilder.WriteExplodedPackage(paths.GetInstalledPackagePath("test.disabled", "1.0.0"),
                "test.disabled", "1.0.0", typeof(AppStartupProcessTests).Assembly.Location, roles: ["app"]);
            var subject = InstalledPackagePolicyRecord.Subject(enabled);
            policy.Response = request => ActivePolicyTestContext.Allowed(request) with
            {
                Packages = [new(subject, "SecurityBlocked", "Listed", "Denied", PackagePolicyErrorCodes.SecurityBlocked, "Blocked.", [])],
            };
            await policy.RefreshAsync([subject]);
            var stored = Assert.Single(await policy.Cache.CaptureInstalledAsync([enabled], default));
            Assert.True(stored.Policy!.IsBlocked);
            await new InstalledPackageStore(paths).WriteAsync([stored,
                CanonicalPackageTestBuilder.CreateInstalledRecord(disabled, "test.disabled", "1.0.0", isEnabled: false)]);
            policy.Clock.Value = policy.Clock.Value with { BootSessionId = "reboot" };
            policy.Clock.Advance(TimeSpan.FromDays(91));
            policy.Send = (_, _) => { Interlocked.Increment(ref registryRequests); throw new HttpRequestException("Offline."); };
            AppLocalState.EnsureInitialized(temporary.GetPath("app-state"));
            using var settings = new ShellStateService(temporary.GetPath("app-state", "shell-state.json"));
            settings.Save(new ShellState { HasInitializedLayout = true, ViewPlacements = { [receiverView] = RailPlacement.RightTop },
                ViewPackageIds = { [receiverView] = receiver }, SelectedRightTopViewId = receiverView });
        }
        var (runtime, gateway) = await StartDesktopRuntimeAsync(temporary, paths, policy, rpcClock);
        try
        {
            var appOutput = starter?.Image ?? Path.GetDirectoryName(File.ReadAllText(Path.Combine(
                AppContext.BaseDirectory, "sunder-policy-app-target-path.txt")).Trim())!;
            var image = installed ? appOutput : CopyAppWithoutInstallers(temporary, appOutput);
            var start = CreateDesktopStartInfo(temporary, paths, image, gateway, installed ? "offline" : "1");
            if (!installed) { start.ArgumentList.Add("--dev-package"); start.ArgumentList.Add(package); }
            if (installed) start.Environment["HOME"] = temporary.CreateDirectory("home");
            var policySessions = runtime.Services.GetRequiredService<AppProcessPolicySessions>();
            if (starter is not null)
            {
                await ExercisePublishedStarterAsync(temporary, runtime.Services, start);
                await WaitForAppPackageReleaseAsync(policySessions);
                return;
            }
            await using var process = CapturedProcess.Start(start, 256 * 1024);
            if (installed)
            {
                var timeout = TimeSpan.FromSeconds(60);
                await process.WaitForOutputAsync(output => output.Contains("startup: listening in saved pane"), timeout);
                Assert.Contains(policySessions.GetLoadedPackages(), subject => subject.PackageId == receiver);
                rpcClock.Advance(TimeSpan.FromDays(91));
                using var transport = new RuntimeClientTransport(() => gateway);
                using var management = new RuntimeManagementClient(transport);
                var unrelated = temporary.GetPath("unrelated.sunderpkg");
                await SunderArchive.WriteDeterministicAsync(package, unrelated);
                var upload = await management.UploadPackageAsync(unrelated);
                await CommitAsync(new(PackageStoreMutationKind.Install, UploadId: upload.UploadId));
                await process.WaitForOutputAsync(output => output.Contains("startup: unrelated view added"), timeout);
                await CommitAsync(new(PackageStoreMutationKind.Uninstall, PackageId: id));
                var restored = await process.EnsureSuccessAsync(TimeSpan.FromSeconds(60));
                Assert.Contains("startup: original pane received reply", restored.StandardOutput);
                var session = runtime.Services.GetRequiredService<PackageSessionState>().ActiveSession;
                Assert.Equal(receiver, Assert.Single(session.GetActivePackageSources()).PackageId);
                var state = session.LoadedPackageMap[receiver].StateStore;
                Assert.Equal("Delivered", await state.GetValueAsync("reply.1"));
                Assert.Null(await state.GetValueAsync("reply.2"));
                Assert.Equal(0, registryRequests);
                await WaitForAppPackageReleaseAsync(policySessions);
                return;

                async Task CommitAsync(PackageStoreMutationRequest mutation)
                {
                    var stage = await management.StagePackageStoreChangesAsync(new([mutation]));
                    Assert.True(stage.Success, stage.OperationResult.Message);
                    var result = await management.CommitPackageStoreStageAsync(stage.StageId!, stage.OperationResult);
                    Assert.True(result.Success, string.Join(" | ", result.Errors));
                }
            }
            var result = await WindowsWebViewBrowserProcess.EnsureSuccessAndExitAsync(process, TimeSpan.FromSeconds(60), async () =>
            {
                var readyDeadline = Stopwatch.StartNew();
                while (!process.StandardOutput.Contains("startup-webview: ready-for-forwarding", StringComparison.Ordinal))
                {
                    Assert.False(process.HasExited, process.Diagnostics);
                    Assert.True(readyDeadline.Elapsed < TimeSpan.FromSeconds(90), process.Diagnostics);
                    await Task.Delay(25);
                }

                Assert.Contains(policySessions.GetLoadedPackages(), subject => subject.PackageId == id);
                // A second normal executable must forward, not create another desktop.
                var secondary = new ProcessStartInfo(start.FileName) { UseShellExecute = false, WorkingDirectory = image };
                secondary.Environment.Clear();
                foreach (var pair in start.Environment) secondary.Environment[pair.Key] = pair.Value;
                secondary.Environment.Remove("SUNDER_TEST_STARTUP_WEBVIEW");
                secondary.Environment.Remove("DOTNET_STARTUP_HOOKS");
                secondary.ArgumentList.Add("sunder://stacks/sunder.stack.startup-probe");
                await using var forwarded = CapturedProcess.Start(secondary, 128 * 1024);
                await forwarded.EnsureSuccessAsync(TimeSpan.FromSeconds(15));
            });
            Assert.Contains("startup-webview: original-main-thread; STA; native-package-page; interaction; reopen; forwarded-launch", result.StandardOutput, StringComparison.Ordinal);
            Assert.Contains("move-preserved; reload-retired; rapid-reopen-fenced; hotbar-removal-retired", result.StandardOutput, StringComparison.Ordinal);
            Assert.DoesNotContain("RPC_E_CHANGED_MODE", result.CombinedOutput, StringComparison.Ordinal);
            Assert.DoesNotContain("Cleanup exceeded its 3 second budget while draining shared package browser infrastructure", result.CombinedOutput, StringComparison.Ordinal);
            Assert.Empty(runtime.Services.GetRequiredService<PackageSessionState>().GetActivePackageSources());
            await WaitForAppPackageReleaseAsync(policySessions);
            var profileRoot = temporary.GetPath("app-state", "webview-data");
            Assert.True(!Directory.Exists(profileRoot) || !Directory.EnumerateFileSystemEntries(profileRoot).Any(),
                "Retired native browser profile data survived ordinary App shutdown.");
            var quarantineRoot = temporary.GetPath("app-state", "webview-quarantine");
            Assert.True(!Directory.Exists(quarantineRoot) || !Directory.EnumerateFileSystemEntries(quarantineRoot).Any(),
                "Ordinary browser retirement required leftover profile quarantine.");
            var engineRoot = temporary.GetPath("app-state", "webview-engines");
            Assert.True(!Directory.Exists(engineRoot) || !Directory.EnumerateFileSystemEntries(engineRoot).Any(),
                "Ordinary App shutdown retained the shared browser's user-data root.");
        }
        finally
        {
            await StopDesktopRuntimeAsync(runtime);
            if (OperatingSystem.IsWindows()) await WriteStartupSessionLogsAsync(temporary.GetPath("app-state"));
        }
    }

    private static async Task<(WebApplication App, RuntimeConnectionInfo Gateway)> StartDesktopRuntimeAsync(
        TemporaryDirectoryScope temporary, RuntimePackagePaths paths, ActivePolicyTestContext? policy, TimeProvider rpcClock,
        int port = 0, Func<RuntimeManagementClient, Task>? beforeDiscovery = null, Action<WebApplication>? configure = null)
    {
        var endpoint = OperatingSystem.IsWindows()
            ? new RuntimeIpcEndpoint(RuntimeIpcTransportKind.NamedPipe, "sunder-app-startup-" + Guid.NewGuid().ToString("N"))
            : new RuntimeIpcEndpoint(RuntimeIpcTransportKind.UnixSocket, "/tmp/ssa-" + Guid.NewGuid().ToString("N"));
        var token = Guid.NewGuid().ToString("N");
        var builder = WebApplication.CreateSlimBuilder();
        RuntimeSupervisedTransport.Configure(builder.WebHost, endpoint);
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
        builder.Services.AddRuntimeHostServices(paths, new RuntimeBearerTokenValidator(token));
        if (policy is not null)
        {
            builder.Services.UseTestExecutionRuntimeLaunchResolver();
            builder.Services.AddSingleton(policy.Client);
            builder.Services.AddSingleton(policy.Cache);
            builder.Services.AddSingleton(provider => ActivatorUtilities.CreateInstance<RuntimeRpcBroker>(provider, rpcClock));
        }
        var runtime = builder.Build();
        try
        {
            if (!OperatingSystem.IsWindows())
                runtime.Lifetime.ApplicationStopped.Register(() => File.Delete(endpoint.Address));
            runtime.UseMiddleware<RuntimeProblemDetailsMiddleware>();
            runtime.UseMiddleware<RuntimeBearerAuthenticationMiddleware>();
            configure?.Invoke(runtime);
            runtime.MapRuntimeHandshakeEndpoint();
            runtime.MapGroup("/api/v1").MapSystemEndpoints(DateTimeOffset.UtcNow)
                .MapPackageSessionEndpoints().MapContentTransferEndpoints().MapRuntimeRpcEndpoints()
                .MapAppPolicyEndpoints().MapDevPackageOwnerEndpoints().MapInstalledPackageEndpoints().MapRuntimeStreamEndpoints();
            var lifecycle = runtime.Services.GetRequiredService<InstalledPackageLifecycleService>();
            await lifecycle.InitializeAsync();
            await RuntimeHostBootstrapRunner.StartAsync(runtime, runtime.Services.GetRequiredService<RuntimeSessionOwner>(), lifecycle.LoadInstalledPackagesAsync);
            RuntimeSupervisedTransport.RestrictEndpoint(endpoint);
            var workerPath = temporary.GetPath("worker.json");
            var gateway = new RuntimeConnectionInfo(new Uri(Assert.Single(runtime.Urls,
                address => address.StartsWith("http://127.0.0.1:", StringComparison.Ordinal))), token)
            { WorkerConnectionInfoPath = workerPath };
            if (beforeDiscovery is not null)
            {
                using var client = new RuntimeManagementClient(() => gateway);
                await beforeDiscovery(client);
            }
            RuntimeConnectionInfoStore.Save(new(RuntimeIpcEndpoint.LogicalRuntimeUrl, token) { IpcEndpoint = endpoint }, workerPath);
            RuntimeConnectionInfoStore.Save(gateway, paths.ConnectionInfoFilePath);
            return (runtime, gateway);
        }
        catch { await runtime.DisposeAsync(); throw; }
    }

    private static async Task StopDesktopRuntimeAsync(WebApplication runtime)
    {
        try
        {
            runtime.Lifetime.StopApplication();
            runtime.Services.GetRequiredService<RuntimeSessionOwner>().MarkShuttingDown();
            await runtime.Services.GetRequiredService<InstalledPackageLifecycleService>()
                .ShutdownAsync(runtime.Services.GetRequiredService<PackageSessionLifecycleService>(), default);
            runtime.Services.GetRequiredService<RuntimeEventStreamService>().Complete();
            using var deadline = new CancellationTokenSource(RuntimeShutdownDeadline.DefaultTimeout);
            await runtime.StopAsync(deadline.Token);
        }
        finally { await runtime.DisposeAsync(); }
    }

    private static ProcessStartInfo CreateDesktopStartInfo(TemporaryDirectoryScope temporary, RuntimePackagePaths paths,
        string image, RuntimeConnectionInfo gateway, string mode)
    {
        var start = new ProcessStartInfo(Path.Combine(image, AppExecutable)) { UseShellExecute = false, WorkingDirectory = image };
        foreach (var argument in new[] { "--runtime-url", gateway.RuntimeUrl.AbsoluteUri,
            "--runtime-host-path", temporary.GetPath("external-runtime-owned-by-test") })
            start.ArgumentList.Add(argument);
        foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("SUNDER_", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("COREHOST_", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("DOTNET_STARTUP_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment[AppLocalState.StateRootEnvironmentVariable] = temporary.GetPath("app-state");
        start.Environment[RuntimeLocalState.StateRootEnvironmentVariable] = paths.RootPath;
        start.Environment["SUNDER_HOST_STATE_ROOT"] = temporary.GetPath("host-state");
        start.Environment["DOTNET_STARTUP_HOOKS"] = Path.Combine(AppContext.BaseDirectory, "startup-webview-observer", "Sunder.App.Tests.dll");
        start.Environment["SUNDER_TEST_STARTUP_WEBVIEW"] = mode;
        start.Environment["DOTNET_DbgEnableMiniDump"] = "0";
        return start;
    }

    // Keep each launch's file-only acquisition and cleanup phases even on a failed verdict.
    private static async Task WriteStartupSessionLogsAsync(string state)
    {
        var logs = Path.Combine(state, "logs");
        if (!Directory.Exists(logs)) return;
        foreach (var log in Directory.EnumerateFiles(logs, "*.log"))
            Console.WriteLine(await File.ReadAllTextAsync(log));
    }

    // The hosted supervisor observes process exit independently of the test's process handle.
    private static Task WaitForAppPackageReleaseAsync(AppProcessPolicySessions sessions)
        => Eventually.ObserveAsync(_ => ValueTask.FromResult(sessions.GetLoadedPackages()),
            packages => packages.Count == 0, TimeSpan.FromSeconds(10),
            describe: (packages, error) => error?.Message ?? $"App exited; Runtime still lists: {string.Join(", ", packages ?? [])}.");

    private static string AppExecutable => OperatingSystem.IsWindows() ? "Sunder.App.exe" : "Sunder.App";

    private static string CopyAppWithoutInstallers(TemporaryDirectoryScope temporary, string source)
    {
        var image = temporary.CreateDirectory("app-image");
        // This gate owns startup/COM and package-view behavior, not persistent CLI
        // installation or Host service deployment. Omitting their payloads prevents
        // ordinary startup from modifying the current user's PATH or service files.
        foreach (var path in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, path);
            var first = relative.Split(Path.DirectorySeparatorChar)[0];
            if (first is "Cli" or "RuntimeHost") continue;
            var destination = Path.Combine(image, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(path, destination);
        }
        Assert.True(File.Exists(Path.Combine(image, AppExecutable)));
        return image;
    }
}
