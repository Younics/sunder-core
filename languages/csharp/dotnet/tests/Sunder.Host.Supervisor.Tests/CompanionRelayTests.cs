using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Sunder.Companion.Relay;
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
            await using var worker = new RuntimeWorkerCoordinator(typeof(RuntimeHostStartupOptions).Assembly.Location,
                Path.Combine(hostRoot, "connection", "worker.json"), TimeSpan.FromSeconds(30),
                new HostLifecycleStore(hostRoot), runtimeStateRoot: Path.Combine(relay.Root, "runtime"));
            await worker.ReconcileStartupAsync(token);
            var active = Assert.IsType<RuntimeWorkerConnection>(worker.GetWorkerConnection());
            using var local = new RuntimeManagementClient(() => active.ConnectionInfo,
                RuntimeIpcHttpMessageHandlerFactory.Create(active.Endpoint));
            var hostId = Guid.NewGuid();
            var vault = new TestVault();
            var store = new CompanionIdentityStore(hostRoot, hostId, vault);
            var host = store.Provision(token);
            await using var owner = store.Open();
            owner.Start(new CompanionTunnel(() => worker.GetWorkerConnection() is not null,
                (uri, ct) => relay.OpenAsync(uri, ct), workers: worker));

            async Task<CompanionApplicationClient> PairAsync(string name)
            {
                var (invitation, pending) = owner.Invite();
                using var link = invitation;
                var socket = await CompanionRelaySocket.ConnectAsync(host, token, (uri, ct) => relay.OpenAsync(uri, ct));
                var pairing = CompanionPairing.PairAsync(socket, new CompanionKey(RandomNumberGenerator.GetBytes(32)),
                    link, name, (_, _) => Task.CompletedTask, token);
                await owner.ApproveAsync(await pending.WaitAsync(token));
                return new((await pairing).Channel);
            }

            await using var phone = await PairAsync("Phone");
            var desktop = new CompanionConnections(
                new NativeCompanionProfiles(Directory.CreateDirectory(Path.Combine(relay.Root, "app")).FullName, vault),
                (uri, ct) => relay.OpenAsync(uri, ct));
            var (invitation, pending) = owner.Invite();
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
            await using var owner = new CompanionOwner(hostId, Guid.NewGuid(), () => new(relay.Root, hostId, vault),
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
            CompanionProfile? staged = null;
            var pairing = CompanionPairing.PairAsync(wire, key, link, "Tablet", (profile, _) =>
            {
                staged = profile;
                return Task.CompletedTask;
            }, token);
            while (owner.Status().Pending is null)
            {
                if (pairing.IsCompleted) await pairing;
                await Task.Delay(10, token);
            }
            Assert.NotNull(staged);
            await Change(Approve, owner.Status().Pending);
            var (profile, channel) = await pairing;
            using var first = channel;
            Assert.Equal(staged, profile);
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
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Capability", "Process")]
    public Task Relay_RequiresRegistrationAndOriginAndBoundsBothDirections(bool http2)
        => WithRelayAsync(async (relay, token) =>
        {
            var credential = RandomNumberGenerator.GetBytes(CredentialBytes);
            var route = Route(credential);
            var listen = Endpoint(route, Listen);
            var dial = Endpoint(route, Connect);
            await Assert.ThrowsAsync<WebSocketException>(() => relay.OpenAsync(dial, token));
            await Assert.ThrowsAsync<WebSocketException>(() => relay.OpenAsync(listen, token, BrowserOrigin));
            using var wrong = await relay.OpenAsync(listen, token);
            await wrong.SendAsync(RandomNumberGenerator.GetBytes(32).AsMemory(), WebSocketMessageType.Binary, true, token);
            await DisconnectedAsync(() => ReadAsync(wrong));
            await Assert.ThrowsAsync<WebSocketException>(() => relay.OpenAsync(dial, token));
            using var registered = await relay.OpenAsync(listen, token);
            await registered.SendAsync(credential.AsMemory(), WebSocketMessageType.Binary, true, token);
            Assert.Equal(new byte[] { Ready }, await ReadAsync(registered));
            using var duplicate = await relay.OpenAsync(listen, token);
            await duplicate.SendAsync(credential.AsMemory(), WebSocketMessageType.Binary, true, token);
            await DisconnectedAsync(() => ReadAsync(duplicate));
            await Assert.ThrowsAsync<WebSocketException>(() => relay.OpenAsync(dial, token, BrowserOrigin + ".invalid"));
            await Assert.ThrowsAsync<WebSocketException>(() => relay.OpenAsync(new Uri(dial + "?test"), token));
            using var client = await relay.OpenAsync(dial, token, BrowserOrigin, http2);
            Assert.Equal(new byte[] { Joined }, await ReadAsync(registered));
            await Assert.ThrowsAsync<WebSocketException>(() => relay.OpenAsync(dial, token));
            var data = RandomNumberGenerator.GetBytes(BlockBytes);
            await client.SendAsync(data.AsMemory(0, 17), WebSocketMessageType.Binary, false, token);
            await client.SendAsync(data.AsMemory(17), WebSocketMessageType.Binary, true, token);
            Assert.Equal(data, await ReadAsync(registered));
            await registered.SendAsync(data.AsMemory(), WebSocketMessageType.Binary, true, token);
            Assert.Equal(data, await ReadAsync(client));
            await client.SendAsync(new byte[BlockBytes + 1].AsMemory(), WebSocketMessageType.Binary, true, token);
            await DisconnectedAsync(() => ReadAsync(registered));
            await DisconnectedAsync(() => ReadAsync(client));

            async Task<byte[]> ReadAsync(WebSocket socket)
            {
                var buffer = new byte[BlockBytes];
                var length = 0;
                while (true)
                {
                    var result = await socket.ReceiveAsync(buffer.AsMemory(length), token);
                    if (result.MessageType == WebSocketMessageType.Close) throw new EndOfStreamException();
                    Assert.Equal(WebSocketMessageType.Binary, result.MessageType);
                    length += result.Count;
                    if (result.EndOfMessage) return buffer[..length];
                    Assert.InRange(length, 1, BlockBytes - 1);
                }
            }
        });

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

    private sealed class Relay(string root, Uri origin, HttpMessageInvoker transport)
    {
        internal string Root => root;
        internal async Task<WebSocket> OpenAsync(Uri endpoint, CancellationToken token,
            string? browser = null, bool http2 = false)
        {
            var uri = new UriBuilder(origin) { Scheme = "wss", Path = endpoint.AbsolutePath, Query = endpoint.Query }.Uri;
            if (browser is null) return await CompanionRelaySocket.OpenAsync(uri, transport, token);
            var socket = new ClientWebSocket();
            socket.Options.AddSubProtocol(Protocol);
            socket.Options.SetRequestHeader("Origin", browser);
            if (http2)
            {
                socket.Options.HttpVersion = HttpVersion.Version20;
                socket.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
            }
            try
            {
                await socket.ConnectAsync(uri, transport, token);
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }

    private static async Task WithRelayAsync(Func<Relay, CancellationToken, Task> test)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddMinutes(-1), now.AddMinutes(10));
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(certificate)));
        await using var app = builder.Build();
        RelayServer.Map(app);
        using var pinned = new HttpMessageInvoker(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            SslOptions = { RemoteCertificateValidationCallback = (_, peer, _, _) => certificate.Equals(peer) },
        });
        var root = Directory.CreateTempSubdirectory("sunder-relay-");
        try
        {
            await app.StartAsync(timeout.Token);
            await test(new Relay(root.FullName, new Uri(Assert.Single(app.Urls)), pinned), timeout.Token);
        }
        finally
        {
            using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await app.StopAsync(drain.Token);
            root.Delete(recursive: true);
        }
    }
}
