using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Sunder.Companions;
using Sunder.Host.Contracts;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host;
using Xunit;
using static Sunder.Companions.CompanionRelayProtocol;
using static Sunder.Host.Contracts.HostCompanionActions;

namespace Sunder.Host.Supervisor.Tests;

public sealed class CompanionRelayTests
{
    [Fact]
    public void OperatorOrigin_RequiresOneCanonicalAddressThatFitsAnInvitation()
    {
        const string example = "https://companion.invalid";
        Assert.Equal(example, CompanionOrigin.Reserved);
        var maximum = $"https://{new string('a', 63)}.{new string('b', 35)}.invalid";
        Assert.Equal(319, maximum.Length + 204);
        foreach (var allowed in new[] { example, maximum, example + ":8443", "https://localhost:7443" })
            Assert.Equal(allowed, CompanionOrigin.Require(allowed));
        foreach (var invalid in new[]
                 {
                     "", "http://companion.invalid", "https://user@companion.invalid", "https://Companion.invalid",
                     "https://127.1", "https://*.invalid", "https://a_b.invalid", "https://café.invalid", "https://a..invalid",
                     example + "/", example + ".", example + ":0", example + ":443", example + ":0080", example + "?",
                     example + "#pair-v1.", example + "/route", example + "\\other", example + "\n", maximum + "x",
                 })
            Assert.Throws<InvalidDataException>(() => CompanionOrigin.Require(invalid));
    }

    [Fact]
    [Trait("Capability", "Process")]
    public Task RemoteNavigation_SharesOneWorkerWithLocalDesktopAndAnotherEnrolledDevice()
        => WithRelayAsync(async (relay, token) =>
        {
            var hostRoot = Path.Combine(relay.Root, "host");
            using var lifecycle = new HostLifecycleStore(hostRoot);
            await using var worker = new RuntimeWorkerCoordinator(typeof(RuntimeHostStartupOptions).Assembly.Location,
                Path.Combine(hostRoot, "connection", "worker.json"), TimeSpan.FromSeconds(30),
                lifecycle, runtimeStateRoot: Path.Combine(relay.Root, "runtime"));
            await worker.ReconcileStartupAsync(token);
            var active = Assert.IsType<RuntimeWorkerConnection>(worker.GetWorkerConnection());
            using var local = new RuntimeManagementClient(() => active.ConnectionInfo,
                RuntimeIpcHttpMessageHandlerFactory.Create(active.Endpoint));
            var hostId = Guid.NewGuid();
            var vault = new TestVault();
            var hub = new CompanionAccessTests.DirectoryStub();
            var store = new CompanionIdentityStore(hostRoot, hostId, vault, new CompanionHub(hub.SendAsync));
            var host = store.Provision(token);
            await using var owner = store.Open();
            var transport = new CompanionTunnel(() => worker.GetWorkerConnection() is not null,
                (uri, ct) => relay.OpenAsync(uri, ct), workers: worker);
            owner.Start(transport);
            await owner.LinkAsync(CompanionAccessTests.Approval(), token);
            var key = new CompanionKey(RandomNumberGenerator.GetBytes(32));
            var profile = new CompanionProfile(host, Guid.NewGuid()) { LinkId = hub.Link };
            hub.Devices.Add(profile.DeviceId, key.Fingerprint);
            using var phoneSocket = await CompanionRelaySocket.ConnectAsync(host, token, relay.OpenAsync);
            await using var phone = new CompanionApplicationClient(await CompanionPairing.ReconnectAsync(phoneSocket, key, profile, token));
            var links = new List<CompanionTestLink>();
            var serving = new List<Task>();
            async Task<WebSocket> DirectAsync(Uri endpoint, CancellationToken ct)
            {
                Assert.Equal(new Uri("ws://100.64.1.2:5276/companion/v1/direct"), endpoint);
                var pair = await CompanionTestLink.OpenAsync(ct);
                links.Add(pair);
                serving.Add(transport.ServeAsync(owner.Listener, pair.Relay, owner.Listener.Lifetime));
                return pair.End;
            }
            var desktop = new CompanionConnections(
                new NativeCompanionProfiles(Directory.CreateDirectory(Path.Combine(relay.Root, "app")).FullName, vault),
                DirectAsync);
            var (invitation, pending) = owner.Invite("100.64.1.2");
            using var link = invitation;
            RememberedHost? staged = null;
            var pairing = desktop.PairAsync(link, "Office", "Tablet", profile => staged = profile, token);
            var claim = await pending.WaitAsync(token);
            Assert.Equal(host, staged!.Profile.Host);
            Assert.Equal(claim.DeviceFingerprint, staged.DeviceFingerprint);
            Assert.False(pairing.IsCompleted);
            await owner.ApproveAsync(claim);
            await using var tablet = await pairing;
            Assert.Equal(staged, tablet.Host);
            var initial = await phone.ReadNavigationAsync(token);
            Assert.Equal(0, initial.Revision);
            Assert.Equal(active.ConnectionInfo.RuntimeUrl, Sunder.Runtime.LocalState.RuntimeIpcEndpoint.LogicalRuntimeUrl);
            Assert.Equal(worker.GetStatus().RuntimeInstanceId, initial.RuntimeInstanceId);
            var observed = tablet.WaitAsync(initial, token);
            // Maximum-width escaped IDs require continuation frames in both directions.
            RuntimeShellView View(char c) => new(new string('界', 256), new string(c, 256));
            var selection = new RuntimeShellNavigation(View('左'), View('中'), View('右'), View('下'), View('末'),
                PrimaryViewId: View('中').ViewId);
            var edit = new RuntimeShellNavigationUpdate(initial.RuntimeInstanceId, 0, Guid.NewGuid(), selection);
            Assert.True(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(edit,
                CompanionJson.Strict.RuntimeShellNavigationUpdate).Length > CompanionChannel.MaxFrameBytes);
            var receipt = await phone.UpdateNavigationAsync(edit, token);
            Assert.Equal(1, receipt.AcceptedRevision);
            Assert.Equal(selection, (await observed).Navigation);
            Assert.Equal(selection, (await local.GetShellNavigationAsync(token)).Navigation);
            var stale = await Assert.ThrowsAsync<CompanionRequestException>(() =>
                tablet.UpdateAsync(edit with { MutationId = Guid.NewGuid() }, token));
            Assert.Equal(CompanionMessage.Conflict, stale.Code);

            var changed = phone.WaitNavigationAsync(receipt.Current, token);
            var next = new RuntimeShellNavigation(Middle: new("chat", "conversation"), PrimaryViewId: "conversation");
            await local.UpdateShellNavigationAsync(new(initial.RuntimeInstanceId, 1, Guid.NewGuid(), next), token);
            Assert.Equal(next, (await changed).Navigation);
            var retry = await phone.UpdateNavigationAsync(edit, token);
            Assert.Equal(1, retry.AcceptedRevision);
            Assert.Equal(2, retry.Current.Revision);
            Assert.Equal(next, retry.Current.Navigation);
            var saved = Assert.Single(await desktop.ListAsync(token));
            await using (var resumed = await desktop.ConnectAsync(saved, token))
                Assert.Equal(next, (await resumed.ReadAsync(token)).Navigation);
            await worker.EnsureStoppedDurablyAsync(token);
            var retired = await Assert.ThrowsAsync<CompanionRequestException>(() => tablet.ReadAsync(token));
            Assert.Equal(CompanionMessage.Stale, retired.Code);
            await Assert.ThrowsAsync<RemoteRuntimeOfflineException>(() => desktop.ConnectAsync(saved, token));
            await desktop.ForgetAsync(saved, token);
            await Assert.ThrowsAsync<InvalidDataException>(() => desktop.ConnectAsync(saved, token));
            Assert.Contains(owner.Devices, d => d.Id == saved.Profile.DeviceId);
            Assert.Equal(1, hub.Checks);
            foreach (var pair in links) pair.Dispose();
            await Task.WhenAll(serving).WaitAsync(token);
        });

    [Fact]
    [Trait("Capability", "Process")]
    public Task OutboundTunnel_RecoversRegistrationAndRevokesAllSessionsAcrossRuntimeChanges()
        => WithRelayAsync(async (relay, token) =>
        {
            var hostId = Guid.NewGuid();
            var vault = new TestVault();
            var attempts = 0;
            var ready = false;
            var failNext = 0;
            var failures = new List<string>();
            WebSocket? waiting = null;
            var tunnel = new CompanionTunnel(() => Interlocked.Exchange(ref failNext, 0) == 0
                ? Volatile.Read(ref ready) : throw new InvalidOperationException("private diagnostic"), async (uri, ct) =>
            {
                if (Interlocked.Increment(ref attempts) == 1) throw new WebSocketException();
                Assert.Equal("wss", uri.Scheme);
                Assert.Equal(new Uri(BrowserOrigin).Authority, uri.Authority);
                Assert.Empty(uri.Query);
                Assert.Empty(uri.Fragment);
                var socket = await relay.OpenAsync(uri, ct);
                Volatile.Write(ref waiting, socket);
                return socket;
            }, failures.Add);
            var hub = new CompanionAccessTests.DirectoryStub();
            await using var owner = new CompanionOwner(hostId, Guid.NewGuid(), () => new(relay.Root, hostId, vault, new CompanionHub(hub.SendAsync)),
                tunnel: tunnel);
            Task<HostCompanionReply> Change(string action, HostCompanionClaim? claim = null, Guid? device = null)
                => owner.ApplyAsync(new(hostId, owner.Status().OwnerRevision, action, claim, device), token);
            async Task WaitForListenerAsync(WebSocket? previous = null)
            {
                while (!owner.Status().RelayReady || ReferenceEquals(previous, Volatile.Read(ref waiting)))
                    await Task.Delay(10, token);
            }

            Assert.False(owner.Status().RelayReady);
            Assert.Equal(BrowserOrigin, owner.Status().RelayOrigin);
            Assert.Equal(0, attempts);
            var provisioned = await Change(Provision);
            Assert.Equal(0, attempts);
            await owner.ApplyAsync(new(hostId, owner.Status().OwnerRevision, LinkHub)
                { HubLink = CompanionAccessTests.Approval() }, token);
            await WaitForListenerAsync();
            Assert.True(Volatile.Read(ref attempts) >= 2);
            var invitation = await Change(Invite);
            using var link = CompanionInvitation.ParseLink(invitation.InvitationLink!);
            Assert.StartsWith(BrowserOrigin + "/", link.Host.Address, StringComparison.Ordinal);
            var other = "https://different.invalid" + invitation.InvitationLink![BrowserOrigin.Length..];
            Assert.Throws<InvalidDataException>(() => CompanionInvitation.ParseLink(other));
            var dial = Endpoint(link.Host.Route, Connect);
            var key = new CompanionKey(RandomNumberGenerator.GetBytes(32));
            var previous = Volatile.Read(ref waiting);
            var dials = 0;
            using var wire = await CompanionRelaySocket.ConnectAsync(link.Host, token, (uri, ct) =>
            {
                Assert.Equal(dial, uri);
                if (++dials == 1) throw new WebSocketException();
                return relay.OpenAsync(uri, ct);
            });
            Assert.Equal(2, dials);
            await DisconnectedAsync(() => CompanionPairing.PairAsync(wire, key, link, "Tablet",
                (_, _) => throw new InvalidOperationException("Guest enrollment crossed the relay"), token));
            Assert.Null(owner.Status().Pending);
            Assert.Empty(owner.Status().Devices);
            Assert.Equal(0, hub.Checks);
            await Change(Cancel);
            await WaitForListenerAsync(previous);
            previous = Volatile.Read(ref waiting);
            var profile = new CompanionProfile(link.Host, Guid.NewGuid()) { LinkId = hub.Link };
            hub.Devices.Add(profile.DeviceId, key.Fingerprint);
            using var first = await CompanionPairing.ReconnectAsync(await relay.OpenAsync(dial, token), key, profile, token);
            Assert.False(await CompanionPresence.RuntimeReadyAsync(first, token));
            await WaitForListenerAsync(previous);
            previous = Volatile.Read(ref waiting)!;
            previous.Abort();
            await WaitForListenerAsync(previous);
            Volatile.Write(ref ready, true);
            Assert.True(await CompanionPresence.RuntimeReadyAsync(first, token));

            previous = Volatile.Read(ref waiting);
            using var second = await CompanionPairing.ReconnectAsync(await relay.OpenAsync(dial, token), key, profile, token);
            Assert.True(await CompanionPresence.RuntimeReadyAsync(second, token));
            await WaitForListenerAsync(previous);
            previous = Volatile.Read(ref waiting);
            using var invalid = await CompanionPairing.ReconnectAsync(await relay.OpenAsync(dial, token), key, profile, token);
            await invalid.WriteAsync("POST /api/host/v1/shutdown"u8.ToArray(), token);
            await DisconnectedAsync(() => invalid.ReadAsync(token));
            Assert.True(await CompanionPresence.RuntimeReadyAsync(first, token));
            await WaitForListenerAsync(previous);
            previous = Volatile.Read(ref waiting);
            using var faulted = await CompanionPairing.ReconnectAsync(await relay.OpenAsync(dial, token), key, profile, token);
            Interlocked.Exchange(ref failNext, 1);
            await DisconnectedAsync(() => CompanionPresence.RuntimeReadyAsync(faulted, token));
            Assert.True(await CompanionPresence.RuntimeReadyAsync(second, token));
            await WaitForListenerAsync(previous);
            await Change(Revoke, device: profile.DeviceId);
            await DisconnectedAsync(() => first.ReadAsync(token));
            await DisconnectedAsync(() => second.ReadAsync(token));
            using var revoked = await relay.OpenAsync(dial, token);
            await DisconnectedAsync(() => CompanionPairing.ReconnectAsync(revoked, key, profile, token));
            var closed = await Change(Close);
            Assert.False(closed.Status.RelayReady);
            Assert.Equal(nameof(InvalidOperationException), Assert.Single(failures));
            Assert.Null(owner.CaptureListener());
            var reopened = await Change(Open);
            Assert.Equal(provisioned.Status.Identity, reopened.Status.Identity);
            Assert.Empty(reopened.Status.Devices);
            await WaitForListenerAsync();
            await Change(UnlinkHub);
            Assert.False(owner.Status().RelayReady);
        });

    [Fact]
    public async Task PrivateInvitations_RestrictTargetsAndNeverFallBackToTunnel()
    {
        var host = new CompanionHost(Guid.NewGuid(), new('a', 64), new('c', 32));
        const string addresses = "192.168.1.7,100.100.1.7,fd7a:115c:a1e0::1";
        using var invite = new CompanionInvitation(host, RandomNumberGenerator.GetBytes(32), addresses);
        var link = invite.CreateLink();
        Assert.Equal(CompanionHost.Origin, link.Split('#')[0]);
        using var parsed = CompanionInvitation.ParseLink(link);
        Assert.Equal(addresses, parsed.Direct);
        Assert.Equal(host, parsed.Host);
        Assert.Equal(link, parsed.CreateLink());
        foreach (var bad in new[] { "host.invalid", "10.1", "127.0.0.1", "0.0.0.0", "169.254.169.254", "10.1.2.3:80",
                     "192.168.0.2/", "172.32.0.1", "100.63.1.7", "100.128.0.1", "10.1.1.1,10.1.1.1", "10.0.0.1,8.8.8.8",
                     "::1", "fe80::1%1", "::ffff:10.1.2.3", "fd00::1%2", "fd00::1#extra", "192.168.1.1\n" })
            Assert.Throws<InvalidDataException>(() => CompanionInvitation.ParseLink(link.Replace(addresses, bad)));
        var tried = new List<string>();
        Task<WebSocket> Unavailable(Uri endpoint, CancellationToken token)
        {
            tried.Add(endpoint.AbsoluteUri);
            throw new WebSocketException();
        }
        await Assert.ThrowsAsync<WebSocketException>(() => CompanionRelaySocket.OpenDirectAsync(addresses, default, Unavailable));
        await Assert.ThrowsAsync<InvalidDataException>(() => CompanionRelaySocket.OpenDirectAsync(null, default, Unavailable));
        Assert.Equal(["ws://192.168.1.7:5276/companion/v1/direct", "ws://100.100.1.7:5276/companion/v1/direct",
            "ws://[fd7a:115c:a1e0::1]:5276/companion/v1/direct"], tried);
        tried.Clear();
        Task<WebSocket> Rejected(Uri endpoint, CancellationToken token)
        {
            tried.Add(endpoint.AbsoluteUri);
            throw new WebSocketException(WebSocketError.UnsupportedProtocol);
        }
        await Assert.ThrowsAsync<WebSocketException>(() => CompanionRelaySocket.OpenDirectAsync(addresses, default, Rejected));
        Assert.Single(tried);
        tried.Clear();
        await Assert.ThrowsAsync<WebSocketException>(() => CompanionRelaySocket.ConnectAsync(host, default, Rejected));
        Assert.Single(tried);
        var context = new DefaultHttpContext();
        context.Connection.LocalIpAddress = IPAddress.Parse("100.100.1.7");
        context.Connection.LocalPort = 5276;
        context.Connection.RemoteIpAddress = IPAddress.Parse("100.100.1.8");
        context.Request.Protocol = "HTTP/1.1";
        context.Request.Method = "GET";
        context.Request.Host = new("100.100.1.7", 5276);
        var raw = context.Features.Get<IHttpRequestFeature>()!;
        raw.RawTarget = CompanionDirect.Path;
        Assert.True(CompanionNetwork.Valid(context));
        context.Request.Headers.Origin = "https://other.invalid";
        Assert.False(CompanionNetwork.Valid(context));
        context.Request.Headers.Origin = CompanionOrigin.Current;
        Assert.True(CompanionNetwork.Valid(context));
        raw.RawTarget += "?url=local";
        Assert.False(CompanionNetwork.Valid(context));
        raw.RawTarget = CompanionDirect.Path;
        context.Request.Headers.Authorization = "test";
        Assert.False(CompanionNetwork.Valid(context));
    }

    private static async Task DisconnectedAsync(Func<Task> read)
    {
        var error = await Record.ExceptionAsync(read);
        Assert.True(error is WebSocketException or EndOfStreamException, $"Unexpected read result: {error}");
    }

    private sealed class TestVault : ICompanionKeyVault
    {
        private readonly Dictionary<string, byte[]> _seeds = new();

        public byte[] Store(string account, byte[] seed)
        {
            _seeds.Add(account, seed.ToArray());
            return [];
        }

        public byte[] Load(string account, byte[] envelope)
        {
            Assert.Empty(envelope);
            return _seeds[account].ToArray();
        }

        public void Delete(string account) => _seeds.Remove(account);
    }

    private sealed record Relay(string Root, Func<Uri, CancellationToken, Task<WebSocket>> OpenAsync);

    private static async Task WithRelayAsync(Func<Relay, CancellationToken, Task> test)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var root = Directory.CreateTempSubdirectory("sunder-relay-");
        try { await RunAsync(root.FullName, test, timeout.Token); }
        finally { root.Delete(recursive: true); }
    }

    private static async Task RunAsync(string root, Func<Relay, CancellationToken, Task> test, CancellationToken token)
    {
#if SUNDER_TUNNEL_INTEROP
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        var now = DateTimeOffset.UtcNow;
        using var generated = request.CreateSelfSigned(now.AddMinutes(-1), now.AddMinutes(10));
        // Schannel needs a named key for the loopback HTTPS server. The default
        // import gives it a temporary key that is deleted on disposal.
        using var windows = OperatingSystem.IsWindows()
            ? X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pkcs12), null)
            : null;
        var certificate = windows ?? generated;
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(certificate)));
        await using var app = builder.Build();
        Sunder.Tunnel.RelayServer.Map(app);
        using var pinned = new HttpMessageInvoker(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            SslOptions = { RemoteCertificateValidationCallback = (_, peer, _, _) => certificate.Equals(peer) },
        });
        try
        {
            await app.StartAsync(token);
            var origin = new Uri(Assert.Single(app.Urls));
            await test(new Relay(root, (endpoint, ct) => CompanionRelaySocket.OpenAsync(
                new UriBuilder(origin) { Scheme = "wss", Path = endpoint.AbsolutePath, Query = endpoint.Query }.Uri,
                pinned, ct)), token);
        }
        finally
        {
            using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await app.StopAsync(drain.Token);
        }
#else
        // Standalone Core tests hand the two ends of a loopback WebSocket to the
        // Supervisor and device. Only the registration handshake is simulated.
        var links = new List<CompanionTestLink>();
        var registrations = new List<Task>();
        var waiting = new System.Collections.Concurrent.ConcurrentDictionary<Uri, Task<WebSocket>>();
        async Task<WebSocket> RegisterAsync(CompanionTestLink link, Uri address)
        {
            var credential = new byte[CredentialBytes];
            var block = await link.Relay.ReceiveAsync(credential.AsMemory(), token);
            Assert.True(block is { Count: CredentialBytes, EndOfMessage: true, MessageType: WebSocketMessageType.Binary });
            Assert.Equal(Endpoint(Route(credential), Listen), address);
            await link.Relay.SendAsync(new byte[] { Ready }.AsMemory(), WebSocketMessageType.Binary, true, token);
            return link.Relay;
        }

        async Task<WebSocket> OpenAsync(Uri address, CancellationToken ct)
        {
            var route = address.Segments[1].TrimEnd('/');
            if (address == Endpoint(route, Listen))
            {
                var link = await CompanionTestLink.OpenAsync(ct);
                links.Add(link);
                var registration = RegisterAsync(link, address);
                registrations.Add(registration);
                waiting[Endpoint(route, Connect)] = registration;
                return link.End;
            }
            if (!waiting.TryRemove(address, out var pending)) throw new WebSocketException();
            var socket = await pending.WaitAsync(ct);
            await socket.SendAsync(new byte[] { Joined }.AsMemory(), WebSocketMessageType.Binary, true, ct);
            return socket;
        }

        try { await test(new Relay(root, OpenAsync), token); }
        finally
        {
            foreach (var link in links) link.Dispose();
            await Task.WhenAll(registrations);
        }
#endif
    }
}
