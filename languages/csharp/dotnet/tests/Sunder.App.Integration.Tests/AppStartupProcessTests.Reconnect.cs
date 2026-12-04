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
            var generated = (await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "sunder-policy-package-path.txt"))).Trim();
            using (var client = new RuntimeManagementClient(() => gateway))
            {
                foreach (var (id, source) in new[] { ("native", generated), ("web", await WriteStartupWebPackageAsync(temporary)) })
                {
                    var archive = temporary.GetPath(id + ".sunderpkg");
                    await SunderArchive.WriteDeterministicAsync(source, archive);
                    var upload = await client.UploadPackageAsync(archive);
                    await CommitAsync(client, new(PackageStoreMutationKind.Install, UploadId: upload.UploadId));
                }
            }
            var output = Path.GetDirectoryName((await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "sunder-policy-app-target-path.txt"))).Trim())!;
            var image = OperatingSystem.IsMacOS() ? output : CopyAppWithoutInstallers(temporary, output);
            var start = CreateDesktopStartInfo(temporary, policy.Paths, image, gateway, "reconnect");
            if (OperatingSystem.IsMacOS()) start.Environment["HOME"] = temporary.CreateDirectory("home");
            await using var app = CapturedProcess.Start(start, 256 * 1024);
            var timeout = TimeSpan.FromSeconds(60);
            await app.WaitForOutputAsync(output => output.Contains("reconnect: views ready"), timeout);
            runtime = null;
            await StopDesktopRuntimeAsync(first);
            await app.WaitForOutputAsync(output => output.Contains("reconnect: Send clicked while offline"), timeout);
            await Task.Delay(TimeSpan.FromSeconds(60));
            Assert.False(app.HasExited, app.Diagnostics);
            (runtime, _) = await StartDesktopRuntimeAsync(temporary, policy.Paths, policy, TimeProvider.System, gateway.RuntimeUrl.Port);
            await app.WaitForOutputAsync(output => output.Contains("Send and fresh subscription completed"), timeout);
            var state = runtime.Services.GetRequiredService<PackageSessionState>().ActiveSession.LoadedPackageMap["example.generated"].StateStore;
            Assert.Equal("offline message", await state.GetValueAsync("reply.1"));
            Assert.Null(await state.GetValueAsync("reply.2"));
            var second = runtime;
            runtime = null;
            await StopDesktopRuntimeAsync(second);
            await app.WaitForOutputAsync(output => output.Contains("reconnect: awaiting changed catalog"), timeout);
            (runtime, _) = await StartDesktopRuntimeAsync(temporary, policy.Paths, policy, TimeProvider.System, gateway.RuntimeUrl.Port,
                client => CommitAsync(client, new(PackageStoreMutationKind.Disable, PackageId: "test.startup.webview")));
            var result = await app.EnsureSuccessAsync(timeout);
            Assert.Contains("reconnect: disabled web view retired; original native draft retained", result.StandardOutput);
            await WaitForAppPackageReleaseAsync(runtime.Services.GetRequiredService<AppProcessPolicySessions>());
        }
        finally
        {
            if (runtime is not null) await StopDesktopRuntimeAsync(runtime);
            await WriteStartupSessionLogsAsync(appState);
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
