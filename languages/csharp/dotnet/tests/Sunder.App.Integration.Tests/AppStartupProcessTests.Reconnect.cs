using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Sunder.App.Models;
using Sunder.App.Services;
using Sunder.Core.TestSupport;
using Sunder.Package.Format;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.Host.TestSupport;
using Sunder.Runtime.LocalState;
using Xunit;

namespace Sunder.App.Integration.Tests;

public sealed partial class AppStartupProcessTests
{
    [Fact]
    [Trait("Capability", "NativeUI")]
    [Trait("Capability", "Process")]
    public async Task OpenDesktopPreservesDraftSelectionAndWebDocumentAcrossRuntimeReplacement()
    {
        using var temporary = TemporaryDirectoryScope.Create("srcn");
        using var policy = new ActivePolicyTestContext();
        RuntimeLocalState.EnsureInitialized(policy.Paths.RootPath);
        const string nativeView = "example.generated.replies";
        const string webView = "test.startup.webview.view";
        var appState = temporary.GetPath("app-state");
        AppLocalState.EnsureInitialized(appState);
        using (var settings = new ShellStateService(Path.Combine(appState, "shell-state.json")))
            settings.Save(new ShellState { HasInitializedLayout = true,
                ViewPlacements = { [nativeView] = RailPlacement.RightTop, [webView] = RailPlacement.Middle },
                ViewPackageIds = { [nativeView] = "example.generated", [webView] = "test.startup.webview" },
                SelectedRightTopViewId = nativeView, SelectedMiddleViewId = webView });

        var (first, gateway) = await StartDesktopRuntimeAsync(temporary, policy.Paths, policy, TimeProvider.System);
        WebApplication? runtime = first;
        try
        {
            await using var app = await StartReconnectDesktopAsync(temporary, policy.Paths, gateway, "reconnect",
                await WriteStartupWebPackageAsync(temporary));
            var timeout = TimeSpan.FromSeconds(60);
            await app.WaitForOutputAsync(output => output.Contains("reconnect: views ready"), timeout);
            runtime = null;
            await StopDesktopRuntimeAsync(first);
            await app.WaitForOutputAsync(output => output.Contains("reconnect: Send clicked while offline"), timeout);
            await Task.Delay(TimeSpan.FromSeconds(60));
            Assert.False(app.HasExited, app.Diagnostics);
            (runtime, _) = await StartDesktopRuntimeAsync(temporary, policy.Paths, policy, TimeProvider.System,
                gateway.RuntimeUrl.Port, configure: DropSecondInvokeReply);
            await app.WaitForOutputAsync(output => output.Contains("lost Send reply reported as interrupted"), timeout);
            var second = runtime;
            runtime = null;
            await StopDesktopRuntimeAsync(second);
            await app.WaitForOutputAsync(output => output.Contains("reconnect: awaiting changed catalog"), timeout);
            (runtime, _) = await StartDesktopRuntimeAsync(temporary, policy.Paths, policy, TimeProvider.System, gateway.RuntimeUrl.Port,
                client => CommitAsync(client, new(PackageStoreMutationKind.Disable, PackageId: "test.startup.webview")));
            var result = await app.EnsureSuccessAsync(timeout);
            Assert.Contains("reconnect: disabled web view retired; original native draft retained", result.StandardOutput);
            var state = runtime.Services.GetRequiredService<PackageSessionState>().ActiveSession.LoadedPackageMap["example.generated"].StateStore;
            Assert.Equal("offline message", await state.GetValueAsync("reply.1"));
            Assert.Equal("lost reply", await state.GetValueAsync("reply.2"));
            Assert.Equal(2, (await state.ListKeysAsync("reply.")).Count);
            await WaitForAppPackageReleaseAsync(runtime.Services.GetRequiredService<AppProcessPolicySessions>());
        }
        finally
        {
            if (runtime is not null) await StopDesktopRuntimeAsync(runtime);
            await WriteStartupSessionLogsAsync(appState);
        }
    }

    private static void DropSecondInvokeReply(WebApplication runtime)
    {
        var invokes = 0;
        runtime.Use(async (context, next) =>
        {
            if (context.Request.Path != "/api/v1/rpc/app/invoke" || Interlocked.Increment(ref invokes) != 2)
            {
                await next(context);
                return;
            }
            // The real endpoint finishes dispatching and serializing its result.
            // Drop only the resulting reply, before anything reaches the App.
            var original = context.Response.Body;
            context.Response.Body = Stream.Null;
            try
            {
                await next(context);
                context.Abort();
            }
            finally { context.Response.Body = original; }
        });
    }

    [Fact]
    [Trait("Capability", "NativeUI")]
    [Trait("Capability", "Process")]
    public async Task OfflineSendFromGeneratedViewDoesNotReachReenabledTargetOrSurviveQuit()
    {
        using var temporary = TemporaryDirectoryScope.Create("swd");
        using var policy = new ActivePolicyTestContext();
        RuntimeLocalState.EnsureInitialized(policy.Paths.RootPath);
        var (first, gateway) = await StartDesktopRuntimeAsync(temporary, policy.Paths, policy, TimeProvider.System);
        WebApplication? runtime = first;
        const string packageId = "example.generated";
        var timeout = TimeSpan.FromSeconds(60);
        try
        {
            await using var app = await StartReconnectDesktopAsync(temporary, policy.Paths, gateway, "withdraw-send");
            await app.WaitForOutputAsync(output => output.Contains("withdraw: view ready"), timeout);
            runtime = null;
            await StopDesktopRuntimeAsync(first);
            await app.WaitForOutputAsync(output => output.Contains("Send pending before disable"), timeout);

            var (second, connection) = await StartDesktopRuntimeAsync(temporary, policy.Paths, policy, TimeProvider.System,
                gateway.RuntimeUrl.Port, client => CommitAsync(client, new(PackageStoreMutationKind.Disable, PackageId: packageId)));
            runtime = second;
            await app.WaitForOutputAsync(output => output.Contains("withdraw: target retired"), timeout);
            using (var client = new RuntimeManagementClient(() => connection))
                await CommitAsync(client, new(PackageStoreMutationKind.Enable, PackageId: packageId));
            await app.WaitForOutputAsync(output => output.Contains("withdraw: replacement ready"), timeout);
            var state = runtime.Services.GetRequiredService<PackageSessionState>().ActiveSession.LoadedPackageMap[packageId].StateStore;
            Assert.Empty(await state.ListKeysAsync("reply."));

            runtime = null;
            await StopDesktopRuntimeAsync(second);
            Assert.Contains("withdraw: Quit with Send pending", (await app.EnsureSuccessAsync(timeout)).StandardOutput);
            (runtime, _) = await StartDesktopRuntimeAsync(temporary, policy.Paths, policy, TimeProvider.System, gateway.RuntimeUrl.Port);
            var afterQuit = runtime.Services.GetRequiredService<PackageSessionState>().ActiveSession.LoadedPackageMap[packageId].StateStore;
            Assert.Empty(await afterQuit.ListKeysAsync("reply."));
        }
        finally
        {
            if (runtime is not null) await StopDesktopRuntimeAsync(runtime);
            await WriteStartupSessionLogsAsync(temporary.GetPath("app-state"));
        }
    }

    private static async Task<CapturedProcess> StartReconnectDesktopAsync(TemporaryDirectoryScope temporary,
        RuntimePackagePaths paths, RuntimeConnectionInfo gateway, string mode, string? webPackage = null)
    {
        using var client = new RuntimeManagementClient(() => gateway);
        var generated = (await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "sunder-policy-package-path.txt"))).Trim();
        await InstallAsync("native", generated);
        if (webPackage is not null) await InstallAsync("web", webPackage);
        var output = Path.GetDirectoryName((await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "sunder-policy-app-target-path.txt"))).Trim())!;
        var image = OperatingSystem.IsMacOS() ? output : CopyAppWithoutInstallers(temporary, output);
        var start = CreateDesktopStartInfo(temporary, paths, image, gateway, mode);
        if (OperatingSystem.IsMacOS()) start.Environment["HOME"] = temporary.CreateDirectory("home");
        return CapturedProcess.Start(start, 256 * 1024);

        async Task InstallAsync(string name, string source)
        {
            var archive = temporary.GetPath(name + ".sunderpkg");
            await SunderArchive.WriteDeterministicAsync(source, archive);
            var upload = await client.UploadPackageAsync(archive);
            await CommitAsync(client, new(PackageStoreMutationKind.Install, UploadId: upload.UploadId));
        }
    }

    private static async Task CommitAsync(RuntimeManagementClient client, PackageStoreMutationRequest mutation)
    {
        var stage = await client.StagePackageStoreChangesAsync(new([mutation]));
        Assert.True(stage.Success, stage.OperationResult.Message);
        var committed = await client.CommitPackageStoreStageAsync(stage.StageId!, stage.OperationResult);
        Assert.True(committed.Success, string.Join(" | ", committed.Errors));
    }
}
