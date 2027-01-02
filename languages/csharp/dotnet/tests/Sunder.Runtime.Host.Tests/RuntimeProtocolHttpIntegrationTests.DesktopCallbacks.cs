using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Companions;
using Sunder.Core.TestSupport;
using Sunder.Package.Format;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.LocalState;
using Xunit;

namespace Sunder.Runtime.Host.Tests;

public sealed partial class RuntimeProtocolHttpIntegrationTests
{
    [Fact]
    public async Task PortableCallbacks_OnlyTheStartingDesktopSettingsDocumentCanLaunchObserveOrCancel()
    {
        using var temporary = TemporaryDirectoryScope.Create("sunder-portable-callback");
        using var policy = new ActivePolicyTestContext();
        RuntimeLocalState.EnsureInitialized(policy.Paths.RootPath);
        const string id = "example.signin", settings = id + ".settings", handler = "fixture.callback";
        var source = CanonicalPackageTestBuilder.WriteExplodedPackage(temporary.GetPath("source"), id, "1.0.0",
            typeof(PackageSessionOverlayTestPackageModule).Assembly.Location, roles: ["runtime"],
            runtimeRequiredHostCapabilities: ["callbacks.v1", "core.v1", "rpc.v1", "worker-protocol.v2"]);
        File.WriteAllText(Path.Combine(source, "payload/shared/mode.txt"), "v2-desktop-callback");
        PortableTestPackage.Complete(source, true, configure: ui => ui with
        {
            RequiredHostCapabilities = ["callbacks.v1", "core.v1", "views.v1"],
            Views = [ui.Views[0], new(settings, "Settings", "/settings", "middle", false,
                new([], [], [], [], new([], [], [handler])))],
        });
        var archive = temporary.GetPath("signin.sunderpkg");
        await SunderArchive.WriteDeterministicAsync(source, archive);
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var number = ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        await using var server = await PresentationServer(policy, testWorker: true, callbackPort: number);
        var owner = server.Services.GetRequiredService<RuntimeSessionOwner>();
        var callbacks = server.Services.GetRequiredService<PackageCallbackServer>();
        using var client = new RuntimeManagementClient(() => new(server.BaseUri, RuntimeHttpServer.Token), new HttpClientHandler());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = stop.Token;
        try
        {
            owner.MarkReady();
            var installed = await client.ApplyLocalPackageAsync(archive, id, false, false, token);
            Assert.True(installed.Success, installed.Message + " " + string.Join(" | ", installed.Errors));
            var catalog = await client.GetCompanionPackagesAsync(0);
            var package = Assert.Single(catalog.Packages);
            var key = new RuntimeBrowserPresentationKey(catalog.RuntimeInstanceId, catalog.SessionGeneration,
                id, package.Version, package.SourceContentIdentity);
            var page = await client.ReadBrowserPageAsync(new(key, null, 0));
            var services = server.Services.GetRequiredService<CompanionBrowserServices>();
            var connection = Guid.NewGuid();
            var a = Guid.NewGuid();
            var b = Guid.NewGuid();
            var calls = new Dictionary<Guid, int>();
            Task<RuntimeBrowserServiceFrame> Exchange(RuntimeBrowserServiceFrame frame, bool desktop = true)
                => services.ExchangeAsync(new(connection, frame), token, desktop);
            RuntimeBrowserServiceFrame Open(Guid surface, string view = settings)
                => new(surface, "open", 0, default, new(key, page.ProjectionIdentity, 0), view);
            async Task<JsonElement> Call(Guid surface, string operation, object arguments, string kind = "value")
            {
                var body = JsonSerializer.SerializeToUtf8Bytes(new { operation, scope = (string?)null, arguments });
                var call = calls[surface] = calls.GetValueOrDefault(surface) + 1;
                await Exchange(new(surface, "submit", call, body));
                var observe = new RuntimeBrowserServiceFrame(surface, "observe", 0, default);
                var reply = await Exchange(observe);
                Assert.True(CompanionBrowserRules.Matches(observe, reply));
                Assert.Equal((call, kind), (reply.Call, reply.Kind));
                return reply.Data.IsEmpty ? default : JsonElement.Parse(reply.Data.Span);
            }

            await Assert.ThrowsAsync<RuntimeUnavailableException>(() => Exchange(Open(a), desktop: false));
            await Assert.ThrowsAsync<RuntimeUnavailableException>(() => Exchange(Open(a, id + ".main")));
            await Exchange(Open(a));
            await Exchange(Open(b));
            var start = new { callbackHandlerId = handler, parameters = new { serverId = "test" } };
            await Call(a, "callbacks.start", start with { callbackHandlerId = "auth" }, "failed");
            await Call(a, "callbacks.start", new { callbackHandlerId = handler, parameters = new { key = new string('s', 2049) } }, "failed");
            Assert.Equal(0, callbacks.RegisteredHandlerCount);
            var first = await Call(a, "callbacks.start", start);
            var session = new { callbackSessionId = first.GetProperty("callbackSessionId").GetString()! };
            var launch = new { launchUri = first.GetProperty("launchUri").GetString()! };
            Assert.Equal("sunder-callback:" + session.callbackSessionId, launch.launchUri);
            Assert.DoesNotContain("example.invalid", first.GetRawText());
            Assert.Empty(first.GetProperty("message").GetString()!);
            await Call(a, "callbacks.start", start, "failed");
            var other = await Call(b, "callbacks.start", start);
            Assert.NotEqual(session.callbackSessionId, other.GetProperty("callbackSessionId").GetString());
            Assert.Equal(2, callbacks.RegisteredHandlerCount);
            await Call(b, "callbacks.status", session, "failed");
            await Call(b, "callbacks.launch", launch, "failed");
            Assert.False((await Call(b, "callbacks.cancel", session)).GetBoolean());
            await Call(a, "callbacks.launch", new { launchUri = "https://example.invalid/authorize" }, "failed");
            var destination = await Call(a, "callbacks.launch", launch, "launch");
            var uri = destination.GetProperty("uri").GetString()!;
            Assert.StartsWith("https://example.invalid/authorize?state=", uri);
            var state = uri.Split('=')[1];
            Assert.DoesNotContain(state, first.GetRawText());
            await Call(a, "callbacks.launch", launch, "failed");
            await Call(a, "callbacks.status", new { callbackSessionId = state }, "failed");
            using (var lease = owner.State.AcquireLease())
            {
                Assert.Null(owner.Callbacks.GetStatus(lease, id, state));
                Assert.False(owner.Callbacks.Cancel(lease, id, state));
            }
            Assert.Equal(number, callbacks.BaseUri.Port);
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
            using var response = await http.GetAsync(callbacks.GetCallbackUri(state) + "?code=example", token);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            await Eventually.ObserveAsync(async _ => (await Call(a, "callbacks.status", session)).GetProperty("state").GetInt32(),
                value => value == (int)PackageCallbackSessionState.Completed, TimeSpan.FromSeconds(5), cancellationToken: token);
            await Exchange(new(b, "close", 0, default));
            await Eventually.ObserveAsync(_ => ValueTask.FromResult(callbacks.RegisteredHandlerCount),
                count => count == 0, TimeSpan.FromSeconds(5), cancellationToken: token);
            await Exchange(Open(b));
            calls.Remove(b);
            await Call(b, "callbacks.status", new { callbackSessionId = other.GetProperty("callbackSessionId") }, "failed");
            var dismissed = await Call(b, "callbacks.start", start);
            var startCall = calls[b];
            await Call(b, "callbacks.launch", new { launchUri = dismissed.GetProperty("launchUri") }, "launch");
            await Exchange(new(b, "cancel", startCall, default));
            Assert.Equal(0, callbacks.RegisteredHandlerCount);
            var retry = await Call(b, "callbacks.start", start);
            await Exchange(new(b, "cancel", startCall, default));
            Assert.Equal(1, callbacks.RegisteredHandlerCount);
            Assert.True((await Call(b, "callbacks.cancel", new { callbackSessionId = retry.GetProperty("callbackSessionId") })).GetBoolean());
            await Call(b, "callbacks.launch", new { launchUri = retry.GetProperty("launchUri") }, "failed");
            Assert.Equal(0, callbacks.RegisteredHandlerCount);
            await Exchange(new(Guid.Empty, "retire", 0, default));
        }
        finally { await owner.State.ClearActiveSessionAsync(); }
    }
}
