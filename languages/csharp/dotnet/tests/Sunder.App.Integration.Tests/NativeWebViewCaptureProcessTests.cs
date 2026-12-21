using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Sunder.Core.TestSupport;
using Xunit;

namespace Sunder.App.Integration.Tests;

[Collection("App/Runtime integration")]
public sealed class NativeWebViewCaptureProcessTests
{
    [LinuxFact]
    [Trait("Capability", "NativeUI")]
    [Trait("Capability", "Process")]
    public Task WebKitGtkCapturesOnlyNativePackagePixelsAndDrainsCallbacksBeforeRetirement()
        => RunAsync("gtk");

    [MacOsFact]
    [Trait("Capability", "NativeUI")]
    [Trait("Capability", "Process")]
    public Task WkWebViewCapturesOnlyNativePackagePixelsAndDrainsCallbacksBeforeRetirement()
        => RunAsync("wkwebview");

    [Fact]
    [Trait("Capability", "NativeUI")]
    [Trait("Capability", "Process")]
    public async Task ExternalNativeTabDrainsAutomationAndPreservesTheDocument()
    {
        // Package documents deliberately forbid frames. Exercise a regular site
        // without weakening that policy or depending on an external website.
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var site = builder.Build();
        site.MapGet("/", () => Results.Content("<!doctype html><title>Parent</title><body>Parent", "text/html"));
        site.MapGet("/child", () => Results.Content("<!doctype html><title>Child</title><body>Child", "text/html"));
        await site.StartAsync();
        await RunAsync("interactive", Assert.Single(site.Urls));
    }

    private static Task RunAsync(string backend, string? site = null)
        // Leave space for WebView2's session and profile paths under the test root.
        => TemporaryDirectoryScope.RunAsync("snc", async temporary =>
        {
            var probe = Path.Combine(AppContext.BaseDirectory, "webview-capture-probe", "Sunder.App.Tests.dll");
            Assert.True(File.Exists(probe), "The owning build did not compile the native browser capture probe.");
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet") { UseShellExecute = false };
            if (site is not null) start.Environment["SUNDER_TEST_FRAME_SITE"] = site;
            foreach (var argument in new[] { "exec", "--runtimeconfig", Path.Combine(AppContext.BaseDirectory, "Sunder.App.Integration.Tests.runtimeconfig.json"),
                         "--depsfile", Path.Combine(AppContext.BaseDirectory, "Sunder.App.Integration.Tests.deps.json"), probe, temporary.RootPath, backend })
                start.ArgumentList.Add(argument);
            await using var process = CapturedProcess.Start(start, 128 * 1024);
            var result = await process.EnsureSuccessAsync(TimeSpan.FromSeconds(150));
            if (backend == "interactive")
            {
                Assert.Contains("captured during shrink and expand", result.StandardOutput, StringComparison.Ordinal);
                Assert.Contains("captured after child navigation", result.StandardOutput, StringComparison.Ordinal);
                Assert.Contains("shared-native-tab; no-package-bridge; automation-canceled; same-document", result.StandardOutput, StringComparison.Ordinal);
                return;
            }
            Assert.Contains("native-pixels; package-only; selected-crop; cancellation-drained; detach-drained", result.StandardOutput, StringComparison.Ordinal);
            Assert.Contains("hosted-package; fixed-document-query; composed-capture; exact-revision", result.StandardOutput, StringComparison.Ordinal);
        });
}
