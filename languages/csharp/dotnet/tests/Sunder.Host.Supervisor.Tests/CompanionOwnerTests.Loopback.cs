using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sunder.Companions;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host;
using Xunit;
using static Sunder.Host.Contracts.HostCompanionActions;

namespace Sunder.Host.Supervisor.Tests;

public sealed partial class CompanionOwnerTests
{
    [Fact]
    public async Task BrowserWorkspace_RequiresOwnerLaunchButNoPairingOrRemoteAccess()
    {
        var clock = new CompanionAccessTests.TestClock();
        await WithBrowserAsync(null, async (owner, address) =>
        {
            var endpoint = new Uri(address, CompanionLoopback.WorkspacePath);
            var before = owner.Status();
            await Assert.ThrowsAsync<WebSocketException>(() => LocalSocketAsync(endpoint, Token, CompanionLoopback.WorkspaceProtocol));
            var issued = await ChangeAsync(owner, LaunchBrowser);
            Assert.Null(issued.Status.Identity);
            Assert.Equal(before.OwnerRevision, issued.Status.OwnerRevision);
            var host = CompanionHost.ParseWorkspace(issued.BrowserLink!, out var ticket);
            Assert.Equal(_id, host.Id);
            Assert.Equal(_instance.ToString("N"), host.Route);
            Assert.DoesNotContain(ticket, issued.ToString());
            Assert.DoesNotContain(ticket, owner.Status().ToString());
            Assert.Null(owner.CaptureListener());
            var key = new CompanionKey(RandomNumberGenerator.GetBytes(32));
            var other = new CompanionKey(RandomNumberGenerator.GetBytes(32));
            async Task<CompanionChannel> Open(CompanionKey client, string? code)
            {
                var socket = await LocalSocketAsync(endpoint, Token, CompanionLoopback.WorkspaceProtocol);
                var channel = await CompanionChannel.ConnectAsync(socket, client, host.Fingerprint, Token);
                try
                {
                    await channel.WriteAsync(code is null ? new byte[] { 2 } : new byte[] { 1 }.Concat(Convert.FromHexString(code)).ToArray(), Token);
                    Assert.Equal(_id, new Guid(await channel.ReadAsync(Token, 16), true));
                    return channel;
                }
                catch { channel.Dispose(); throw; }
            }
            await DisconnectedAsync(() => Open(key, null));
            await DisconnectedAsync(() => Open(key, new('0', 64)));
            clock.AdvanceMonotonicTime();
            await DisconnectedAsync(() => Open(key, ticket));
            CompanionHost.ParseWorkspace((await ChangeAsync(owner, LaunchBrowser)).BrowserLink!, out ticket);
            var superseded = ticket;
            CompanionHost.ParseWorkspace((await ChangeAsync(owner, LaunchBrowser)).BrowserLink!, out ticket);
            await DisconnectedAsync(() => Open(key, superseded));
            using var first = await Open(key, ticket);
            await DisconnectedAsync(() => Open(other, ticket));
            await DisconnectedAsync(() => Open(other, null));
            using var resumed = await Open(key, null);
            Assert.False(await CompanionPresence.RuntimeReadyAsync(resumed, Token));
            await DisconnectedAsync(() => DesktopRuntime.ConnectAsync(resumed, 0, Token));
            using var settings = await Open(key, null);
            await DisconnectedAsync(() => DesktopPreferences.LoadAsync(settings, Token));
            Assert.Empty(owner.Status().Devices);
            Assert.Empty(_vault.Values);
            var next = await ChangeAsync(owner, LaunchBrowser);
            CompanionHost.ParseWorkspace(next.BrowserLink!, out var replacement);
            using var current = await Open(other, replacement);
            await DisconnectedAsync(() => first.ReadAsync(Token));
            await DisconnectedAsync(() => Open(key, null));
            Assert.False(await CompanionPresence.RuntimeReadyAsync(current, Token));
        }, clock);
    }

    [Fact]
    public async Task LocalBrowser_RequiresOpenAccessExactOriginAndAnIsolatedUpgrade()
    {
        Assert.Equal(new Uri(HostListenUrlValidator.DefaultListenUrl).Authority, CompanionLoopback.Endpoint.Authority);
        await WithBrowserAsync(null, async (owner, address) =>
        {
            Task Reject(string? origin, string protocol = CompanionLoopback.Protocol, string? path = null,
                string? header = null, string value = "test")
                => Assert.ThrowsAsync<WebSocketException>(async () =>
                {
                    using var socket = new ClientWebSocket();
                    socket.Options.Proxy = null;
                    if (origin is not null) socket.Options.SetRequestHeader("Origin", origin);
                    if (header is not null) socket.Options.SetRequestHeader(header, value);
                    socket.Options.AddSubProtocol(protocol);
                    await socket.ConnectAsync(path is null ? address : new Uri(address, path), Token);
                });

            var origin = CompanionOrigin.Current;
            await Reject(origin);
            await ChangeAsync(owner, Provision);
            await Reject(null);
            await Reject("null");
            await Reject(origin + ".elsewhere.invalid");
            await Reject(origin + "/");
            await Reject(origin, CompanionRelayProtocol.Protocol);
            await Reject(origin, path: address.AbsolutePath + "?name=host");
            await Reject(origin, path: address.AbsolutePath + "/");
            await Reject(origin, header: "Host", value: "localhost:" + address.Port);
            await Reject(origin, header: "Authorization", value: "Bearer test");
            await Reject(origin, header: "Cookie", value: "test=1");
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
            {
                BaseAddress = new UriBuilder(address) { Scheme = "http" }.Uri,
            };
            client.DefaultRequestHeaders.Add("Origin", origin);
            using var plain = await client.GetAsync(address.AbsolutePath, Token);
            Assert.Equal(HttpStatusCode.NotFound, plain.StatusCode);
            Assert.Empty(await plain.Content.ReadAsByteArrayAsync(Token));
            using var admin = await client.GetAsync("/api/host/v1/companions/" + _instance, Token);
            Assert.Equal(HttpStatusCode.Forbidden, admin.StatusCode);
            using var pending = await LocalSocketAsync(address, Token);
            await ChangeAsync(owner, Close);
            await Reject(origin);
            await ChangeAsync(owner, Open);
            await DisconnectedAsync(() => pending.ReceiveAsync(new ArraySegment<byte>(new byte[1]), Token));
            Assert.Empty(owner.Status().Devices);
        });
    }

    [Fact]
    [Trait("Capability", "Process")]
    public async Task LocalBrowser_UsesPinnedPairingAndTheSameRuntimeWhileTheRelayIsUnavailable()
    {
        var hostRoot = Path.Combine(_root, "worker-host");
        using var lifecycle = new HostLifecycleStore(hostRoot);
        await using var worker = new RuntimeWorkerCoordinator(typeof(RuntimeHostStartupOptions).Assembly.Location,
            Path.Combine(hostRoot, "connection", "worker.json"), TimeSpan.FromSeconds(30),
            lifecycle, runtimeStateRoot: Path.Combine(_root, "runtime"));
        await worker.ReconcileStartupAsync(Token);
        var active = Assert.IsType<RuntimeWorkerConnection>(worker.GetWorkerConnection());
        using var local = new RuntimeManagementClient(() => active.ConnectionInfo,
            RuntimeIpcHttpMessageHandlerFactory.Create(active.Endpoint));
        await WithBrowserAsync(worker, async (owner, address) =>
        {
            await ChangeAsync(owner, Provision);
            Assert.False(owner.Status().RelayReady);
            var invited = await ChangeAsync(owner, Invite);
            using var link = CompanionInvitation.ParseLink(invited.InvitationLink!);
            var key = new CompanionKey(RandomNumberGenerator.GetBytes(32));
            var other = new CompanionKey(RandomNumberGenerator.GetBytes(32));
            var profiles = new NativeCompanionProfiles(Directory.CreateDirectory(Path.Combine(_root, "client")).FullName, _vault);
            var direct = new CompanionConnections(profiles, (_, _) => throw new InvalidOperationException("Unexpected relay"),
                token => LocalSocketAsync(address, token));
            var elsewhere = new RememberedHost("Elsewhere", new(link.Host with { Fingerprint = other.Fingerprint },
                Guid.NewGuid()), key.Fingerprint);
            Assert.Null(await direct.FindLocalAsync([elsewhere], Token));
            var here = new RememberedHost("Here", new(link.Host, Guid.NewGuid()), key.Fingerprint);
            Assert.Same(here, await direct.FindLocalAsync([elsewhere, here], Token));
            await Assert.ThrowsAsync<InvalidDataException>(() => direct.ConnectAsync(here, Token));
            using var wrong = await LocalSocketAsync(address, Token);
            await Assert.ThrowsAnyAsync<IOException>(() => CompanionChannel.ConnectAsync(wrong, key, other.Fingerprint, Token));
            Assert.Null(owner.Status().Pending);
            var pair = CompanionPairing.PairAsync(await LocalSocketAsync(address, Token), key, link, "Local browser",
                (_, _) => Task.CompletedTask, Token);
            while (owner.Status().Pending is null)
            {
                if (pair.IsCompleted) await pair;
                await Task.Delay(10, Token);
            }
            Assert.Empty(owner.Status().Devices);
            Assert.False(pair.IsCompleted);
            var pending = owner.Status().Pending!;
            Assert.Equal(key.Fingerprint, pending.DeviceFingerprint);
            await owner.ApplyAsync(new(_id, owner.Status().OwnerRevision, Approve, pending), Token);
            var (profile, channel) = await pair;
            var device = Assert.Single(owner.Status().Devices);
            Assert.False(device.ManagePackages || device.ManageStacks);
            Assert.Equal(profile.DeviceId, device.DeviceId);
            await using var browser = new CompanionApplicationClient(channel);
            var current = await browser.ReadNavigationAsync(Token);
            var selection = new RuntimeShellNavigation(Middle: new("notes", "draft"), PrimaryViewId: "draft");
            var edit = new RuntimeShellNavigationUpdate(current.RuntimeInstanceId, current.Revision, Guid.NewGuid(), selection);
            await browser.UpdateNavigationAsync(edit, Token);
            Assert.Equal(selection, (await local.GetShellNavigationAsync(Token)).Navigation);
            async Task<CompanionChannel> Resume(CompanionProfile saved)
                => await CompanionPairing.ReconnectAsync(await LocalSocketAsync(address, Token), key, saved, Token);
            await DisconnectedAsync(() => Resume(profile with { Host = profile.Host with { Id = Guid.NewGuid() } }));
            using var second = await Resume(profile);
            Assert.True(await CompanionPresence.RuntimeReadyAsync(second, Token));
            using (var paired = await Resume(profile))
                await DisconnectedAsync(() => DesktopRuntime.ConnectAsync(paired, worker.GetStatus().DeploymentGeneration, Token));
            await owner.ApplyAsync(new(_id, owner.Status().OwnerRevision, Revoke, DeviceId: profile.DeviceId), Token);
            await DisconnectedAsync(() => second.ReadAsync(Token));
            await DisconnectedAsync(() => Resume(profile));
            Assert.Equal(selection, (await local.GetShellNavigationAsync(Token)).Navigation);
        });
    }

    private static async Task DisconnectedAsync(Func<Task> operation)
    {
        var error = await Record.ExceptionAsync(operation);
        Assert.True(error is WebSocketException or IOException, $"Unexpected result: {error}");
    }

    private static async Task<WebSocket> LocalSocketAsync(Uri address, CancellationToken token,
        string protocol = CompanionLoopback.Protocol, string? origin = null)
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.Proxy = null;
            socket.Options.SetRequestHeader("Origin", origin ?? CompanionOrigin.Current);
            socket.Options.AddSubProtocol(protocol);
            await socket.ConnectAsync(address, token);
            Assert.Equal(protocol, socket.SubProtocol);
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    private async Task WithBrowserAsync(RuntimeWorkerCoordinator? worker, Func<CompanionOwner, Uri, Task> run, TimeProvider? clock = null)
    {
        var tunnel = new CompanionTunnel(() => worker?.GetWorkerConnection() is not null,
            (_, _) => throw new WebSocketException(), workers: worker);
        await using var owner = new CompanionOwner(_id, _instance, () => new(_root, _id, _vault), clock, tunnel, localBrowser: true);
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton(owner);
        await using var app = builder.Build();
        app.UseCompanionLoopback();
        app.MapCompanionOwner(_instance);
        await app.StartAsync(Token);
        try
        {
            var uri = new UriBuilder(Assert.Single(app.Urls)) { Scheme = "ws", Path = CompanionLoopback.Path };
            await run(owner, uri.Uri);
        }
        finally { await app.StopAsync(Token); }
    }
}
