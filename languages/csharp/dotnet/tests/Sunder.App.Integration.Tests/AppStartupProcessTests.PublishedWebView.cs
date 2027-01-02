using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Sunder.App.Services;
using Sunder.Core.TestSupport;
using Sunder.Package.Format;
using Sunder.Runtime.Host.Services;
using Xunit;

namespace Sunder.App.Integration.Tests;

public sealed partial class AppStartupProcessTests
{
    [WindowsFact]
    [Trait("Category", "PublishedApp")]
    [Trait("Prerequisite", "Node")]
    [Trait("Capability", "NativeUI")]
    [Trait("Capability", "Process")]
    public Task PublishedWindowsAppRendersReactStarterAndShowsOriginalBrowserInitializationFailure()
        => TemporaryDirectoryScope.RunAsync("swv", async temporary =>
        {
            var starter = await PreparePublishedStarterAsync(temporary);
            await RunNormalStartupAsync(temporary, installed: false, starter);
        }, TemporaryDirectoryScopeOptions.Default with
        {
            DeleteDirectory = static (root, token) =>
            {
                // The installed Node runtime seals its ACLs, including permission to clear ReadOnly.
                var paths = new RuntimePackagePaths(Path.Combine(root, "runtime"));
                ExecutionRuntimeRootFileSystem.DeleteOwnedTree(paths.ExecutionRuntimeStoreRootPath);
                return TemporaryDirectoryScopeOptions.Default.DeleteDirectory(root, token);
            },
        });

    private sealed record PublishedStarter(string Image, string Package);

    private static async Task<PublishedStarter> PreparePublishedStarterAsync(TemporaryDirectoryScope temporary)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Sunder.Core.slnx"))) root = root.Parent;
        if (root is null) throw new DirectoryNotFoundException("The Windows publish test requires the Core source checkout.");

        var rid = RuntimeInformation.RuntimeIdentifier;
        var image = temporary.GetPath("publish");
        await RunAsync(root.FullName, Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            "publish", "languages/csharp/dotnet/host/Sunder.App/Sunder.App.csproj", "-c", "Release", "-r", rid,
            "--self-contained", "true", "-p:PublishSingleFile=false", "-p:ContinuousIntegrationBuild=true",
            "-p:RestoreLockedMode=false", $"-p:NuGetLockFilePath=obj/packages.{rid}.lock.json",
            "--artifacts-path", temporary.GetPath("build"), "--disable-build-servers", "-o", image);

        using var deps = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(image, "Sunder.App.deps.json")));
        var target = deps.RootElement.GetProperty("runtimeTarget").GetProperty("name").GetString()!;
        var webView2 = Assert.Single(deps.RootElement.GetProperty("targets").GetProperty(target).EnumerateObject(),
            dependency => dependency.Name.StartsWith("Microsoft.Web.WebView2/", StringComparison.Ordinal));
        Assert.True(webView2.Value.GetProperty("native").TryGetProperty($"runtimes/{rid}/native/WebView2Loader.dll", out _));
        Assert.True(File.Exists(Path.Combine(image, "WebView2Loader.dll")));

        // Exercise the published authoring tools used by Package Maker. Keep
        // developer npm settings and unpublished checkout packages out of this consumer.
        var npm = Path.Combine(root.FullName, "scripts", "npm-command.mjs");
        var config = await temporary.WriteAllTextAsync("npmrc", "@younics:registry=https://registry.npmjs.org/\n");
        var project = temporary.GetPath("starter");
        await RunAsync(temporary.RootPath, "node", npm, "--userconfig", config, "exec", "--yes",
            "--package", "@younics/create-sunder-package@1.1.0", "--", "create-sunder-package", "--preset", "react-node",
            "--language", "ts", "--package-id", "test.startup.react", "--package-name", "Windows starter", "--output", project);
        await RunAsync(project, "node", npm, "--userconfig", config, "install", "--no-audit", "--no-fund",
            "@younics/sunder-sdk@1.1.1", "@younics/sunder-package-tool@1.1.0");
        await RunAsync(project, "node", npm, "--userconfig", config, "run", "sunder:dev:once");
        return new(image, Path.Combine(project, "dist", "sunder-dev"));

        static async Task RunAsync(string directory, string executable, params string[] arguments)
        {
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = directory };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            await using var process = CapturedProcess.Start(start);
            await process.EnsureSuccessAsync(TimeSpan.FromMinutes(10));
        }
    }

    private static async Task ExercisePublishedStarterAsync(TemporaryDirectoryScope temporary, IServiceProvider runtime, ProcessStartInfo start)
    {
        using var setup = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var installed = await runtime.GetRequiredService<ExecutionRuntimeManagementService>().EnsureAsync(
            new(new(SunderPackageFormat.NodeExecutionRuntimeId, ">=24.18.1 <25.0.0", SunderPackageFormat.NodeWorkerModuleAbi)), setup.Token);
        Assert.True(installed.Success, installed.Message);

        start.Environment["SUNDER_TEST_STARTUP_WEBVIEW"] = "react";
        await using (var app = CapturedProcess.Start(start, 256 * 1024))
        {
            var result = await WindowsWebViewBrowserProcess.EnsureSuccessAndExitAsync(app, TimeSpan.FromSeconds(100));
            Assert.Contains("Hello from Windows starter: Sunder App", result.StandardOutput);
        }
        // Exercise failure before the first await in CreateEnvironmentAsync, while the
        // native child is still attaching. The real shared data path is one character
        // over its supported limit; the package profile is still within its own limit.
        var sharedDataSuffix = Path.Combine("webview-engines", Guid.Empty.ToString("N"));
        var maximum = AppWebViewProfile.WindowsMaximumSharedUserDataPathLength;
        var longState = temporary.GetPath("early-app").PadRight(maximum - sharedDataSuffix.Length, 'x');
        Assert.Equal(maximum + 1, Path.Combine(longState, sharedDataSuffix).Length);
        start.Environment.Remove("WEBVIEW2_USER_DATA_FOLDER");
        var earlyFailure = await RunFailedStarterAsync(longState);
        Assert.Contains(nameof(PathTooLongException), earlyFailure.StandardError);
        Assert.Contains("WindowsBrowserEngine.CreateEnvironmentAsync", earlyFailure.StandardError);

        // WebView2 itself rejects this regular file as its data directory. Some
        // runtimes return an environment first and report the error creating its controller.
        var failedState = temporary.GetPath("failed-app");
        AppLocalState.EnsureInitialized(failedState);
        var blockedData = Path.Combine(failedState, "webview-engines");
        await File.WriteAllTextAsync(blockedData, "Not a directory.");
        start.Environment["WEBVIEW2_USER_DATA_FOLDER"] = blockedData;
        var nativeFailure = await RunFailedStarterAsync(failedState);
        Assert.Contains("Microsoft.Web.WebView2.Core.CoreWebView2Environment.Create", nativeFailure.StandardError);

        async Task<CapturedProcessResult> RunFailedStarterAsync(string state)
        {
            await WaitForAppPackageReleaseAsync(runtime.GetRequiredService<AppProcessPolicySessions>());
            start.Environment[AppLocalState.StateRootEnvironmentVariable] = state;
            start.Environment["SUNDER_TEST_STARTUP_WEBVIEW"] = "browser-failure";
            try
            {
                await using var failed = CapturedProcess.Start(start, 256 * 1024);
                var result = await failed.EnsureSuccessAsync(TimeSpan.FromSeconds(100));
                Console.WriteLine(result.CombinedOutput);
                Assert.Contains("Visible browser initialization error:", result.StandardOutput);
                Assert.DoesNotContain("WindowsBrowserEngine.Reparent", result.CombinedOutput);
                Assert.DoesNotContain("Invalid window handle", result.CombinedOutput, StringComparison.OrdinalIgnoreCase);
                return result;
            }
            finally { await WriteStartupSessionLogsAsync(state); }
        }
    }
}
