using System.Text.Json;
using Sunder.App.Services;
using Sunder.Core.TestSupport;
using Xunit;

namespace Sunder.App.Tests;

public sealed partial class AppWebBridgeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PermissionCallsRequireDeclaredCapabilityAndCurrentDocumentInput(bool enabled) =>
        TemporaryDirectoryScope.RunAsync("web-permissions", async scope =>
    {
        var root = scope.RootPath;
        await File.WriteAllTextAsync(Path.Combine(root, "index.html"), "<!doctype html><html></html>");
        await using var server = await AppWebContentServer.StartAsync(root, Target(), default);
        using var view = new TestWebView();
        var publication = new AppPackageGenerationPublication();
        publication.Publish();
        var owner = Guid.NewGuid();
        var pages = new List<Uri>();
        var coordinator = new SystemPermissionCoordinator(new PermissionDispatcher());
        coordinator.Attach(new SystemPermissionPlatform(PermissionDesktop.Windows, root, () => null,
            uri => { pages.Add(uri); return Task.FromResult(true); }, (_, _) => Task.FromResult<bool?>(false)),
            (id, activation, control) => id == "example.web" && owner == activation && control == view.Control
                ? () => true : null);
        await using var bridge = new AppWebBridge(view, server, UnavailableAppWebRpcClient.Instance, EmptyCatalog(root),
            new ExternalBrowserService(), _ => { }, permissions: enabled
                ? new AppPackageSystemPermissions("example.web", owner, publication, coordinator) : null);
        await bridge.EstablishAsync(server.BaseUri);
        var nonce = bridge.SessionNonce;
        var origin = server.Origin.GetLeftPart(UriPartial.Authority);
        var number = 0;
        async Task<JsonElement> Send(string method, object payload)
        {
            view.ClearScripts();
            await bridge.HandleMessageAsync(Request(nonce, origin, $"b_{++number}", "permissions." + method, payload));
            return ReadResponse(view.Scripts.Last());
        }
        var camera = new { permission = "camera" };
        var response = await Send("check", camera);
        if (!enabled)
        {
            Assert.Equal("bridge.method.unknown", response.GetProperty("error").GetProperty("code").GetString());
            Assert.Equal("error", (await Send("settings", camera)).GetProperty("type").GetString());
            Assert.Empty(pages);
            return;
        }
        var result = response.GetProperty("value");
        Assert.Equal("denied", result.GetProperty("status").GetString());
        Assert.Equal("supervisor", result.GetProperty("target").GetProperty("owner").GetString());
        Assert.False(result.GetProperty("setupAcknowledged").GetBoolean());
        Assert.True(result.GetProperty("canOpenSettings").GetBoolean());
        Assert.Equal("error", (await Send("check", new { permission = "5" })).GetProperty("type").GetString());
        Assert.Equal("error", (await Send("request", new { targets = new[] { camera, camera }, afterAccessDenied = false }))
            .GetProperty("type").GetString());
        Assert.Equal("error", (await Send("settings", new { permission = "camera", userInput = true }))
            .GetProperty("type").GetString());
        view.EvaluateScript = _ => Task.FromResult<string?>("false");
        Assert.False((await Send("settings", camera)).GetProperty("value").GetBoolean());
        var background = await Send("request", new { targets = new[] { camera }, afterAccessDenied = true });
        Assert.Equal("denied", background.GetProperty("value")[0].GetProperty("status").GetString());
        Assert.Empty(pages);
        view.EvaluateScript = _ => Task.FromResult<string?>("true");
        Assert.True((await Send("settings", camera)).GetProperty("value").GetBoolean());
        Assert.Contains(nonce, view.Scripts.First(), StringComparison.Ordinal);
        Assert.Equal("ms-settings:privacy-webcam", Assert.Single(pages).OriginalString);

        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        view.EvaluateScript = script => script.StartsWith("window.__sunderTakePermissionInput", StringComparison.Ordinal)
            ? pending.Task : Task.FromResult<string?>("true");
        var late = bridge.HandleMessageAsync(Request(nonce, origin, $"b_{++number}", "permissions.settings", camera));
        Assert.False(late.IsCompleted);
        await bridge.NavigationStartingAsync();
        pending.SetResult("true");
        await late;
        Assert.Single(pages);
    });

    private sealed class PermissionDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }
        public Task InvokeAsync(Func<Task> action) => action();
        public Task<T> InvokeAsync<T>(Func<T> action) => Task.FromResult(action());
        public Task<T> InvokeAsync<T>(Func<Task<T>> action) => action();
    }
}
