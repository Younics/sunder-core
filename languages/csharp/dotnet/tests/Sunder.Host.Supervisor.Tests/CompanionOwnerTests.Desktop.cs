using System.Net;
using System.Security.Cryptography;
using Sunder.Companions;
using Sunder.Core.TestSupport;
using Sunder.Host.Contracts;
using Sunder.Runtime.Host;
using Xunit;
using static Sunder.Host.Contracts.HostCompanionActions;

namespace Sunder.Host.Supervisor.Tests;

public sealed partial class CompanionOwnerTests
{
    private static DesktopAssets Shell(params string[] extra)
    {
        string[] names = ["index.html", "desktop.js", "launch.js", "profiles.js", "surface.js", "scanner.js",
            "presentation.html", "shell.css", "icons/192.png", "_content/Avalonia.Browser/avalonia.js",
            "_content/Avalonia.Browser/storage.js", "_framework/dotnet.js", "_framework/Sunder.Browser.abc.wasm", .. extra];
        return new(names.Select(n => "Desktop/" + n), _ => new MemoryStream("installed"u8.ToArray()));
    }

    private async Task<CompanionChannel> OpenDesktopAsync(CompanionHost host, int port, CompanionKey client,
        byte[]? ticket = null, string? origin = null, string protocol = CompanionLoopback.DesktopProtocol)
    {
        var socket = await LocalSocketAsync(CompanionLoopback.DesktopEndpoint(port), Token, protocol,
            origin ?? CompanionHost.DesktopOrigin(port));
        var channel = await CompanionChannel.ConnectAsync(socket, client, host.Fingerprint, Token);
        try
        {
            await channel.WriteAsync(CompanionLoopback.DesktopProof(host, ticket), Token);
            Assert.Equal(_id, new Guid(await channel.ReadAsync(Token, 16), true));
            return channel;
        }
        catch { channel.Dispose(); throw; }
    }

    [Fact]
    public async Task Desktop_OnlyServesTheEmbeddedShellOnItsOwnLoopbackOrigin()
    {
        foreach (var name in new[] { "other.html", "worker.js", "_framework/other.js", "_framework/../x.wasm", "desktop.js" })
            Assert.ThrowsAny<Exception>(() => Shell(name));
        await using var missing = Create();
        await Assert.ThrowsAsync<CompanionControlConflictException>(() => ChangeAsync(missing, LaunchDesktop));
        await using var owner = new CompanionOwner(_id, _instance, () => throw new InvalidOperationException(),
            desktopAssets: Shell());
        var issued = await ChangeAsync(owner, LaunchDesktop);
        var host = CompanionHost.ParseDesktop(issued.BrowserLink!, out var port, out var ticket);
        Assert.Equal(_id, host.Id);
        Assert.Equal(_instance.ToString("N"), host.Route);
        Assert.DoesNotContain(ticket, issued.ToString());
        var origin = CompanionHost.DesktopOrigin(port);
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
            { BaseAddress = new(origin) };
        using var root = await http.GetAsync("/", Token);
        Assert.Equal("installed", await root.Content.ReadAsStringAsync(Token));
        Assert.Equal("text/html", root.Content.Headers.ContentType!.MediaType);
        Assert.True(root.Headers.CacheControl!.NoStore);
        Assert.False(root.Headers.Contains("Access-Control-Allow-Origin"));
        var policy = Assert.Single(root.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("frame-ancestors 'none'", policy);
        Assert.Contains("worker-src 'none'", policy);
        Assert.Contains(CompanionLoopback.DesktopEndpoint(port).AbsoluteUri, policy);
        using var frame = await http.GetAsync("/presentation.html", Token);
        Assert.Contains("sandbox allow-scripts", Assert.Single(frame.Headers.GetValues("Content-Security-Policy")));
        using var wasm = await http.GetAsync("/_framework/Sunder.Browser.abc.wasm", Token);
        Assert.Equal("application/wasm", wasm.Content.Headers.ContentType!.MediaType);
        async Task Reject(string path, string? header = null, string value = "test", HttpMethod? method = null)
        {
            using var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
            if (header is not null) request.Headers.Add(header, value);
            using var reply = await http.SendAsync(request, Token);
            Assert.Equal(HttpStatusCode.NotFound, reply.StatusCode);
            Assert.Empty(await reply.Content.ReadAsByteArrayAsync(Token));
        }
        foreach (var path in new[] { "/index.html", "/worker.js", "/companion-origin.txt", "/api/host/handshake",
                     "/desktop.js?x", "/Desktop.js", "/_framework/", "/assets/main.js", "/companion/v1/desktop" })
            await Reject(path);
        await Reject("/", "Host", "localhost:" + port);
        await Reject("/", "Origin", CompanionOrigin.Current);
        await Reject("/", "Authorization", "Bearer test");
        await Reject("/", "Cookie", "test=1");
        await Reject("/desktop.js", "Service-Worker", "script");
        await Reject("/", method: HttpMethod.Post);
        await Reject("/", method: HttpMethod.Options);
        await Reject("/", method: HttpMethod.Head);

        // The isolated browser routes HTTP proxy traffic here. Even an
        // absolute URI for a real asset on the right port must be rejected.
        foreach (var target in new[] { $"GET {origin}/desktop.js", "CONNECT example.invalid:443" })
        {
            using var socket = new System.Net.Sockets.TcpClient();
            await socket.ConnectAsync(IPAddress.Loopback, port, Token);
            using var stream = socket.GetStream();
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
                $"{target} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: close\r\n\r\n"), Token);
            using var response = new StreamReader(stream);
            Assert.StartsWith("HTTP/1.1 4", await response.ReadLineAsync(Token));
        }
    }

    [Fact]
    public async Task Desktop_PinsTheOwnerAndRouteAndRetiresTheListenerOnReplacement()
    {
        var clock = new CompanionAccessTests.TestClock();
        await using var owner = new CompanionOwner(_id, _instance, () => throw new InvalidOperationException(),
            clock, new(() => false, (_, _) => throw new InvalidOperationException()), desktopAssets: Shell());
        var key = new CompanionKey(RandomNumberGenerator.GetBytes(32));
        var other = new CompanionKey(RandomNumberGenerator.GetBytes(32));
        var initial = owner.Status();
        var launchId = Guid.Empty;
        async Task<(CompanionHost Host, int Port, byte[] Ticket)> Launch()
        {
            var reply = await ChangeAsync(owner, LaunchDesktop);
            launchId = Assert.IsType<Guid>(reply.DesktopLaunchId);
            Assert.NotEqual(Guid.Empty, launchId);
            Assert.Equal(initial.OwnerRevision, reply.Status.OwnerRevision);
            Assert.Empty(reply.Status.Devices);
            Assert.Null(reply.Status.Identity);
            var host = CompanionHost.ParseDesktop(reply.BrowserLink!, out var port, out var ticket);
            return (host, port, Convert.FromHexString(ticket));
        }
        Task<CompanionChannel> Open(CompanionHost host, int port, CompanionKey client, byte[]? ticket,
            string? origin = null, string protocol = CompanionLoopback.DesktopProtocol)
            => OpenDesktopAsync(host, port, client, ticket, origin, protocol);
        var expired = await Launch();
        var expiredId = launchId;
        var waiting = owner.DesktopHandoffAsync(expiredId, false, Token);
        clock.AdvanceMonotonicTime();
        await DisconnectedAsync(() => Open(expired.Host, expired.Port, key, expired.Ticket));
        var (host, port, ticket) = await Launch();
        await Assert.ThrowsAsync<CompanionControlConflictException>(() => waiting);
        await Assert.ThrowsAsync<CompanionControlConflictException>(() => owner.DesktopHandoffAsync(expiredId, true, Token));
        var authenticated = owner.DesktopHandoffAsync(launchId, false, Token);
        await DisconnectedAsync(() => Open(host, port, key, ticket, CompanionOrigin.Current));
        await DisconnectedAsync(() => Open(host, port, key, ticket, protocol: CompanionLoopback.WorkspaceProtocol));
        await DisconnectedAsync(() => Open(host with { Route = new string('1', 32) }, port, key, ticket));
        await DisconnectedAsync(() => Open(host with { Id = Guid.NewGuid() }, port, key, ticket));
        await DisconnectedAsync(() => Open(host with { Fingerprint = other.Fingerprint }, port, key, ticket));
        await DisconnectedAsync(() => Open(host, port, key, null));
        Assert.False(authenticated.IsCompleted);
        using var active = await Open(host, port, key, ticket);
        await authenticated;
        await DisconnectedAsync(() => Open(host, port, other, null));
        await DisconnectedAsync(() => Open(host, port, key, ticket));
        using var retry = await Open(host, port, key, null);
        Assert.False((await DesktopRuntime.ConnectAsync(retry, null, Token)).Ready);
        var next = await Launch();
        Assert.NotEqual(port, next.Port);
        Assert.NotEqual(host.Fingerprint, next.Host.Fingerprint);
        await DisconnectedAsync(() => active.ReadAsync(Token));
        await DisconnectedAsync(() => Open(host, port, key, null));
        await DisconnectedAsync(() => Open(next.Host, next.Port, key, ticket));
        using var current = await Open(next.Host, next.Port, other, next.Ticket);
        Assert.False((await DesktopRuntime.ConnectAsync(current, null, Token)).Ready);
        await owner.DesktopHandoffAsync(launchId, false, Token);
        await owner.DesktopHandoffAsync(launchId, true, Token);
        await DisconnectedAsync(() => Open(next.Host, next.Port, other, null));
        Assert.Null(owner.CaptureListener());
    }

    [Fact]
    public async Task Desktop_OnlyItsLiveLauncherReceivesWindowRequestsAndLossRetiresTheSession()
    {
        var clock = new ManualTimeProvider();
        await using var owner = new CompanionOwner(_id, _instance, () => throw new InvalidOperationException(),
            clock, desktopAssets: Shell());
        var launch = await ChangeAsync(owner, LaunchDesktop);
        var id = launch.DesktopLaunchId!.Value;
        var host = CompanionHost.ParseDesktop(launch.BrowserLink!, out var port, out var ticket);
        var key = new CompanionKey(RandomNumberGenerator.GetBytes(32));
        using var active = await OpenDesktopAsync(host, port, key, Convert.FromHexString(ticket));
        async Task Show(DesktopPanel panel)
        {
            using var channel = await OpenDesktopAsync(host, port, key);
            await DesktopRuntime.ShowAsync(channel, panel, Token);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => Show(DesktopPanel.Devices));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var pipe = new System.IO.Pipelines.Pipe();
        await using var output = pipe.Writer.AsStream();
        await using var input = pipe.Reader.AsStream();
        await Assert.ThrowsAsync<CompanionControlConflictException>(() => owner.AttachDesktopAsync(Guid.NewGuid(), output, Token));
        var attached = owner.AttachDesktopAsync(id, output, stop.Token);
        var header = new byte[16];
        await input.ReadExactlyAsync(header, Token);
        Assert.Equal(id, new Guid(header, bigEndian: true));
        await Assert.ThrowsAsync<CompanionControlConflictException>(() => owner.AttachDesktopAsync(id, output, Token));
        foreach (byte[] bytes in new byte[][] { [DesktopRuntime.Show, 0], [DesktopRuntime.Show, 1, 1], [DesktopRuntime.Show, 4] })
        {
            using var malformed = await OpenDesktopAsync(host, port, key);
            await malformed.WriteAsync(bytes, Token);
            await DisconnectedAsync(() => malformed.ReadAsync(Token));
        }
        foreach (var panel in Enum.GetValues<DesktopPanel>())
        {
            await Show(panel);
            await input.ReadExactlyAsync(header.AsMemory(0, 1), Token);
            Assert.Equal(panel.ToString(), ((HostDesktopWindow)header[0]).ToString());
            await Assert.ThrowsAsync<InvalidOperationException>(() => Show(panel));
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attached);
        await DisconnectedAsync(() => active.ReadAsync(Token));
        await DisconnectedAsync(() => OpenDesktopAsync(host, port, key));
        await Assert.ThrowsAsync<CompanionControlConflictException>(() => owner.DesktopHandoffAsync(id, false, Token));
        Assert.Empty(owner.Status().Devices);
    }

    [Fact]
    public async Task Desktop_ExpiresAnUnusedListenerEvenAfterHttpTrafficAndCancelledConfirmation()
    {
        var clock = new ManualTimeProvider();
        await using var owner = new CompanionOwner(_id, _instance, () => throw new InvalidOperationException(),
            clock, desktopAssets: Shell());
        var reply = await ChangeAsync(owner, LaunchDesktop);
        var id = reply.DesktopLaunchId!.Value;
        CompanionHost.ParseDesktop(reply.BrowserLink!, out var port, out _);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false })
            { BaseAddress = new(CompanionHost.DesktopOrigin(port)) };
        using var cancel = new CancellationTokenSource();
        var abandoned = owner.DesktopHandoffAsync(id, false, cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        var waiting = owner.DesktopHandoffAsync(id, false, Token);
        clock.Advance(TimeSpan.FromSeconds(119));
        Assert.Equal("installed", await http.GetStringAsync("/", Token));
        Assert.False(waiting.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<CompanionControlConflictException>(() => waiting);
        await owner.DesktopHandoffAsync(id, true, Token);
        Assert.Equal(0, clock.PendingTimerCount);
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("/", Token));
    }

    [Fact]
    public async Task Desktop_OnlyRestoresValidatedPreferencesForTheSameHostAndRevision()
    {
        var store = new DesktopPreferenceStore(_root, _id);
        var key = new CompanionKey(RandomNumberGenerator.GetBytes(32));
        var text = new CompanionLayout("This computer", [new("example", "example.chat")],
            RandomNumberGenerator.GetBytes(18 * 1024), [new(new("example", "example.chat"), "middle")],
            new(256, 320), true, true, true).Serialize();
        Guid revision;
        await using (var owner = new CompanionOwner(_id, _instance, () => throw new InvalidOperationException(),
            desktopAssets: Shell(), desktopPreferences: store))
        {
            var link = (await ChangeAsync(owner, LaunchDesktop)).BrowserLink!;
            var host = CompanionHost.ParseDesktop(link, out var port, out var ticket);
            using (var initial = await OpenDesktopAsync(host, port, key, Convert.FromHexString(ticket)))
            {
                Assert.Equal(new DesktopPreferences(Guid.Empty, CompanionLayout.Empty.Serialize()),
                    await DesktopPreferences.LoadAsync(initial, Token));
                Assert.False((await DesktopRuntime.ConnectAsync(initial, null, Token)).Ready);
            }
            var update = new DesktopPreferences(Guid.Empty, text);
            Assert.Throws<OperationCanceledException>(() => store.Save(update, () => throw new OperationCanceledException()));
            Assert.Equal(Guid.Empty, store.Load()!.Revision);
            using (var save = await OpenDesktopAsync(host, port, key))
                revision = await update.SaveAsync(save, Token);
            using (var stale = await OpenDesktopAsync(host, port, key))
                await DisconnectedAsync(() => update.SaveAsync(stale, Token));
            using (var invalid = await OpenDesktopAsync(host, port, key))
                await DisconnectedAsync(() => new DesktopPreferences(revision, """{"unknown":"value"}""").SaveAsync(invalid, Token));
            Assert.Empty(owner.Status().Devices);
        }
        Assert.Null(new DesktopPreferenceStore(_root, Guid.NewGuid()).Load());
        await using var restarted = new CompanionOwner(_id, Guid.NewGuid(), () => throw new InvalidOperationException(),
            desktopAssets: Shell(), desktopPreferences: new(_root, _id));
        var next = (await ChangeAsync(restarted, LaunchDesktop)).BrowserLink!;
        var target = CompanionHost.ParseDesktop(next, out var selected, out var code);
        var replacement = new CompanionKey(RandomNumberGenerator.GetBytes(32));
        using var opened = await OpenDesktopAsync(target, selected, replacement, Convert.FromHexString(code));
        Assert.Equal(new DesktopPreferences(revision, text), await DesktopPreferences.LoadAsync(opened, Token));
        using (var file = new CompanionStateFile(_root, "layout")) file.Commit("invalid"u8.ToArray());
        using var damaged = await OpenDesktopAsync(target, selected, replacement);
        Assert.Null(await DesktopPreferences.LoadAsync(damaged, Token));
        Assert.False((await DesktopRuntime.ConnectAsync(damaged, null, Token)).Ready);
        Assert.Throws<InvalidDataException>(() => store.Save(new(Guid.Empty, text), () => { }));
        using var unchanged = new CompanionStateFile(_root, "layout");
        Assert.Equal("invalid"u8.ToArray(), unchanged.Contents);
    }

    [Fact]
    [Trait("Capability", "Process")]
    public async Task Desktop_RequiresExplicitStartOfTheObservedStoppedGenerationAndExpiresAfterDisconnect()
    {
        var root = Path.Combine(_root, "desktop-host");
        using var lifecycle = new HostLifecycleStore(root);
        await using var worker = new RuntimeWorkerCoordinator(typeof(RuntimeHostStartupOptions).Assembly.Location,
            Path.Combine(root, "connection", "worker.json"), TimeSpan.FromSeconds(30),
            lifecycle, runtimeStateRoot: Path.Combine(_root, "runtime"));
        var stop = await worker.SubmitStopAsync(new(Guid.NewGuid(), worker.GetStatus().DeploymentGeneration), Token);
        Assert.Equal(HostOperationState.Succeeded, (await worker.WaitForOperationAsync(stop.Operation.OperationId, Token)).State);
        var generation = worker.GetStatus().DeploymentGeneration;
        var clock = new ManualTimeProvider();
        await using var owner = new CompanionOwner(_id, _instance, () => throw new InvalidOperationException(),
            clock, desktopAssets: Shell(), desktopWorker: worker);
        var launched = await ChangeAsync(owner, LaunchDesktop);
        var host = CompanionHost.ParseDesktop(launched.BrowserLink!, out var port, out var ticket);
        var key = new CompanionKey(RandomNumberGenerator.GetBytes(32));
        Task<CompanionChannel> Open(byte[]? proof = null) => OpenDesktopAsync(host, port, key, proof);

        using (var guessed = await Open(Convert.FromHexString(ticket)))
            Assert.Equal(new DesktopRuntime(false, generation), await DesktopRuntime.ConnectAsync(guessed, generation, Token));
        foreach (byte[] invalid in new byte[][] { [0x11, 0], [0x12], [0x12, 255, 0, 0, 0, 0, 0, 0, 0], [CompanionPresence.Probe] })
        {
            using var malformed = await Open();
            await malformed.WriteAsync(invalid, Token);
            await DisconnectedAsync(() => malformed.ReadAsync(Token));
        }
        using (var probe = await Open())
            Assert.Equal(new DesktopRuntime(false, generation), await DesktopRuntime.ConnectAsync(probe, null, Token));
        using (var stale = await Open())
            Assert.Equal(new DesktopRuntime(false, generation), await DesktopRuntime.ConnectAsync(stale, generation - 1, Token));
        Assert.Null(worker.GetWorkerConnection());
        using (var retry = await Open())
        {
            Assert.Equal(new DesktopRuntime(true, null), await DesktopRuntime.ConnectAsync(retry, generation, Token));
            await using var application = new CompanionApplicationClient(retry);
            clock.Advance(TimeSpan.FromMinutes(3));
            var navigation = await application.ReadNavigationAsync(Token);
            Assert.Equal(worker.GetStatus().RuntimeInstanceId, navigation.RuntimeInstanceId);
            Assert.Equal(generation + 1, worker.GetStatus().DeploymentGeneration);
            Assert.Empty(owner.Status().Devices);
        }
        while (clock.PendingTimerCount == 0) await Task.Delay(10, Token);
        clock.Advance(TimeSpan.FromMinutes(2));
        await Assert.ThrowsAsync<CompanionControlConflictException>(() =>
            owner.DesktopHandoffAsync(launched.DesktopLaunchId!.Value, false, Token));
        // Expiry revokes authority synchronously. Join the asynchronous
        // listener shutdown before making a new TCP connection to its port.
        await owner.DesktopHandoffAsync(launched.DesktopLaunchId!.Value, true, Token);
        await DisconnectedAsync(() => Open());
        Assert.NotNull(worker.GetWorkerConnection());
    }
}
